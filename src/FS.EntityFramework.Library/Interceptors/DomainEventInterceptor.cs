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

    /// <summary>
    /// Initializes a new instance of the DomainEventInterceptor class
    /// </summary>
    /// <param name="domainEventDispatcher">Optional domain event dispatcher</param>
    public DomainEventInterceptor(IDomainEventDispatcher? domainEventDispatcher = null)
    {
        _domainEventDispatcher = domainEventDispatcher;
    }

    /// <summary>
    /// Dispatches the pending domain events of all tracked entities through
    /// <see cref="IDomainEventDispatcher.DispatchAsync(IEnumerable{IDomainEvent}, CancellationToken)"/>
    /// before the changes are saved. The events are removed from their entities before dispatching.
    /// </summary>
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
    /// events has a (necessarily asynchronous) handler; the save is then aborted, nothing is written and the
    /// events stay on their entities. Use <c>SaveChangesAsync()</c> when you raise domain events that have handlers.
    /// </summary>
    /// <exception cref="InvalidOperationException">The dispatcher cannot dispatch the pending events synchronously.</exception>
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        DispatchDomainEvents(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    private void DispatchDomainEvents(DbContext? context)
    {
        if (context == null || _domainEventDispatcher == null)
            return;

        var (entitiesWithEvents, domainEvents) = CollectDomainEvents(context);
        if (domainEvents.Count == 0)
            return;

        // Dispatch first: if the dispatcher refuses (throws), the events stay pending for a later SaveChangesAsync
        _domainEventDispatcher.Dispatch(domainEvents);
        entitiesWithEvents.ForEach(e => e.ClearDomainEvents());
    }

    private async Task DispatchDomainEventsAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context == null || _domainEventDispatcher == null)
            return;

        var (entitiesWithEvents, domainEvents) = CollectDomainEvents(context);

        // Clear events before dispatching to avoid duplicate processing
        entitiesWithEvents.ForEach(e => e.ClearDomainEvents());

        if (domainEvents.Count > 0)
        {
            await _domainEventDispatcher.DispatchAsync(domainEvents, cancellationToken);
        }
    }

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
