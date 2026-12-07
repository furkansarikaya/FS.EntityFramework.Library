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
        SoftDeleteConversion.EndHardDeleteRequest(eventData.Context);
        return base.SavedChanges(eventData, result);
    }

    /// <inheritdoc cref="SavedChanges(SaveChangesCompletedEventData, int)" />
    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        SoftDeleteConversion.EndHardDeleteRequest(eventData.Context);
        return base.SavedChangesAsync(eventData, result, cancellationToken);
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
        var deletedCount = SoftDeleteConversion.Apply(context, now, currentUser);
        FSEntityFrameworkTracing.AddSoftDeleteCount(deletedCount);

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
