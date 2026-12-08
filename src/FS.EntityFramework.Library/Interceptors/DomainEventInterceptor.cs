using FS.EntityFramework.Library.Outbox;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Interceptor that automatically dispatches domain events when saving changes
/// </summary>
public class DomainEventInterceptor : SaveChangesInterceptor
{
    private readonly IDomainEventDispatcher? _domainEventDispatcher;
    private readonly int _maxDispatchPasses;

    /// <summary>
    /// Initializes a new instance of the DomainEventInterceptor class
    /// </summary>
    /// <param name="domainEventDispatcher">Optional domain event dispatcher</param>
    /// <param name="options">
    /// The dispatch policies (<see cref="DomainEventDispatchOptions.MaxDispatchPasses"/>); the defaults when
    /// <see langword="null"/>.
    /// </param>
    public DomainEventInterceptor(IDomainEventDispatcher? domainEventDispatcher = null, DomainEventDispatchOptions? options = null)
    {
        _domainEventDispatcher = domainEventDispatcher;
        _maxDispatchPasses = options?.MaxDispatchPasses ?? 1;
    }

    /// <summary>
    /// Dispatches the pending domain events of all tracked entities through
    /// <see cref="IDomainEventDispatcher.DispatchAsync(IEnumerable{IDomainEvent}, CancellationToken)"/>
    /// before the changes are saved. The events are removed from their entities before dispatching. With
    /// <see cref="DomainEventDispatchOptions.MaxDispatchPasses"/> above 1, events raised by the handlers are collected
    /// and dispatched again, up to that many passes.
    /// </summary>
    /// <exception cref="InvalidOperationException">Events are still pending after the last dispatch pass.</exception>
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await DispatchDomainEventsAsync(eventData.Context, cancellationToken);
        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// Synchronous save: hands the pending domain events to <see cref="IDomainEventDispatcher.Dispatch"/> without
    /// blocking on any task. The default dispatcher throws <see cref="InvalidOperationException"/> when any of the
    /// events has a (necessarily asynchronous) handler or post-save handler; the save is then aborted, nothing is
    /// written and the events stay on their entities. Use <c>SaveChangesAsync()</c> when you raise domain events that
    /// have handlers.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The dispatcher cannot dispatch the pending events synchronously, or events are still pending after the last
    /// dispatch pass.
    /// </exception>
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        DispatchDomainEvents(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    /// <summary>
    /// Runs the <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>s of the events this save dispatched, through
    /// <see cref="IDomainEventDispatcher.DispatchAfterSaveAsync"/>. When the save ran in a transaction that is still
    /// open (see <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>), the events are held until it is committed.
    /// </summary>
    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        var context = eventData.Context;
        if (context != null && _domainEventDispatcher != null && SavedEvents(context) is { } saved)
        {
            if (PostSaveDomainEvents.CurrentTransaction(context) is { } transaction)
                PostSaveDomainEvents.Defer(context, transaction, saved, PostSaveDomainEvents.UnacceptedChanges(context));
            else
                await _domainEventDispatcher.DispatchAfterSaveAsync(saved, cancellationToken);
        }

        return await base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// The events of this save for the post-save handlers, with those of an earlier save whose transaction ended
    /// uncommitted while its changes stayed unaccepted: this save wrote those changes again (retry).
    /// </summary>
    private static List<IDomainEvent>? SavedEvents(DbContext context)
    {
        var saved = PostSaveDomainEvents.TakeSaved(context);
        if (PostSaveDomainEvents.TakeCarried(context) is not { } carried)
            return saved;
        if (saved != null)
            carried.AddRange(saved);
        return carried;
    }

    /// <summary>
    /// The save failed: the post-save handlers of its events do not run now. The events follow the save's changes,
    /// which stay unaccepted: a later save that writes them again (a retry) runs the handlers once it succeeds; giving
    /// the changes up (<c>ChangeTracker.Clear()</c>, <c>AcceptAllChanges()</c>, reloading) drops them.
    /// </summary>
    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        PostSaveDomainEvents.Fail(eventData.Context);
        base.SaveChangesFailed(eventData);
    }

    /// <inheritdoc cref="SaveChangesFailed(DbContextErrorEventData)" />
    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        PostSaveDomainEvents.Fail(eventData.Context);
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    /// <summary>The save was canceled: its events follow its changes, as for <see cref="SaveChangesFailed"/>.</summary>
    public override void SaveChangesCanceled(DbContextEventData eventData)
    {
        PostSaveDomainEvents.Fail(eventData.Context);
        base.SaveChangesCanceled(eventData);
    }

