using System.Linq.Expressions;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;

namespace FS.EntityFramework.Library.Repositories;

/// <summary>Set-based operations for <see cref="BaseRepository{TEntity,TKey}"/>.</summary>
public partial class BaseRepository<TEntity, TKey>
    where TEntity : BaseEntity<TKey>
    where TKey : IEquatable<TKey>
{
    /// <summary>Soft-deletes matching rows without loading them into the change tracker.</summary>
    /// <param name="predicate">Rows to soft-delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <exception cref="InvalidOperationException">The entity type does not implement <see cref="ISoftDelete"/>.</exception>
    /// <remarks>Query filters remain active. Tracked instances are not updated.</remarks>
    public virtual Task<int> SoftDeleteWhereAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return _observer.Measure("soft_delete_where", async () =>
        {
            EnsureSoftDeleteEntity();
            var (now, user, _) = GetBulkAuditValues();
            return await SoftDeleteWhereCore(predicate, now, user, cancellationToken);
        });
    }

    /// <summary>Restores matching soft-deleted rows without loading them into the change tracker.</summary>
    /// <param name="predicate">Rows to restore.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <exception cref="InvalidOperationException">The entity type does not implement <see cref="ISoftDelete"/>.</exception>
    /// <remarks>Only the soft-delete filter is ignored. Tracked instances are not updated.</remarks>
    public virtual Task<int> RestoreWhereAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return _observer.Measure("restore_where", async () =>
        {
            EnsureSoftDeleteEntity();
            var (now, user, audit) = GetBulkAuditValues();
            return await DbSet.IgnoreQueryFilters([SoftDeleteQueryFilter.Name]).Where(predicate)
                .Where(entity => EF.Property<bool>(entity, nameof(ISoftDelete.IsDeleted)))
                .ExecuteUpdateAsync(setters =>
                {
                    setters.SetProperty(entity => EF.Property<bool>(entity, nameof(ISoftDelete.IsDeleted)), false)
                        .SetProperty(entity => EF.Property<DateTime?>(entity, nameof(ISoftDelete.DeletedAt)), (DateTime?)null)
                        .SetProperty(entity => EF.Property<string?>(entity, nameof(ISoftDelete.DeletedBy)), (string?)null);
                    StampModification(setters, now, user, audit);
                    IncrementVersion(setters);
                }, cancellationToken);
        });
    }

    /// <summary>Permanently deletes soft-deleted rows, optionally limited to rows deleted before a UTC cutoff.</summary>
    /// <param name="deletedBefore">
    /// Exclusive cutoff; <see langword="null"/> includes all soft-deleted rows, also those without a <c>DeletedAt</c>.
    /// A local time is converted to UTC; <see cref="DateTimeKind.Unspecified"/> is rejected because the delete is irreversible.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <exception cref="InvalidOperationException">The entity type does not implement <see cref="ISoftDelete"/>.</exception>
    /// <exception cref="ArgumentException">The cutoff has <see cref="DateTimeKind.Unspecified"/>.</exception>
    /// <remarks>
    /// Only the soft-delete filter is ignored. Every other query filter (such as the tenant filter) remains active. With a
    /// cutoff, soft-deleted rows whose <c>DeletedAt</c> is null are kept.
    /// </remarks>
    public virtual Task<int> PurgeDeletedAsync(DateTime? deletedBefore = null, CancellationToken cancellationToken = default)
    {
        var utcCutoff = NormalizeCutoff(deletedBefore);
        return _observer.Measure("purge_deleted", async () =>
        {
            EnsureSoftDeleteEntity();
            var query = DbSet.IgnoreQueryFilters([SoftDeleteQueryFilter.Name])
                .Where(entity => EF.Property<bool>(entity, nameof(ISoftDelete.IsDeleted)));
            if (utcCutoff is { } cutoff)
                query = query.Where(entity => EF.Property<DateTime?>(entity, nameof(ISoftDelete.DeletedAt)) < cutoff);
            return await query.ExecuteDeleteAsync(cancellationToken);
        });
    }

    /// <summary>Deletes matching rows in one database command, using soft delete for <see cref="ISoftDelete"/> types.</summary>
    /// <param name="predicate">Rows to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <remarks>Query filters remain active. Tracked instances are not updated.</remarks>
    public virtual Task<int> ExecuteDeleteWhereAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return _observer.Measure("execute_delete_where", async () =>
        {
            if (typeof(ISoftDelete).IsAssignableFrom(typeof(TEntity)))
            {
                EnsureSoftDeleteEntity();
                var (now, user, _) = GetBulkAuditValues();
                return await SoftDeleteWhereCore(predicate, now, user, cancellationToken);
            }

            return await DbSet.Where(predicate).ExecuteDeleteAsync(cancellationToken);
        });
    }

    /// <summary>Permanently deletes matching rows in one database command, also for <see cref="ISoftDelete"/> types.</summary>
    /// <param name="predicate">Rows to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <remarks>
    /// Query filters remain active, so soft-deleted rows are not matched (use <see cref="PurgeDeletedAsync"/> for those).
    /// Tracked instances are not updated; no events or interceptors run.
    /// </remarks>
    public virtual Task<int> HardDeleteWhereAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return _observer.Measure("hard_delete_where", async () => await DbSet.Where(predicate).ExecuteDeleteAsync(cancellationToken));
    }

    /// <summary>Updates matching rows in one database command.</summary>
    /// <param name="predicate">Rows to update.</param>
    /// <param name="setters">EF Core property setters.</param>
    /// <param name="stampAudit">
    /// When <see langword="true"/> (the default), <c>UpdatedAt</c>/<c>UpdatedBy</c> of modification-auditable entities are
    /// set automatically. Pass <see langword="false"/> when your setters already write those properties.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <remarks>
    /// Query filters remain active. The <c>Version</c> of aggregates with a concurrency token is incremented
    /// automatically. Audit stamps are only written when audit is configured (<c>WithAudit()</c>), like the save path.
    /// While <paramref name="stampAudit"/> is <see langword="true"/> do not set <c>UpdatedAt</c> or <c>UpdatedBy</c>
    /// yourself, and never set <c>Version</c> (its increment does not depend on <paramref name="stampAudit"/>): a
    /// property with two setters fails on PostgreSQL and SQL Server. This bypasses the change
    /// tracker, save interceptors; a <c>TenantId</c> setter is always rejected (multi-tenancy).
    /// </remarks>
    public virtual Task<int> ExecuteUpdateWhereAsync(Expression<Func<TEntity, bool>> predicate,
        Action<UpdateSettersBuilder<TEntity>> setters, bool stampAudit = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(setters);
        return _observer.Measure("execute_update_where", async () =>
        {
            var (now, user, audit) = GetBulkAuditValues();
            BulkEntityType();
            return await DbSet.Where(predicate).ExecuteUpdateAsync(builder =>
            {
                if (stampAudit)
                    StampModification(builder, now, user, audit);
                IncrementVersion(builder);
                setters(builder);
            }, cancellationToken);
        });
    }

    private void EnsureSoftDeleteEntity()
    {
        if (!typeof(ISoftDelete).IsAssignableFrom(typeof(TEntity)))
            throw new InvalidOperationException($"Entity {typeof(TEntity).Name} does not implement ISoftDelete.");
        var entityType = BulkEntityType();
        foreach (var name in new[] { nameof(ISoftDelete.IsDeleted), nameof(ISoftDelete.DeletedAt), nameof(ISoftDelete.DeletedBy) })
        {
            if (entityType.FindProperty(name) == null)
                throw new InvalidOperationException(
                    $"Entity {typeof(TEntity).Name} implements ISoftDelete but its '{name}' property is not mapped, so it cannot be used by set-based soft delete operations.");
        }
    }

    private Task<int> SoftDeleteWhereCore(Expression<Func<TEntity, bool>> predicate, DateTime now, string? user,
        CancellationToken cancellationToken) =>
        DbSet.Where(predicate).Where(entity => !EF.Property<bool>(entity, nameof(ISoftDelete.IsDeleted)))
            .ExecuteUpdateAsync(setters =>
            {
                setters.SetProperty(entity => EF.Property<bool>(entity, nameof(ISoftDelete.IsDeleted)), true)
                    .SetProperty(entity => EF.Property<DateTime?>(entity, nameof(ISoftDelete.DeletedAt)), now)
                    .SetProperty(entity => EF.Property<string?>(entity, nameof(ISoftDelete.DeletedBy)), user);
                IncrementVersion(setters);
            }, cancellationToken);

    private bool IsMapped(string name) => Context.Model.FindEntityType(typeof(TEntity))?.FindProperty(name) != null;

    private void StampModification(UpdateSettersBuilder<TEntity> setters, DateTime now, string? user, bool audit)
    {
        if (!audit || !typeof(IModificationAuditableEntity).IsAssignableFrom(typeof(TEntity)))
            return;
        var entityType = BulkEntityType();
        if (entityType.FindProperty(nameof(IModificationAuditableEntity.UpdatedAt)) != null)
            setters.SetProperty(entity => EF.Property<DateTime?>(entity, nameof(IModificationAuditableEntity.UpdatedAt)), now);
        if (entityType.FindProperty(nameof(IModificationAuditableEntity.UpdatedBy)) != null)
            setters.SetProperty(entity => EF.Property<string?>(entity, nameof(IModificationAuditableEntity.UpdatedBy)), user);
    }

    private void IncrementVersion(UpdateSettersBuilder<TEntity> setters)
    {
        if (typeof(IAggregateRoot).IsAssignableFrom(typeof(TEntity))
            && Context.Model.FindEntityType(typeof(TEntity))?.FindProperty(nameof(IAggregateRoot.Version)) is { IsConcurrencyToken: true })
        {
            setters.SetProperty(entity => EF.Property<long>(entity, nameof(IAggregateRoot.Version)),
                entity => EF.Property<long>(entity, nameof(IAggregateRoot.Version)) + 1);
        }
    }

    /// <summary>
    /// Clock, user and "audit configured" read from the scope that resolved the context (also for pooled contexts and
    /// factories), like the save interceptors do.
    /// </summary>
    private (DateTime Now, string? User, bool Audit) GetBulkAuditValues()
    {
        using var services = DbContextServiceScopes.Acquire(Context);
        var clock = services.Get<TimeProvider>() ?? TimeProvider.System;
        var user = services.Get<IAuditUserAccessor>()?.CurrentUser;
        return (clock.GetUtcNow().UtcDateTime, user, services.Get<AuditInterceptor>() != null);
    }

    private IEntityType BulkEntityType() =>
        Context.Model.FindEntityType(typeof(TEntity))
        ?? throw new InvalidOperationException(
            $"{typeof(TEntity).Name} is not a regular entity type of the context model; set-based operations do not support shared-type entity types.");

    private static DateTime? NormalizeCutoff(DateTime? cutoff) => cutoff switch
    {
        null => null,
        { Kind: DateTimeKind.Utc } utc => utc,
        { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        _ => throw new ArgumentException(
            "The cutoff has DateTimeKind.Unspecified. A purge deletes rows for good, so the kind is not guessed: pass a UTC or local DateTime.",
            nameof(cutoff))
    };
}
