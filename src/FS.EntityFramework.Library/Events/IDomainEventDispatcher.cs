using FS.EntityFramework.Library.Common;

namespace FS.EntityFramework.Library.Events;

/// <summary>
/// Interface for dispatching domain events to their respective handlers
/// </summary>
public interface IDomainEventDispatcher
{
    /// <summary>
    /// Dispatches a single domain event to its handlers
    /// </summary>
    /// <param name="domainEvent">The domain event to dispatch</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A task representing the asynchronous operation</returns>
    Task DispatchAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Dispatches multiple domain events to their handlers
    /// </summary>
    /// <param name="domainEvents">The domain events to dispatch</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A task representing the asynchronous operation</returns>
    Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default);

    /// <summary>
    /// Dispatches domain events synchronously. Called by <c>DomainEventInterceptor</c> when the application uses
    /// the synchronous <c>DbContext.SaveChanges()</c>, before anything is written to the database.
    /// </summary>
    /// <param name="domainEvents">The pending domain events (never empty).</param>
    /// <remarks>
    /// <para>
    /// Domain event handlers (<see cref="IDomainEventHandler{TDomainEvent}"/>) are asynchronous, and running them
    /// from a synchronous call would mean blocking on a task (sync-over-async), which can deadlock or starve the
    /// thread pool. The default implementation therefore throws <see cref="InvalidOperationException"/>; the
    /// interceptor then aborts the save, nothing is written and the events stay on their entities, so a
    /// following <c>SaveChangesAsync()</c> still dispatches them.
    /// </para>
    /// <para>
    /// Override it in a custom dispatcher whose dispatching is genuinely synchronous (for example one that only
    /// appends the events to an outbox list).
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Synchronous dispatch is not supported by this dispatcher.</exception>
    void Dispatch(IReadOnlyList<IDomainEvent> domainEvents) =>
        throw new InvalidOperationException(
            $"{GetType().Name} does not support synchronous dispatch of domain events, and SaveChanges() was called " +
            $"with {domainEvents.Count} pending domain event(s). Call SaveChangesAsync() instead. Nothing was saved.");

    /// <summary>
    /// Runs the <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>s of events whose save has been committed.
    /// Called by <c>DomainEventInterceptor</c> after <c>SaveChangesAsync()</c>, or after the commit of the transaction
    /// the save ran in (see <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>).
    /// </summary>
    /// <param name="domainEvents">The events, in the order they were dispatched (never empty).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <remarks>
    /// The default implementation does nothing, so a custom dispatcher written for earlier versions ignores post-save
    /// handlers; implement it to support them. An exception thrown here reaches the caller of
    /// <c>SaveChangesAsync()</c>/<c>CommitTransactionAsync()</c> although the data is committed: the default dispatcher
    /// isolates handler failures instead.
    /// </remarks>
    Task DispatchAfterSaveAsync(IReadOnlyList<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
