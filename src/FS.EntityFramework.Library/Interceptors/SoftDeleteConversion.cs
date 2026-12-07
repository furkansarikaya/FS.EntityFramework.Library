using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// The conversion of a delete into a soft delete, shared by <see cref="AuditInterceptor"/> and
/// <see cref="SoftDeleteInterceptor"/> so that it runs with audit, without audit (<c>WithSoftDelete()</c> alone), and
/// exactly once when both are configured (the first one leaves no Deleted <see cref="ISoftDelete"/> entry behind).
/// </summary>
internal static class SoftDeleteConversion
{
    /// <summary>
    /// After a successful save, ends a pending hard delete request (<c>HardDeleteAsync</c>): the next save soft
    /// deletes again. Idempotent.
    /// </summary>
    /// <param name="context">The context, or <see langword="null"/>.</param>
    internal static void EndHardDeleteRequest(DbContext? context)
    {
        if (context != null && context.IsBypassSoftDeleteEnabled())
            context.DisableBypassSoftDelete();
    }

    /// <summary>
    /// Turns every tracked <see cref="ISoftDelete"/> entity in the Deleted state into an update of its soft delete
    /// columns (<c>IsDeleted = true</c>, <c>DeletedAt = now</c>, <c>DeletedBy = currentUser</c>), except the entities
    /// whose hard delete was requested (<c>HardDeleteAsync</c>) and what their delete cascades to: those stay real
    /// deletes. The request covers only those entities; every other delete of the same save is still converted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Contexts configured by the library defer cascade and orphan deletion to <c>SaveChanges</c>
    /// (<see cref="Infrastructure.FSChangeTrackerFactory"/>). This runs before EF Core cascades, so a soft-deleted
    /// entity never cascades: nothing below it changes, and every explicit change the application made to other
    /// entities (a removed dependent, a foreign key set to null) is saved as made. Afterwards it lets EF Core cascade
    /// what is really deleted (<see cref="ChangeTracker.CascadeChanges"/>) and soft-deletes the
    /// <see cref="ISoftDelete"/> orphans that cascade produced. An <see cref="ISoftDelete"/> entity whose principal is
    /// really deleted stays Deleted: the database deletes it with its principal anyway (or the foreign key would
    /// reject the principal's delete), and converting it would only be undone by the next cascade.
    /// </para>
    /// <para>
    /// Termination: every entry is converted at most once and a pass ends the loop when it converts nothing, so the
    /// loop runs at most once per tracked entry (before, a hard-deleted principal re-cascaded to its converted
    /// <see cref="ISoftDelete"/> dependents on every pass and <c>SaveChanges</c> never returned).
    /// </para>
    /// <para>
    /// A context whose cascade timing is immediate (changed by the application, <c>UseInternalServiceProvider</c>, or an
    /// <see cref="AuditInterceptor"/> added without <c>Build()</c>) has already cascaded at <c>Remove()</c>; for it the
    /// loaded dependents are restored afterwards (<see cref="KeepDependents"/>), which cannot tell a cascade from an
    /// explicit change made before the save.
    /// </para>
    /// </remarks>
    /// <param name="context">The DbContext to process.</param>
    /// <param name="now">The deletion time (UTC).</param>
    /// <param name="currentUser">The user, or <see langword="null"/> when no user is known (soft delete without audit).</param>
    /// <param name="done">
    /// The entities an earlier call of the same save already decided (see <see cref="SaveStamp"/>): they are left as
    /// they are. Every <see cref="ISoftDelete"/> entity this call converts or leaves Deleted is added, so a second call
    /// after the domain event handlers converts only what the handlers removed. <see langword="null"/> outside the
    /// library's save bridge.
    /// </param>
    /// <returns>The number of entities soft-deleted.</returns>
    internal static int Apply(DbContext context, DateTime now, string? currentUser, HashSet<object>? done = null)
    {
        var tracker = context.ChangeTracker;
        var count = tracker.CascadeDeleteTiming != CascadeTiming.OnSaveChanges || tracker.DeleteOrphansTiming != CascadeTiming.OnSaveChanges
            ? ApplyAfterImmediateCascade(context, now, currentUser, done)
            : ApplyBeforeCascade(context, now, currentUser, done);

        if (done != null)
        {
            // Decided by this call: converted (now Modified) or left a real delete
            foreach (var entry in context.ChangeTracker.Entries<ISoftDelete>())
            {
                if (entry.State is EntityState.Deleted || (entry.State is EntityState.Modified && entry.Property(e => e.IsDeleted).IsModified))
                    done.Add(entry.Entity);
            }
        }

        return count;
    }

