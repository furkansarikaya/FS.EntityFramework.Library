using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace FS.EntityFramework.Library.Domain;

/// <summary>
/// Thrown by <c>SaveChanges</c> when <c>WithOptimisticConcurrency()</c> is configured and an aggregate root was changed
/// or deleted by another operation since it was loaded (its concurrency token no longer matches).
/// </summary>
/// <remarks>
/// A <see cref="DbUpdateConcurrencyException"/>, not a <see cref="DomainException"/>: existing
/// <c>catch (DbUpdateConcurrencyException)</c> blocks and EF Core's conflict resolution
/// (<see cref="DbUpdateException.Entries"/>, <c>GetDatabaseValues()</c>, <c>OriginalValues.SetValues(...)</c>) keep
/// working. <see cref="DbUpdateException.Entries"/> holds every conflicting entry; the exception EF Core would have
/// thrown is the <see cref="Exception.InnerException"/>.
/// </remarks>
public sealed class ConcurrencyConflictException : DbUpdateConcurrencyException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ConcurrencyConflictException"/> class.
    /// </summary>
    /// <param name="aggregateType">The type of the conflicting aggregate root.</param>
    /// <param name="id">The aggregate's identifier, when it has a single-column key.</param>
    /// <param name="innerException">
    /// The concurrency exception EF Core would have thrown; its <see cref="DbUpdateException.Entries"/> are this
    /// exception's entries.
    /// </param>
    public ConcurrencyConflictException(Type aggregateType, object? id, DbUpdateConcurrencyException innerException)
        : base(
            $"{(aggregateType ?? throw new ArgumentNullException(nameof(aggregateType))).Name} with ID '{id}' was changed by another operation",
            innerException ?? throw new ArgumentNullException(nameof(innerException)))
    {
        AggregateType = aggregateType;
        Id = id;
        _conflict = innerException;
    }

    private readonly DbUpdateConcurrencyException _conflict;

    /// <summary>
    /// Gets the entries that were involved in the conflict: the same <see cref="EntityEntry"/> instances as EF Core's
    /// exception, so <c>GetDatabaseValues()</c> and <c>OriginalValues.SetValues(...)</c> work on them.
    /// </summary>
    public override IReadOnlyList<EntityEntry> Entries => _conflict.Entries;

    /// <summary>Gets the error code for programmatic handling: <c>CONCURRENCY_CONFLICT</c>.</summary>
    public string ErrorCode => "CONCURRENCY_CONFLICT";

    /// <summary>Gets the type of the conflicting aggregate root.</summary>
    public Type AggregateType { get; }

    /// <summary>Gets the aggregate's identifier, or <see langword="null"/> for a composite key.</summary>
    public object? Id { get; }
}
