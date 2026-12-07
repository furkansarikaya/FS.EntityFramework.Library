using FS.EntityFramework.Library.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Completes the post-save domain events of saves that ran in a transaction the library did not commit (see
/// <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>). Held events belong to their transaction: they run only
/// for its commit, never after a rollback, and those still held when the transaction has ended are discarded (with a
/// warning) by the context's next save or unit of work transaction.
/// </summary>
public static class PostSaveDomainEventExtensions
{
    /// <summary>
    /// Runs the <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>s of the events held for
    /// <paramref name="committedTransaction"/>, which you committed yourself (<c>await transaction.CommitAsync()</c>).
    /// Call it right after the commit, before the next save of the context. Events of other transactions are not
    /// touched. <c>IUnitOfWork.CommitTransactionAsync()</c> does this for its own transaction.
    /// </summary>
    /// <param name="context">The context whose saves ran in the transaction.</param>
    /// <param name="committedTransaction">The committed transaction (from <c>Database.BeginTransactionAsync()</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static Task DispatchPostSaveDomainEventsAsync(this DbContext context, IDbContextTransaction committedTransaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(committedTransaction);
        return PostSaveDomainEvents.DispatchAsync(context,
            new PostSaveDomainEvents.TransactionKey(committedTransaction.TransactionId, null), cancellationToken);
    }

    /// <summary>
    /// Runs the <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>s of the events held for ambient
    /// <see cref="System.Transactions.TransactionScope"/> transactions that committed. Call it after the scope was
    /// completed and disposed. Events of an aborted scope are discarded when it ends, without a call.
    /// </summary>
    /// <param name="context">The context whose saves ran in the scope.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static Task DispatchPostSaveDomainEventsAsync(this DbContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return PostSaveDomainEvents.DispatchAsync(context, null, cancellationToken);
    }

    /// <summary>
    /// Discards the events held for <paramref name="transaction"/>, which was rolled back, so their post-save handlers
    /// never run. Optional: they would never run anyway, and are dropped by the next save. <c>IUnitOfWork</c> does
    /// this for its own transaction.
    /// </summary>
    /// <param name="context">The context whose saves ran in the transaction.</param>
    /// <param name="transaction">The rolled back transaction.</param>
    /// <returns>The number of discarded events.</returns>
    public static int DiscardPostSaveDomainEvents(this DbContext context, IDbContextTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(transaction);
        return PostSaveDomainEvents.Take(context, new PostSaveDomainEvents.TransactionKey(transaction.TransactionId, null))?.Count ?? 0;
    }

    /// <summary>Discards every post-save event held for any transaction of <paramref name="context"/>.</summary>
    /// <param name="context">The context.</param>
    /// <returns>The number of discarded events.</returns>
    public static int DiscardPostSaveDomainEvents(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return PostSaveDomainEvents.DiscardAll(context);
    }
}