    private static int ApplyBeforeCascade(DbContext context, DateTime now, string? currentUser, HashSet<object>? done)
    {
        var tracker = context.ChangeTracker;

        // First pass: what the application removed itself (nothing has cascaded yet). Later passes: what the cascade
        // deleted, except dependents of a really deleted principal.
        var converted = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var convertedEntries = new List<EntityEntry<ISoftDelete>>();
        var explicitPass = true;
        while (true)
        {
            // An entity whose hard delete was requested stays Deleted; its cascade is real (later passes leave the
            // dependents of a really deleted principal Deleted)
            var deleted = DeletedSoftDeletableEntries(context)
                .Where(e => !converted.Contains(e.Entity) && done?.Contains(e.Entity) != true && !context.IsHardDeleteEntity(e.Entity))
                .ToList();
            if (!explicitPass)
            {
                var principals = DeletedPrincipals.Of(context);
                deleted.RemoveAll(principals.IsDependentOfDeletedPrincipal);
                if (deleted.Count == 0)
                {
                    // An entity converted in the explicit pass whose principal is really deleted was cascaded to
                    // Deleted again and is hard-deleted: it is not counted as soft-deleted
                    return convertedEntries.Count(e => e.State != EntityState.Deleted);
                }
            }

            foreach (var entry in deleted)
            {
                SoftDelete(entry, now, currentUser);
                converted.Add(entry.Entity);
                convertedEntries.Add(entry);
            }
            explicitPass = false;

            // Cascade what is really deleted and delete orphans now (EF Core would do it at save time anyway); the
            // soft-deleted entities are no longer Deleted, so nothing cascades from them.
            tracker.CascadeChanges();
        }
    }

    /// <summary>
    /// The Deleted entries of a context, indexed by key values per key on first use, to find whether an entry's
    /// principal (through any of its foreign keys, by original value) is being deleted. Key values are compared with
    /// the key properties' key comparers (typed: full DateTime precision, value converters, custom comparers).
    /// </summary>
    private sealed class DeletedPrincipals(List<EntityEntry> deleted)
    {
        private readonly List<EntityEntry> _deleted = deleted;
        private readonly Dictionary<IKey, HashSet<object?[]>> _byKey = [];

        /// <summary>The principals are every Deleted entry of <paramref name="context"/>.</summary>
        public static DeletedPrincipals Of(DbContext context) =>
            new(context.ChangeTracker.Entries().Where(e => e.State == EntityState.Deleted).ToList());

        public bool IsDependentOfDeletedPrincipal(EntityEntry entry)
        {
            foreach (var foreignKey in entry.Metadata.GetForeignKeys())
            {
                var values = foreignKey.Properties.Select(p => entry.Property(p).OriginalValue).ToArray();
                if (values.Any(v => v == null))
                    continue;
                if (Index(foreignKey.PrincipalKey).Contains(values))
                    return true;
            }
            return false;
        }

        private HashSet<object?[]> Index(IKey key)
        {
            if (_byKey.TryGetValue(key, out var set))
                return set;
            set = new HashSet<object?[]>(
                _deleted.Where(e => key.DeclaringEntityType.IsAssignableFrom(e.Metadata))
                    .Select(e => key.Properties.Select(p => e.Property(p).OriginalValue).ToArray()),
                new KeyValuesComparer(key));
            _byKey[key] = set;
            return set;
        }
    }

    /// <summary>Compares key value tuples with each key property's key value comparer.</summary>
    private sealed class KeyValuesComparer(IKey key) : IEqualityComparer<object?[]>
    {
        private readonly Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer[] _comparers =
            key.Properties.Select(p => p.GetKeyValueComparer()).ToArray();

