using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.FluentConfiguration;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Runtime.ExceptionServices;
using FS.EntityFramework.Library.Attributes;

namespace FS.EntityFramework.Library.Events;

/// <summary>
/// Default implementation of domain event dispatcher using dependency injection
/// </summary>
public class DomainEventDispatcher : IDomainEventDispatcher
{
    private readonly IServiceProvider _serviceProvider;
    private readonly FSEntityFrameworkMetrics? _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DomainEventDispatcher> _logger;
    private readonly DomainEventDispatchOptions _options;

    /// <summary>
    /// Per event type: the handler service type and a typed call of its <c>Handle</c> method, built once (weak keys:
    /// a collectible assembly's event types can still unload).
    /// </summary>
    private static readonly ConditionalWeakTable<Type, Invoker> Invokers = new();

    /// <summary>The same for <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>.</summary>
    private static readonly ConditionalWeakTable<Type, Invoker> PostSaveInvokers = new();

    /// <summary>The <see cref="DomainEventHandlerAttribute.Order"/> of each handler type (0 without the attribute).</summary>
    private static readonly ConditionalWeakTable<Type, StrongBox<int>> HandlerOrders = new();
    private readonly bool _tracingEnabled;

    /// <summary>
    /// Initializes a new instance of the DomainEventDispatcher class
    /// </summary>
    /// <param name="serviceProvider">
    /// Service provider for resolving handlers, the optional <see cref="FSEntityFrameworkMetrics"/> and the
    /// <see cref="TimeProvider"/> used to measure dispatch duration (falls back to <see cref="TimeProvider.System"/>)
    /// and the optional <see cref="ILogger{TCategoryName}"/> that records handler failures (nothing is logged without
    /// one).
    /// </param>
    public DomainEventDispatcher(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        _serviceProvider = serviceProvider;
        _metrics = serviceProvider.GetService<FSEntityFrameworkMetrics>();
        _timeProvider = serviceProvider.GetTimeProviderOrSystem();
        _logger = serviceProvider.GetService<ILogger<DomainEventDispatcher>>() ?? NullLogger<DomainEventDispatcher>.Instance;
        _options = serviceProvider.GetService<DomainEventDispatchOptions>() ?? new DomainEventDispatchOptions();
        _tracingEnabled = serviceProvider.GetService<TracingEnabled>() != null;
    }

    /// <summary>
    /// Dispatches a single domain event to its handlers
    /// </summary>
    /// <param name="domainEvent">The domain event to dispatch</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A task representing the asynchronous operation</returns>
    /// <remarks>
    /// Handlers run as <see cref="DomainEventDispatchOptions"/> configures them: by default sequentially, in
    /// registration order, with failures isolated (logged and counted, never thrown).
    /// </remarks>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The event type is the run-time type of an event instance and the handlers are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation.")]
    public async Task DispatchAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        var domainEventType = domainEvent.GetType();
        var eventTypeName = FSEntityFrameworkTracing.TypeName(domainEventType);
        var startTimestamp = _metrics != null ? _timeProvider.GetTimestamp() : 0L;
        using var activity = StartDispatchActivity("fs.efcore.domain_event.dispatch", eventTypeName);

        // Handlers start their own repository operations: they are not part of an operation that saved the events
        RepositoryOperationScope.Active = false;

        var invoker = Invokers.GetValue(domainEventType, static type => new Invoker(type, postSave: false));
        var handlerCount = await RunHandlersAsync(invoker, domainEvent, eventTypeName, activity,
            isolate: _options.OnHandlerError == DomainEventHandlerErrorBehavior.Isolate, cancellationToken);

