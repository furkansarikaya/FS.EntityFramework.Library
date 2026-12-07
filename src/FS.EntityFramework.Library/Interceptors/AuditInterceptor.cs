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

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        UpdateAuditProperties(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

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
        foreach (var entry in softDeleteEntries)
        {
            entry.State = EntityState.Unchanged;

            // EF Core runs DetectChanges after this interceptor: pending edits of the deleted entity would turn it
            // back into a full update, so they are accepted here and only the soft delete columns are written.
            AcceptCurrentValues(entry);

            // Owned dependents were cascaded to Deleted with their owner; for table-split owned types that nulls
            // their columns. A soft-deleted owner keeps its owned data.
            KeepOwnedEntries(entry);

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
    /// Returns the owned dependents of a soft-deleted owner from Deleted to Unchanged, recursively.
    /// </summary>
    private static void KeepOwnedEntries(EntityEntry owner)
    {
        foreach (var navigation in owner.Navigations)
        {
            if (navigation.Metadata is not INavigation { IsOnDependent: false, ForeignKey.IsOwnership: true })
                continue;

            IEnumerable<object> owned = navigation switch
            {
                ReferenceEntry { CurrentValue: { } value } => [value],
                CollectionEntry { CurrentValue: { } values } => values.Cast<object>(),
                _ => []
            };

            foreach (var item in owned.ToList())
            {
                var ownedEntry = owner.Context.Entry(item);
                if (ownedEntry.State != EntityState.Deleted)
                    continue;

                ownedEntry.State = EntityState.Unchanged;
                AcceptCurrentValues(ownedEntry);
                KeepOwnedEntries(ownedEntry);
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