        public bool Equals(object?[]? x, object?[]? y)
        {
            if (x == null || y == null || x.Length != _comparers.Length || y.Length != _comparers.Length)
                return ReferenceEquals(x, y);
            for (var i = 0; i < _comparers.Length; i++)
            {
                if (x[i] == null || y[i] == null)
                {
                    if (x[i] != null || y[i] != null)
                        return false;
                }
                else if (!_comparers[i].Equals(x[i], y[i]))
                {
                    return false;
                }
            }
            return true;
        }

        public int GetHashCode(object?[] values)
        {
            var hash = new HashCode();
            for (var i = 0; i < values.Length && i < _comparers.Length; i++)
                hash.Add(values[i] == null ? 0 : _comparers[i].GetHashCode(values[i]!));
            return hash.ToHashCode();
        }
    }

    private static List<EntityEntry<ISoftDelete>> DeletedSoftDeletableEntries(DbContext context) =>
        context.ChangeTracker.Entries<ISoftDelete>().Where(e => e.State == EntityState.Deleted).ToList();

    /// <summary>
    /// With immediate cascade timing: the Deleted entities whose hard delete was requested, and the Deleted entities
    /// that depend on one of them (transitively), which EF Core cascaded at <c>Remove()</c>. Empty when no hard delete
    /// is requested.
    /// </summary>
    private static HashSet<object> HardDeletedWithCascade(DbContext context)
    {
        var result = new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (!context.IsBypassSoftDeleteEnabled())
            return result;

        var deleted = context.ChangeTracker.Entries().Where(e => e.State == EntityState.Deleted).ToList();
        var roots = deleted.Where(e => context.IsHardDeleteEntity(e.Entity)).ToList();
        var pending = deleted.Except(roots).ToList();
        foreach (var root in roots)
            result.Add(root.Entity);

        // Each round adds the dependents of what the previous rounds added; ends when a round adds nothing
        var added = roots;
        while (added.Count != 0 && pending.Count != 0)
        {
            var principals = new DeletedPrincipals(added);
            added = pending.Where(principals.IsDependentOfDeletedPrincipal).ToList();
            foreach (var entry in added)
            {
                result.Add(entry.Entity);
                pending.Remove(entry);
            }
        }
        return result;
    }

    /// <summary>
    /// The conversion for a context that already cascaded at <c>Remove()</c>: restores what the cascade did to the
    /// loaded dependents of every soft-deleted entity, then converts the <see cref="ISoftDelete"/> entries that are
    /// still Deleted.
    /// </summary>
    private static int ApplyAfterImmediateCascade(DbContext context, DateTime now, string? currentUser, HashSet<object>? done)
    {
        var softDeleteEntries = DeletedSoftDeletableEntries(context);
        if (done != null)
            softDeleteEntries.RemoveAll(e => done.Contains(e.Entity));
        if (softDeleteEntries.Count == 0)
            return 0;

        // A requested hard delete and what it cascaded to stay real deletes
        var hardDeleted = HardDeletedWithCascade(context);
        if (hardDeleted.Count != 0)
        {
            softDeleteEntries.RemoveAll(e => hardDeleted.Contains(e.Entity));
            if (softDeleteEntries.Count == 0)
                return 0;
        }

        // First undo the cascades (an ISoftDelete entry reached only through a restored dependent is restored too),
        // then soft-delete what is still Deleted
        var kept = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var tracked = context.ChangeTracker.Entries().ToList(); // one DetectChanges
        foreach (var entry in softDeleteEntries)
            KeepDependents(entry, tracked, kept, restoreSoftDeletable: false);

        var count = 0;
        foreach (var entry in softDeleteEntries.Where(e => e.State == EntityState.Deleted))
        {
            SoftDelete(entry, now, currentUser);
            count++;
        }
        return count;
    }

