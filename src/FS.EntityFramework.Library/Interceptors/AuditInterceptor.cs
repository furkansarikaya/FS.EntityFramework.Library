using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Interceptor that automatically sets audit properties on entities
/// </summary>
public class AuditInterceptor : SaveChangesInterceptor
{
    private readonly Func<string?> _getCurrentUser;
    private readonly Func<DateTime> _getCurrentTime;
    private readonly FSEntityFrameworkMetrics? _metrics;

    /// <summary>
    /// Cache for PropertyInfo lookups to avoid repeated reflection calls per save operation.
    /// Keyed by <see cref="Type"/> through a <see cref="ConditionalWeakTable{TKey,TValue}"/> so that
    /// collectible (unloadable) assemblies are not kept alive by this cache.
    /// </summary>
    private static readonly ConditionalWeakTable<Type, ConcurrentDictionary<string, PropertyInfo?>> PropertyCache = new();

    /// <summary>
    /// Creates audit interceptor with user provider function
    /// </summary>
    /// <param name="getCurrentUser">Function to get current user identifier</param>
    /// <param name="getCurrentTime">
    /// Legacy override for the audit timestamp. When <see langword="null"/> (the default) the timestamp is
    /// <c>timeProvider.GetUtcNow().UtcDateTime</c>. Prefer passing (or registering) a <see cref="TimeProvider"/>;
    /// when both are supplied this function wins.
    /// </param>
    /// <param name="metrics">Optional metrics instance for recording audit operations</param>
    /// <param name="timeProvider">
    /// The clock used for <c>CreatedAt</c>, <c>UpdatedAt</c> and <c>DeletedAt</c>.
    /// Defaults to <see cref="TimeProvider.System"/>. Audit timestamps are always UTC
    /// (<see cref="DateTimeKind.Utc"/>).
    /// </param>
    public AuditInterceptor(
        Func<string?> getCurrentUser,
        Func<DateTime>? getCurrentTime = null,
        FSEntityFrameworkMetrics? metrics = null,
        TimeProvider? timeProvider = null)
    {
        _getCurrentUser = getCurrentUser;
        if (getCurrentTime != null)
        {
            _getCurrentTime = getCurrentTime;
        }
        else
        {
            var clock = timeProvider ?? TimeProvider.System;
            _getCurrentTime = () => clock.GetUtcNow().UtcDateTime;
        }
        _metrics = metrics;
    }

    /// <summary>
    /// Before a synchronous save, sets the audit properties of added, modified and soft-deleted entities with the
    /// current user and the clock's UTC time.
    /// </summary>
    /// <param name="eventData">The context event data; a <see langword="null"/> context is ignored.</param>
    /// <param name="result">The interception result passed through unchanged.</param>
    /// <returns>The result of the base interceptor.</returns>
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        UpdateAuditProperties(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    /// <summary>
    /// Before an asynchronous save, sets the audit properties exactly as <see cref="SavingChanges"/> does. The audit
    /// work is synchronous, so the token is only passed on to the base interceptor.
    /// </summary>
    /// <param name="eventData">The context event data; a <see langword="null"/> context is ignored.</param>
    /// <param name="result">The interception result passed through unchanged.</param>
    /// <param name="cancellationToken">A token that is forwarded to the base interceptor.</param>
    /// <returns>The result of the base interceptor.</returns>
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        UpdateAuditProperties(eventData.Context);
        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// After a successful save, ends a pending hard delete request (<c>HardDeleteAsync</c>): the next save soft
    /// deletes again. The request is consumed only here, so a save that fails or is canceled keeps it and a retry
    /// still hard deletes.
    /// </summary>
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        EndHardDeleteRequest(eventData.Context);
        return base.SavedChanges(eventData, result);
    }

