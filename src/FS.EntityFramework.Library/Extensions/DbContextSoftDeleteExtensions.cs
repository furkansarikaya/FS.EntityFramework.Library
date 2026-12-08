using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Per-context hard delete request (<c>HardDeleteAsync</c>): while it is pending, the audit interceptor keeps deletes
/// as real deletes instead of converting them to soft deletes.
/// </summary>
/// <remarks>
/// Kept in a <see cref="ConditionalWeakTable{TKey,TValue}"/> keyed by the context (weak keys: an entry never keeps a
/// context alive). The request ends after a successful save, and is cleared when a pooled context goes back to the
/// pool (<see cref="Infrastructure.FSContextStateResetter"/>), so it never reaches the next lease.
/// </remarks>
internal static class DbContextSoftDeleteExtensions
{
    private sealed class State
    {
        public HashSet<object> HardDeleteEntities { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private static readonly ConditionalWeakTable<DbContext, State> Store = new();

    internal static void EnableBypassSoftDelete(this DbContext context, object entity) =>
        Store.GetOrCreateValue(context).HardDeleteEntities.Add(entity);

    internal static void DisableBypassSoftDelete(this DbContext context)
    {
        if (Store.TryGetValue(context, out var state))
            state.HardDeleteEntities.Clear();
    }

    internal static bool IsBypassSoftDeleteEnabled(this DbContext context) =>
        Store.TryGetValue(context, out var state) && state.HardDeleteEntities.Count != 0;

    internal static bool IsHardDeleteEntity(this DbContext context, object entity) =>
        Store.TryGetValue(context, out var state) && state.HardDeleteEntities.Contains(entity);

    /// <summary>
    /// Removes all per-context state of <paramref name="context"/> (pool return).
    /// </summary>
    /// <param name="context">The context.</param>
    internal static void ClearState(DbContext context) => Store.Remove(context);
}
