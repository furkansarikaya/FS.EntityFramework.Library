using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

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
    /// columns (<c>IsDeleted = true</c>, <c>DeletedAt = now</c>, <c>DeletedBy = currentUser</c>) and keeps its loaded
    /// dependents (see <see cref="KeepDependents"/>). Does nothing while a hard delete is requested.
    /// </summary>
    /// <param name="context">The DbContext to process.</param>
    /// <param name="now">The deletion time (UTC).</param>
    /// <param name="currentUser">The user, or <see langword="null"/> when no user is known (soft delete without audit).</param>
    /// <returns>The number of entities soft-deleted.</returns>
    internal static int Apply(DbContext context, DateTime now, string? currentUser)
    {
        // Hard delete requested (HardDeleteAsync): keep the deletes; the request ends in SavedChanges
        if (context.IsBypassSoftDeleteEnabled())
            return 0;

        var softDeleteEntries = context.ChangeTracker.Entries<ISoftDelete>()
            .Where(e => e.State == EntityState.Deleted)
            .ToList();

        var count = 0;
        var keptDependents = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var tracked = softDeleteEntries.Count == 0 ? [] : context.ChangeTracker.Entries().ToList(); // one DetectChanges
        foreach (var entry in softDeleteEntries)
        {
            entry.State = EntityState.Unchanged;

            // EF Core runs DetectChanges after this interceptor: pending edits of the deleted entity would turn it
            // back into a full update, so they are accepted here and only the soft delete columns are written.
            AcceptCurrentValues(entry);

            // EF Core cascades a Remove() to the loaded dependents at once (owned and ordinary ones: deleted, or their
            // foreign key set to null). The entity is not deleted, so neither are its dependents.
            KeepDependents(entry, tracked, keptDependents);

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

            count++;
        }
        return count;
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
    /// Undoes what EF Core's cascade did to the tracked dependents of a soft-deleted entity, recursively. A soft delete
    /// must not lose data that a hard delete would have removed or orphaned:
    /// <list type="bullet">
    /// <item>Dependents cascaded to Deleted (owned types and required relationships) that implement
    /// <see cref="ISoftDelete"/> stay Deleted here and are soft-deleted by the caller like any other ISoftDelete entry:
    /// that is what the delete asked for, and it stays recoverable.</item>
    /// <item>Other dependents cascaded to Deleted are put back to Unchanged (their pending edits are discarded, like
    /// the soft-deleted entity's own), and so are their dependents.</item>
    /// <item>Dependents of optional relationships whose foreign key EF Core set to null get the key back.</item>
    /// </list>
    /// Dependents that are not loaded are not touched by EF Core and are not touched here.
    /// </summary>
    private static void KeepDependents(EntityEntry principal, List<EntityEntry> tracked, HashSet<object> visited)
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
                    if (dependent.Entity is ISoftDelete)
                        continue; // soft-deleted by Apply (it is one of its entries)

                    dependent.State = EntityState.Unchanged;
                    AcceptCurrentValues(dependent);
                    KeepDependents(dependent, tracked, visited);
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