    /// <inheritdoc cref="SavedChanges(SaveChangesCompletedEventData, int)" />
    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        EndHardDeleteRequest(eventData.Context);
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    private static void EndHardDeleteRequest(DbContext? context)
    {
        if (context != null && context.IsBypassSoftDeleteEnabled())
            context.DisableBypassSoftDelete();
    }

    /// <summary>
    /// Updates audit properties on entities in the given DbContext based on their state.
    /// </summary>
    /// <param name="context">The DbContext to process.</param>
    private void UpdateAuditProperties(DbContext? context)
    {
        if (context == null) return;

        var currentUser = _getCurrentUser?.Invoke();
        var now = _getCurrentTime!.Invoke();

        var addedCount = SetCreationAuditProperties(context, now, currentUser);
        var modifiedCount = SetModificationAuditProperties(context, now, currentUser);
        var deletedCount = SetSoftDeleteAuditProperties(context, now, currentUser);

        if (_metrics != null)
        {
            if (addedCount > 0) _metrics.RecordAuditEntities("added", addedCount);
            if (modifiedCount > 0) _metrics.RecordAuditEntities("modified", modifiedCount);
            if (deletedCount > 0) _metrics.RecordAuditEntities("deleted", deletedCount);
        }
    }

    /// <summary>
    /// Sets creation audit properties for newly added entities.
    /// </summary>
    /// <param name="context">The DbContext to process.</param>
    /// <param name="now">The current date and time.</param>
    /// <param name="currentUser">The current user identifier.</param>
    private static int SetCreationAuditProperties(DbContext context, DateTime now, string? currentUser)
    {
        var count = 0;
        foreach (var entry in context.ChangeTracker.Entries<ICreationAuditableEntity>().Where(e => e.State == EntityState.Added))
        {
            SetProperty(entry.Entity, entry.Entity.GetType(), "CreatedAt", now);
            SetProperty(entry.Entity, entry.Entity.GetType(), "CreatedBy", currentUser);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Sets modification audit properties for updated entities.
    /// </summary>
    /// <param name="context">The DbContext to process.</param>
    /// <param name="now">The current date and time.</param>
    /// <param name="currentUser">The current user identifier.</param>
    private static int SetModificationAuditProperties(DbContext context, DateTime now, string? currentUser)
    {
        var count = 0;
        foreach (var entry in context.ChangeTracker.Entries<IModificationAuditableEntity>().Where(e => e.State == EntityState.Modified))
        {
            SetProperty(entry.Entity, entry.Entity.GetType(), "UpdatedAt", now);
            SetProperty(entry.Entity, entry.Entity.GetType(), "UpdatedBy", currentUser);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Sets soft delete audit properties for deleted entities.
    /// </summary>
    /// <param name="context">The DbContext to process.</param>
    /// <param name="now">The current date and time.</param>
    /// <param name="currentUser">The current user identifier.</param>
    private static int SetSoftDeleteAuditProperties(DbContext context, DateTime now, string? currentUser)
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

            // Sadece gerekli alanları değiştir
            var entity = entry.Entity;
            entity.IsDeleted = true;
            entity.DeletedAt = now;
            entity.DeletedBy = currentUser;
            
            // Sadece bu alanların modified olduğunu belirt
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
                        continue; // soft-deleted by SetSoftDeleteAuditProperties (it is one of its entries)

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

    /// <summary>
    /// Sets audit properties on entity
    /// </summary>
    /// <param name="entity">The entity</param>
    /// <param name="entityType">The entity type</param>
    /// <param name="propertyName">The property name</param>
    /// <param name="value">The value</param>
    private static void SetProperty(object entity, Type entityType, string propertyName, object? value)
    {
        var properties = PropertyCache.GetValue(entityType, static _ => new ConcurrentDictionary<string, PropertyInfo?>());
        var property = properties.GetOrAdd(propertyName, static (name, type) => type.GetProperty(name), entityType);
        if (property != null && property.CanWrite)
        {
            property.SetValue(entity, value);
        }
    }
}