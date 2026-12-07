using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.FluentConfiguration;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;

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

    /// <summary>
    /// Per event type: the handler service type and a typed call of its <c>Handle</c> method, built once (weak keys:
    /// a collectible assembly's event types can still unload).
    /// </summary>
    private static readonly ConditionalWeakTable<Type, Invoker> Invokers = new();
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
        _tracingEnabled = serviceProvider.GetService<TracingEnabled>() != null;
    }

    /// <summary>
    /// Dispatches a single domain event to its handlers
    /// </summary>
    /// <param name="domainEvent">The domain event to dispatch</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A task representing the asynchronous operation</returns>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The event type is the run-time type of an event instance and the handlers are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation.")]
    public async Task DispatchAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        var domainEventType = domainEvent.GetType();
        var eventTypeName = FSEntityFrameworkTracing.TypeName(domainEventType);
        var startTimestamp = _metrics != null ? _timeProvider.GetTimestamp() : 0L;
        using var activity = StartDispatchActivity(eventTypeName);

        // Handlers start their own repository operations: they are not part of an operation that saved the events
        RepositoryOperationScope.Active = false;

        var invoker = Invokers.GetValue(domainEventType, static type => new Invoker(type));
        object?[] handlers;
        try
        {
            handlers = _serviceProvider.GetServices(invoker.HandlerType).ToArray();
        }
        catch (Exception ex)
        {
            // A handler that cannot be resolved (constructor throws, missing dependency) is a handler failure:
            // isolated like one that throws, so the save goes on. The container resolves the handlers of an event
            // together, so the event's handlers are skipped (logged, counted)
            var handlerTypeName = FSEntityFrameworkTracing.TypeName(invoker.HandlerType);
            _metrics?.RecordEventHandlerError(eventTypeName, handlerTypeName);
            activity?.SetError(ex);
            _logger.LogError(ex, "Error resolving handlers {HandlerType} for event {EventType}", handlerTypeName, eventTypeName);
            handlers = [];
        }

        var tasks = new List<Task>();
        var handlerCount = 0;
        foreach (var handler in handlers)
        {
            if (handler == null) continue;
            handlerCount++;

            try
            {
                var task = invoker.Invoke(handler, domainEvent, cancellationToken);
                if (task != null)
                {
                    tasks.Add(WrapHandlerTask(task, eventTypeName, FSEntityFrameworkTracing.TypeName(handler.GetType()), activity));
                }
            }
            catch (Exception ex)
            {
                var handlerTypeName = FSEntityFrameworkTracing.TypeName(handler.GetType());
                _metrics?.RecordEventHandlerError(eventTypeName, handlerTypeName);
                activity?.SetError(ex);
                _logger.LogError(ex, "Error invoking handler {HandlerType} for event {EventType}", handlerTypeName, eventTypeName);
            }
        }

        activity?.SetTag(FSEntityFrameworkTracing.HandlerCountTag, handlerCount);

        // WrapHandlerTask isolates every handler failure, so this never throws
        await Task.WhenAll(tasks);

        _metrics?.RecordEventDispatched(eventTypeName);
        _metrics?.RecordEventDispatchDuration(eventTypeName, _timeProvider.GetElapsedTime(startTimestamp).TotalSeconds);
    }

    /// <summary>
    /// Wraps a handler task to catch async exceptions individually,
    /// preventing a single faulted handler from crashing the entire dispatch.
    /// </summary>
    private async Task WrapHandlerTask(Task handlerTask, string eventTypeName, string handlerTypeName, Activity? activity)
    {
        try
        {
            await handlerTask;
        }
        catch (Exception ex)
        {
            _metrics?.RecordEventHandlerError(eventTypeName, handlerTypeName);
            activity?.SetError(ex);
            _logger.LogError(ex, "Async error in handler {HandlerType} for event {EventType}", handlerTypeName, eventTypeName);
        }
    }

    private Activity? StartDispatchActivity(string eventTypeName)
    {
        var activity = FSEntityFrameworkTracing.StartActivity(_tracingEnabled, "fs.efcore.domain_event.dispatch");
        activity?.SetTag(FSEntityFrameworkMetrics.EventTypeTag, eventTypeName);
        return activity;
    }

    /// <summary>
    /// Calls <see cref="IDomainEventHandler{TDomainEvent}.Handle"/> through a delegate bound to the event type instead
    /// of <c>MethodInfo.Invoke</c>: no reflection call per handler, and an exception a handler throws synchronously
    /// is logged as itself, not wrapped in a <see cref="System.Reflection.TargetInvocationException"/>.
    /// </summary>
    private sealed class Invoker
    {
        private readonly Func<object, IDomainEvent, CancellationToken, Task> _invoke;

        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The event type is the run-time type of an event instance and the handlers are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation; value-type events are not supported by AOT.")]
        [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "The event type is the run-time type of an event instance and the handlers are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation; value-type events are not supported by AOT.")]
        public Invoker(Type eventType)
        {
            HandlerType = typeof(IDomainEventHandler<>).MakeGenericType(eventType);
            var method = typeof(Invoker).GetMethod(nameof(InvokeTyped), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(eventType);
            _invoke = method.CreateDelegate<Func<object, IDomainEvent, CancellationToken, Task>>();
        }

        /// <summary><c>IDomainEventHandler&lt;TEvent&gt;</c> for the event type.</summary>
        public Type HandlerType { get; }

        public Task Invoke(object handler, IDomainEvent domainEvent, CancellationToken cancellationToken) => _invoke(handler, domainEvent, cancellationToken);

        private static Task InvokeTyped<TEvent>(object handler, IDomainEvent domainEvent, CancellationToken cancellationToken) where TEvent : IDomainEvent =>
            ((IDomainEventHandler<TEvent>)handler).Handle((TEvent)domainEvent, cancellationToken);
    }

    /// <summary>
    /// Dispatches multiple domain events to their handlers
    /// </summary>
    /// <param name="domainEvents">The domain events to dispatch</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A task representing the asynchronous operation</returns>
    public async Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
    {
        // Dispatch events sequentially to preserve ordering (e.g., OrderCreated before OrderItemAdded)
        // Handlers within each event are still dispatched in parallel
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
            var handlerType = Invokers.GetValue(domainEvent.GetType(), static type => new Invoker(type)).HandlerType;
            var handler = _serviceProvider.GetServices(handlerType).FirstOrDefault(h => h != null);
            if (handler != null)
            {
                var exception = new InvalidOperationException(
                    $"Domain event '{domainEvent.GetType().Name}' has an asynchronous handler ('{handler.GetType().Name}') " +
                    "and cannot be dispatched by the synchronous SaveChanges(). Call SaveChangesAsync() instead. " +
                    "Nothing was saved and the domain events are still pending on their entities.");
                using var activity = StartDispatchActivity(FSEntityFrameworkTracing.TypeName(domainEvent.GetType()));
                activity?.SetError(exception);
                throw exception;
            }
        }

        // No event has a handler: each one is dispatched to nobody
        foreach (var domainEvent in domainEvents)
        {
            var eventName = FSEntityFrameworkTracing.TypeName(domainEvent.GetType());
            using var activity = StartDispatchActivity(eventName);
            activity?.SetTag(FSEntityFrameworkTracing.HandlerCountTag, 0);
            _metrics?.RecordEventDispatched(eventName);
            _metrics?.RecordEventDispatchDuration(eventName, 0d);
        }
    }
}