        activity?.SetTag(FSEntityFrameworkTracing.HandlerCountTag, handlerCount);
        _metrics?.RecordEventDispatched(eventTypeName);
        _metrics?.RecordEventDispatchDuration(eventTypeName, _timeProvider.GetElapsedTime(startTimestamp).TotalSeconds);
    }

    /// <summary>
    /// Runs the <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>s of committed events, event after event, with
    /// the <see cref="DomainEventDispatchOptions"/> concurrency and order. Failures are always isolated (logged and
    /// counted): the data is already committed.
    /// </summary>
    /// <param name="domainEvents">The events, in the order they were dispatched.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task DispatchAfterSaveAsync(IReadOnlyList<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvents);
        foreach (var domainEvent in domainEvents)
        {
            var eventTypeName = FSEntityFrameworkTracing.TypeName(domainEvent.GetType());
            var invoker = PostSaveInvokers.GetValue(domainEvent.GetType(), static type => new Invoker(type, postSave: true));
            using var activity = StartDispatchActivity("fs.efcore.domain_event.dispatch_after_save", eventTypeName);
            RepositoryOperationScope.Active = false;
            var handlerCount = await RunHandlersAsync(invoker, domainEvent, eventTypeName, activity, isolate: true, cancellationToken);
            activity?.SetTag(FSEntityFrameworkTracing.HandlerCountTag, handlerCount);
        }
    }

    /// <summary>
    /// Runs the handlers of <paramref name="domainEvent"/> in groups of equal
    /// <see cref="DomainEventHandlerAttribute.Order"/>, lowest first; a group starts when the previous one has finished.
    /// Inside a group the handlers run in parallel or one after the other, in registration or type-name order. Isolated
    /// failures are logged and counted; otherwise the first failure is counted and thrown after the handlers of its
    /// group that already started have finished, and the later groups do not run.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The handler type is built from the run-time type of an event instance and the handlers are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation.")]
    private async Task<int> RunHandlersAsync(Invoker invoker, IDomainEvent domainEvent, string eventTypeName,
        Activity? activity, bool isolate, CancellationToken cancellationToken)
    {
        var handlers = new List<object>();
        try
        {
            foreach (var handler in _serviceProvider.GetServices(invoker.HandlerType))
            {
                if (handler != null)
                    handlers.Add(handler);
            }
        }
        catch (Exception ex)
        {
            // A handler that cannot be resolved (constructor throws, missing dependency) is a handler failure. The
            // container resolves the handlers of an event together, so none of them runs: isolated, the event's
            // handlers are skipped (logged, counted) and the save goes on; propagated, the save fails
            RecordHandlerError(ex, eventTypeName, FSEntityFrameworkTracing.TypeName(invoker.HandlerType), activity,
                isolate ? "Error resolving handlers {HandlerType} for event {EventType}" : null);
            if (!isolate)
                throw;
            return 0;
        }

        if (handlers.Count == 0)
            return 0;

        var orders = new int[handlers.Count];
        var grouped = false;
        for (var i = 0; i < handlers.Count; i++)
        {
            orders[i] = HandlerOrders.GetValue(DecoratedHandlerTypes.Of(handlers[i]), static type =>
                new StrongBox<int>(type.GetCustomAttribute<DomainEventHandlerAttribute>(inherit: true)?.Order ?? 0)).Value;
            grouped |= orders[i] != orders[0];
        }

        if (!grouped)
        {
            await RunGroupAsync(handlers, invoker, domainEvent, eventTypeName, activity, isolate, cancellationToken);
            return handlers.Count;
        }

        // Stable: the handlers of one group keep their registration order
        var ordered = handlers.Select((handler, index) => (Handler: handler, Order: orders[index]))
            .OrderBy(static h => h.Order).ToList();
        for (var start = 0; start < ordered.Count;)
        {
            var end = start;
            var group = new List<object>();
            while (end < ordered.Count && ordered[end].Order == ordered[start].Order)
                group.Add(ordered[end++].Handler);
            await RunGroupAsync(group, invoker, domainEvent, eventTypeName, activity, isolate, cancellationToken);
            start = end;
        }

        return handlers.Count;
    }

    /// <summary>
    /// Runs the handlers of one group (see <see cref="RunHandlersAsync"/>); throws the first failure when not isolated.
    /// </summary>
    private async Task RunGroupAsync(List<object> handlers, Invoker invoker, IDomainEvent domainEvent, string eventTypeName,
        Activity? activity, bool isolate, CancellationToken cancellationToken)
    {
        if (_options.OrderHandlersByTypeName)
            handlers.Sort(static (x, y) => string.CompareOrdinal(DecoratedHandlerTypes.Of(x).FullName, DecoratedHandlerTypes.Of(y).FullName));

        List<Task>? running = null;
        ExceptionDispatchInfo? failure = null;
        foreach (var handler in handlers)
        {
            var handlerTypeName = FSEntityFrameworkTracing.TypeName(handler.GetType());
            Task? task;
            try
            {
                task = invoker.Invoke(handler, domainEvent, cancellationToken);
            }
            catch (Exception ex)
            {
                RecordHandlerError(ex, eventTypeName, handlerTypeName, activity,
                    isolate ? "Error invoking handler {HandlerType} for event {EventType}" : null);
                if (isolate)
                    continue;
                failure = ExceptionDispatchInfo.Capture(ex);
                break;
            }

            if (task == null)
                continue;

            task = ObserveHandlerTask(task, eventTypeName, handlerTypeName, activity, isolate);
            if (_options.RunHandlersInParallel)
                (running ??= []).Add(task);
            else
                await task; // throws only when not isolated: the following handlers do not run
        }

        if (running != null)
        {
            if (failure == null)
            {
                await Task.WhenAll(running);
            }
            else
            {
                // A handler threw before returning its task: let the started ones finish, then throw that failure
                try
                {
                    await Task.WhenAll(running);
                }
                catch
                {
                    // already counted; the first failure is the one that propagates
                }
            }
        }

        failure?.Throw();
    }

    /// <summary>
    /// Counts (and, when isolated, logs and swallows) the failure of a handler task; a single faulted handler never
    /// stops the others.
    /// </summary>
    private async Task ObserveHandlerTask(Task handlerTask, string eventTypeName, string handlerTypeName, Activity? activity, bool isolate)
    {
        try
        {
            await handlerTask;
        }
        catch (Exception ex)
        {
            RecordHandlerError(ex, eventTypeName, handlerTypeName, activity,
                isolate ? "Async error in handler {HandlerType} for event {EventType}" : null);
            if (!isolate)
                throw;
        }
    }

    /// <summary>
    /// Counts a handler failure and marks the activity; logs it with <paramref name="isolatedMessage"/> when the
    /// failure is isolated (<see langword="null"/>: propagated, the caller gets the exception, nothing is logged here).
    /// </summary>
    private void RecordHandlerError(Exception exception, string eventTypeName, string handlerTypeName, Activity? activity,
        string? isolatedMessage)
    {
        _metrics?.RecordEventHandlerError(eventTypeName, handlerTypeName);
        activity?.SetError(exception);
        if (isolatedMessage != null)
#pragma warning disable CA2254 // one of three constant templates, chosen by the caller
            _logger.LogError(exception, isolatedMessage, handlerTypeName, eventTypeName);
#pragma warning restore CA2254
    }

    private Activity? StartDispatchActivity(string name, string eventTypeName)
    {
        var activity = FSEntityFrameworkTracing.StartActivity(_tracingEnabled, name);
        activity?.SetTag(FSEntityFrameworkMetrics.EventTypeTag, eventTypeName);
        return activity;
    }

    /// <summary>
    /// Calls <see cref="IDomainEventHandler{TDomainEvent}.Handle"/> (or
    /// <see cref="IDomainEventPostSaveHandler{TDomainEvent}.HandleAfterSave"/>) through a delegate bound to the event
    /// type instead of <c>MethodInfo.Invoke</c>: no reflection call per handler, and an exception a handler throws
    /// synchronously is logged as itself, not wrapped in a <see cref="System.Reflection.TargetInvocationException"/>.
    /// </summary>
    private sealed class Invoker
    {
        private readonly Func<object, IDomainEvent, CancellationToken, Task> _invoke;

        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The event type is the run-time type of an event instance and the handlers are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation; value-type events are not supported by AOT.")]
        [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "The event type is the run-time type of an event instance and the handlers are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation; value-type events are not supported by AOT.")]
        public Invoker(Type eventType, bool postSave)
        {
            HandlerType = (postSave ? typeof(IDomainEventPostSaveHandler<>) : typeof(IDomainEventHandler<>)).MakeGenericType(eventType);
            var method = typeof(Invoker).GetMethod(postSave ? nameof(InvokePostSaveTyped) : nameof(InvokeTyped),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(eventType);
            _invoke = method.CreateDelegate<Func<object, IDomainEvent, CancellationToken, Task>>();
        }

        /// <summary><c>IDomainEventHandler&lt;TEvent&gt;</c> or <c>IDomainEventPostSaveHandler&lt;TEvent&gt;</c> for the event type.</summary>
        public Type HandlerType { get; }

        public Task Invoke(object handler, IDomainEvent domainEvent, CancellationToken cancellationToken) => _invoke(handler, domainEvent, cancellationToken);

        private static Task InvokeTyped<TEvent>(object handler, IDomainEvent domainEvent, CancellationToken cancellationToken) where TEvent : IDomainEvent =>
            ((IDomainEventHandler<TEvent>)handler).Handle((TEvent)domainEvent, cancellationToken);

        private static Task InvokePostSaveTyped<TEvent>(object handler, IDomainEvent domainEvent, CancellationToken cancellationToken) where TEvent : IDomainEvent =>
            ((IDomainEventPostSaveHandler<TEvent>)handler).HandleAfterSave((TEvent)domainEvent, cancellationToken);
    }

    /// <summary>
    /// Dispatches multiple domain events to their handlers
    /// </summary>
    /// <param name="domainEvents">The domain events to dispatch</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A task representing the asynchronous operation</returns>
    public async Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
    {
        // Events one after the other to preserve their order (OrderCreated before OrderItemAdded); the handlers of
        // one event as DomainEventDispatchOptions configures them
        foreach (var domainEvent in domainEvents)
        {
            await DispatchAsync(domainEvent, cancellationToken);
        }
    }

    /// <summary>
    /// Synchronous dispatch used by <c>SaveChanges()</c>. Handlers are asynchronous and are never run by blocking
    /// on their tasks, so this method only succeeds when none of the events has a registered handler.
    /// </summary>
    /// <param name="domainEvents">The pending domain events.</param>
    /// <exception cref="InvalidOperationException">
    /// At least one event has a registered <see cref="IDomainEventHandler{TDomainEvent}"/>. No handler has been
    /// invoked; call <c>SaveChangesAsync()</c> instead.
    /// </exception>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The event type is the run-time type of an event instance and the handlers are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation.")]
    public void Dispatch(IReadOnlyList<IDomainEvent> domainEvents)
    {
        ArgumentNullException.ThrowIfNull(domainEvents);

        // Check every event before doing anything, so the operation is all-or-nothing
        foreach (var domainEvent in domainEvents)
        {
            var handlerType = Invokers.GetValue(domainEvent.GetType(), static type => new Invoker(type, postSave: false)).HandlerType;
            var postSaveType = PostSaveInvokers.GetValue(domainEvent.GetType(), static type => new Invoker(type, postSave: true)).HandlerType;
            var handler = _serviceProvider.GetServices(handlerType).FirstOrDefault(h => h != null) ??
                          _serviceProvider.GetServices(postSaveType).FirstOrDefault(h => h != null);
            if (handler != null)
            {
                var exception = new InvalidOperationException(
                    $"Domain event '{domainEvent.GetType().Name}' has an asynchronous handler ('{handler.GetType().Name}') " +
                    "and cannot be dispatched by the synchronous SaveChanges(). Call SaveChangesAsync() instead. " +
                    "Nothing was saved and the domain events are still pending on their entities.");
                using var activity = StartDispatchActivity("fs.efcore.domain_event.dispatch", FSEntityFrameworkTracing.TypeName(domainEvent.GetType()));
                activity?.SetError(exception);
                throw exception;
            }
        }

        // No event has a handler: each one is dispatched to nobody
        foreach (var domainEvent in domainEvents)
        {
            var eventName = FSEntityFrameworkTracing.TypeName(domainEvent.GetType());
            using var activity = StartDispatchActivity("fs.efcore.domain_event.dispatch", eventName);
            activity?.SetTag(FSEntityFrameworkTracing.HandlerCountTag, 0);
            _metrics?.RecordEventDispatched(eventName);
            _metrics?.RecordEventDispatchDuration(eventName, 0d);
        }
    }
}