    /// <summary>Turns one Deleted entry into an update of its soft delete columns only.</summary>
    private static void SoftDelete(EntityEntry<ISoftDelete> entry, DateTime now, string? currentUser)
    {
        entry.State = EntityState.Unchanged;

        // EF Core runs DetectChanges after this interceptor: pending edits of the deleted entity would turn it back
        // into a full update, so they are accepted here and only the soft delete columns are written.
        AcceptCurrentValues(entry);

        // Only the soft delete columns change
        var entity = entry.Entity;
        entity.IsDeleted = true;
        entity.DeletedAt = now;
        entity.DeletedBy = currentUser;

        // ... and only they are written
        entry.Property(e => e.IsDeleted).IsModified = true;
        entry.Property(e => e.DeletedAt).IsModified = true;
        entry.Property(e => e.DeletedBy).IsModified = true;

        // Complex properties are not part of a soft delete update
        foreach (var complex in entry.ComplexProperties)
            complex.IsModified = false;

        // Neither are references to other entities
        foreach (var reference in entry.References)
            reference.IsModified = false;
    }

    /// <summary>
    /// Makes the current values of an entry its original values (keys and concurrency tokens excluded), so that
    /// DetectChanges does not mark them modified.
    /// </summary>
    private static void AcceptCurrentValues(EntityEntry entry)
    {
        foreach (var property in entry.Properties)
        {
            if (!property.Metadata.IsPrimaryKey() && !property.Metadata.IsConcurrencyToken)
                property.OriginalValue = property.CurrentValue;
        }

        foreach (var complex in entry.ComplexProperties)
        {
            foreach (var property in complex.Properties)
                property.OriginalValue = property.CurrentValue;
        }
    }

    /// <summary>
    /// Only for contexts with immediate cascade timing (see <see cref="Apply"/>). Undoes what EF Core's cascade did to
    /// the tracked dependents of a soft-deleted entity, recursively. A soft delete must not lose data that a hard delete
    /// would have removed or orphaned:
    /// <list type="bullet">
    /// <item>Direct dependents cascaded to Deleted that implement <see cref="ISoftDelete"/> stay Deleted here and are
    /// soft-deleted by the caller. Deeper ones (reached through a restored dependent) are restored.</item>
    /// <item>Other dependents cascaded to Deleted are put back to Unchanged (their pending edits are discarded, like
    /// the soft-deleted entity's own), and so are their dependents.</item>
    /// <item>Dependents of optional relationships whose foreign key EF Core set to null get the key back.</item>
    /// </list>
    /// Dependents that are not loaded are not touched by EF Core and are not touched here. A dependent the application
    /// deleted or detached itself before the save cannot be told apart from a cascade and is restored too.
    /// </summary>
    private static void KeepDependents(EntityEntry principal, List<EntityEntry> tracked, HashSet<object> visited, bool restoreSoftDeletable)
    {
        foreach (var foreignKey in principal.Metadata.GetReferencingForeignKeys())
        {
            var principalKey = foreignKey.PrincipalKey.Properties.Select(p => principal.Property(p).OriginalValue).ToArray();

            foreach (var dependent in tracked)
            {
                if (ReferenceEquals(dependent.Entity, principal.Entity) ||
                    !foreignKey.DeclaringEntityType.IsAssignableFrom(dependent.Metadata) ||
                    !foreignKey.Properties.Select(p => dependent.Property(p).OriginalValue).SequenceEqual(principalKey) ||
                    !visited.Add(dependent.Entity))
                    continue;

                if (dependent.State == EntityState.Deleted)
                {
                    // Directly below a soft-deleted entity an ISoftDelete dependent is soft-deleted with it; below a
                    // restored dependent it was reached only through that dependent, so it is restored as well
                    if (dependent.Entity is ISoftDelete && !restoreSoftDeletable)
                        continue;

                    dependent.State = EntityState.Unchanged;
                    AcceptCurrentValues(dependent);
                    KeepDependents(dependent, tracked, visited, restoreSoftDeletable: true);
                }
                else if (dependent.State == EntityState.Modified)
                {
                    foreach (var property in foreignKey.Properties.Select(dependent.Property))
                    {
                        if (property.IsModified && property.CurrentValue == null)
                        {
                            property.CurrentValue = property.OriginalValue;
                            property.IsModified = false;
                        }
                    }
                }
            }
        }
    }
}
