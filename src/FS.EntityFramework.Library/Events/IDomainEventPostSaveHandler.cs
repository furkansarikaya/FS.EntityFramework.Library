using FS.EntityFramework.Library.Common;

namespace FS.EntityFramework.Library.Events;

/// <summary>
/// Handles a domain event after the save that dispatched it has been written and committed: for side effects that
/// must not happen when the save fails (sending a message, calling another system, invalidating a cache).
/// </summary>
/// <typeparam name="TDomainEvent">The domain event type.</typeparam>
/// <remarks>
/// <para>
/// An <see cref="IDomainEventHandler{TDomainEvent}"/> runs inside <c>SaveChangesAsync()</c>, before the rows are
/// written; a post-save handler runs after <c>SaveChangesAsync()</c> succeeded, for every event dispatched by that
/// save (all dispatch passes). It never runs when the save fails or is canceled.
/// </para>
/// <para>
/// When the save ran inside a transaction the library did not start (<c>Database.BeginTransaction()</c>,
/// <c>IUnitOfWork.BeginTransactionAsync()</c>, an execution strategy transaction or an ambient
/// <c>TransactionScope</c>), the library cannot know whether that transaction will commit. The events are then held
/// on the context instead of being handled early: <c>IUnitOfWork.CommitTransactionAsync()</c> and
/// <c>IDomainUnitOfWork.CommitTransactionAsync()</c> run them after a successful commit and the rollback methods
/// discard them. The held events belong to their transaction: they run only for its commit, never after a rollback or
/// on another transaction's commit. With a transaction of your own call
/// <c>context.DispatchPostSaveDomainEventsAsync(transaction)</c> right after committing it (a <c>TransactionScope</c>:
/// <c>context.DispatchPostSaveDomainEventsAsync()</c> after it completed; an aborted scope drops its events). Events
/// of a transaction that ended without that call are discarded, with a warning, by the next save or unit of work
/// transaction of the context; events still held when a pooled context is returned to the pool are discarded.
/// </para>
/// <para>
/// Handlers run with the default dispatcher's <see cref="DomainEventDispatchOptions"/> (parallel or sequential,
/// order), but a failure is always isolated (logged and counted): the data is already committed, so the exception does
/// not reach the caller. Only <c>SaveChangesAsync()</c> runs them; the default dispatcher refuses the synchronous
/// <c>SaveChanges()</c> for an event that has a post-save handler. A custom <see cref="IDomainEventDispatcher"/> runs
/// them by implementing <see cref="IDomainEventDispatcher.DispatchAfterSaveAsync"/>.
/// </para>
/// </remarks>
public interface IDomainEventPostSaveHandler<in TDomainEvent> where TDomainEvent : IDomainEvent
{
    /// <summary>Handles the event after its save was committed.</summary>
    /// <param name="domainEvent">The domain event.</param>
    /// <param name="cancellationToken">The token of the call that ran the handlers.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task HandleAfterSave(TDomainEvent domainEvent, CancellationToken cancellationToken = default);
}
