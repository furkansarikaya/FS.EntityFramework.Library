using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// The stamp of one save: the time (read once from the clock) and the user that <see cref="AuditInterceptor"/> and
/// <see cref="SoftDeleteInterceptor"/> write, the entities audit already stamped and those whose delete was already
/// decided (two sets: an entity stamped as modified that a handler then removes must still be soft-deleted). The asynchronous
/// save runs both again after the domain event handlers (<see cref="HandlerChangesStep"/>), for what the handlers
/// added, changed or removed; that second pass reuses this stamp, so one save writes one timestamp and touches no
/// entity twice.
/// </summary>
/// <remarks>
/// The bridge creates one per <c>SavingChanges</c> call and makes it the context's current stamp for the length of
/// the call (<see cref="Enter"/>); the previous one is restored when the call ends, also when it throws, so a save run
/// by a handler inside the save has its own stamp and leaves the outer one intact.
/// </remarks>
internal sealed class SaveStamp
{
    private static readonly ConditionalWeakTable<DbContext, SaveStamp> Current = new();

    private DateTime? _now;

    /// <summary>
    /// The entities audit must not stamp again: those it stamped (added, modified) and those soft-deleted (only their
    /// soft delete columns are written).
    /// </summary>
    public HashSet<object> Stamped { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The <see cref="Common.ISoftDelete"/> entities whose delete was decided (converted, or left a real delete); see
    /// <see cref="SoftDeleteConversion.Apply"/>.
    /// </summary>
    public HashSet<object> SoftDeleteDecided { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The audit user of the first pass (<see cref="AuditInterceptor"/>).</summary>
    public string? AuditUser { get; set; }

    /// <summary>The time of this save: read from <paramref name="clock"/> the first time, the same value afterwards.</summary>
    public DateTime Now(Func<DateTime> clock) => _now ??= clock();

    /// <summary>The current stamp of <paramref name="context"/>'s save, or <see langword="null"/> outside the bridge.</summary>
    public static SaveStamp? Of(DbContext context) => Current.TryGetValue(context, out var stamp) ? stamp : null;

    /// <summary>Makes <paramref name="stamp"/> the current stamp of <paramref name="context"/> until the scope is disposed.</summary>
    public static Scope Enter(DbContext? context, SaveStamp stamp)
    {
        if (context == null)
            return default;
        var previous = Of(context);
        Current.AddOrUpdate(context, stamp);
        return new Scope(context, previous);
    }

    /// <summary>Restores the previous stamp of the context.</summary>
    public readonly struct Scope(DbContext? context, SaveStamp? previous) : IDisposable
    {
        public void Dispose()
        {
            if (context == null)
                return;
            if (previous == null)
                Current.Remove(context);
            else
                Current.AddOrUpdate(context, previous);
        }
    }
}

/// <summary>
/// Asynchronous save, after the domain event handlers: stamps the entities they added or changed and soft-deletes the
/// <see cref="Common.ISoftDelete"/> entities they removed (<see cref="AuditInterceptor"/>, else
/// <see cref="SoftDeleteInterceptor"/>), with the stamp of the save's first pass. Does nothing for the other members.
/// </summary>
internal sealed class HandlerChangesStep(AuditInterceptor? audit, SoftDeleteInterceptor? softDelete, SaveStamp stamp) : SaveChangesInterceptor
{
    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context)
        {
            // With audit the soft delete interceptor finds nothing left to convert (as in the first pass)
            if (audit != null)
                audit.StampHandlerChanges(context, stamp);
            else
                softDelete?.ConvertHandlerChanges(context, stamp);
        }

        return ValueTask.FromResult(result);
    }
}