    /// <inheritdoc cref="SaveChangesCanceled(DbContextEventData)" />
    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        PostSaveDomainEvents.Fail(eventData.Context);
        return base.SaveChangesCanceledAsync(eventData, cancellationToken);
    }

    /// <summary>
    /// A concurrency conflict fails the save, and EF Core does not call <c>SaveChangesFailed</c> for it: unless the
    /// conflict is suppressed, the events follow the save's changes as for <see cref="SaveChangesFailed"/>, so the
    /// post-save handlers run once a retry (fresh original values, the same changes) succeeds. Interceptors that run
    /// later may still suppress the conflict; the save's own <c>SavedChanges</c> then runs the handlers.
    /// </summary>
    public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
    {
        if (!result.IsSuppressed)
            PostSaveDomainEvents.Fail(eventData.Context);
        return base.ThrowingConcurrencyException(eventData, result);
    }

    /// <inheritdoc cref="ThrowingConcurrencyException(ConcurrencyExceptionEventData, InterceptionResult)" />
    public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (!result.IsSuppressed)
            PostSaveDomainEvents.Fail(eventData.Context);
        return base.ThrowingConcurrencyExceptionAsync(eventData, result, cancellationToken);
    }

    private void DispatchDomainEvents(DbContext? context)
    {
        if (context == null || _domainEventDispatcher == null)
            return;

        PostSaveDomainEvents.DiscardStale(context);
        if (PostSaveDomainEvents.HasCarried(context))
        {
            // As for any event with a post-save handler: a synchronous save cannot run them, and nothing changed yet
            throw new InvalidOperationException(
                "This context holds post-save domain events of an earlier SaveChangesAsync that failed, or ran with " +
                "acceptAllChangesOnSuccess: false in a transaction that was not committed; this save writes their changes again. Call SaveChangesAsync() so " +
                "their post-save handlers can run, or give the changes up first (ChangeTracker.Clear() or AcceptAllChanges()).");
        }

        for (var pass = 1; ; pass++)
        {
            var (entitiesWithEvents, domainEvents) = CollectDomainEvents(context);
            if (domainEvents.Count == 0)
                return;
            if (pass > _maxDispatchPasses)
                throw TooManyPasses(domainEvents);
            if (pass > 1)
                CaptureOutbox(context);

            // Dispatch first: if the dispatcher refuses (throws), the events stay pending for a later SaveChangesAsync.
            // Then remove exactly the dispatched events: the dispatcher may have raised new ones for the next pass.
            _domainEventDispatcher.Dispatch(domainEvents);
            foreach (var entity in entitiesWithEvents)
            {
                foreach (var dispatched in domainEvents)
                    entity.RemoveDomainEvent(dispatched);
            }
            if (_maxDispatchPasses == 1)
                return;
        }
    }

    private async Task DispatchDomainEventsAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context == null || _domainEventDispatcher == null)
            return;

        // A save that failed where no failure callback runs (an interceptor after the library's bridge threw) left
        // nothing behind for this one, and events held for a transaction that has ended must never run on a later
        // commit
        PostSaveDomainEvents.TakeSaved(context);
        PostSaveDomainEvents.DiscardStale(context);

        List<IDomainEvent>? dispatched = null;
        List<(IDomainEvent Event, object Source)>? sources = null;
        for (var pass = 1; ; pass++)
        {
            var (entitiesWithEvents, domainEvents) = CollectDomainEvents(context);
            if (domainEvents.Count == 0)
                break;
            if (pass > _maxDispatchPasses)
                throw TooManyPasses(domainEvents);
            if (pass > 1)
                CaptureOutbox(context);

            foreach (var entity in entitiesWithEvents)
            {
                foreach (var domainEvent in entity.DomainEvents)
                    (sources ??= []).Add((domainEvent, entity));
            }

            // Clear events before dispatching to avoid duplicate processing
            entitiesWithEvents.ForEach(e => e.ClearDomainEvents());
            (dispatched ??= []).AddRange(domainEvents);
            await _domainEventDispatcher.DispatchAsync(domainEvents, cancellationToken);

            // One pass (the default): events raised by the handlers are dispatched by the next save
            if (_maxDispatchPasses == 1)
                break;
        }

        if (dispatched != null)
            PostSaveDomainEvents.Saving(context, dispatched, sources);
    }

    /// <summary>
    /// Before a later pass removes the events raised by handlers: lets the transactional outbox (<c>WithOutbox()</c>)
    /// add the rows of the integration events among them. The outbox captures the first pass's events before this
    /// interceptor runs and those still pending after it; without this, events dispatched by a later pass are gone
    /// from their entities when it looks.
    /// </summary>
    private static void CaptureOutbox(DbContext context)
    {
        using var services = DbContextServiceScopes.Acquire(context);
        services.Get<OutboxWriter>()?.Capture(context);
    }

    private InvalidOperationException TooManyPasses(List<IDomainEvent> pending) =>
        new($"Domain event handlers were still raising events after {_maxDispatchPasses} dispatch passes " +
            $"({pending.Count} pending: {string.Join(", ", pending.Select(e => e.GetType().Name).Distinct())}). " +
            "Break the handler cycle or raise DomainEventDispatchOptions.MaxDispatchPasses. Nothing was saved and the " +
            "pending events are still on their entities.");

    private static (List<IHasDomainEvents> Entities, List<IDomainEvent> Events) CollectDomainEvents(DbContext context)
    {
        var entitiesWithEvents = context.ChangeTracker.Entries<IHasDomainEvents>()
            .Where(e => e.Entity.DomainEvents.Count > 0)
            .Select(e => e.Entity)
            .ToList();

        var domainEvents = entitiesWithEvents
            .SelectMany(e => e.DomainEvents)
            .ToList();

        return (entitiesWithEvents, domainEvents);
    }
}
