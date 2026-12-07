using System.Linq.Expressions;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Paging;
using FS.EntityFramework.Library.Specifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Repositories;

/// <summary>
/// Base repository implementation providing common CRUD operations and advanced querying capabilities
/// for entities that inherit from BaseEntity
/// </summary>
/// <typeparam name="TEntity">The entity type that inherits from BaseEntity</typeparam>
/// <typeparam name="TKey">The type of the entity's primary key</typeparam>
/// <param name="context">The Entity Framework context instance</param>
/// <param name="metrics">Optional metrics instance (null when metrics are not enabled)</param>
/// <param name="timeProvider">
/// Clock used to measure operation durations for metrics. Defaults to the registered <see cref="TimeProvider"/>, else
/// <see cref="TimeProvider.System"/>.
/// </param>
/// <param name="tracingEnabled">
/// Whether repository operations create activities (<c>WithTracing()</c>). <see langword="null"/> (the default, also for
/// repositories created by the container) detects it from the context's application service provider.
/// </param>
public partial class BaseRepository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity, TKey>(
    DbContext context,
    FSEntityFrameworkMetrics? metrics = null,
    TimeProvider? timeProvider = null,
    bool? tracingEnabled = null) : IRepository<TEntity, TKey>
    where TEntity : BaseEntity<TKey>
    where TKey : IEquatable<TKey>
{
    /// <summary>
    /// The Entity Framework context instance
    /// </summary>
    protected readonly DbContext Context = context;

    /// <summary>
    /// Measures and traces the operations (shared with <c>DomainRepository</c>).
    /// </summary>
    private readonly RepositoryOperationObserver _observer = RepositoryOperationObserver.ForContext(
        context, typeof(TEntity), metrics, timeProvider, tracingEnabled, resolveMetrics: false);

    private Task Measure(string operation, Func<Task> action) => _observer.Measure(operation, action);

    private Task<TResult> Measure<TResult>(string operation, Func<Task<TResult>> action) => _observer.Measure(operation, action);

    /// <summary>
    /// The DbSet for the entity type
    /// </summary>
    protected readonly DbSet<TEntity> DbSet = context.Set<TEntity>();

    /// <summary>
    /// Gets an entity by its primary key
    /// </summary>
    /// <param name="id">The primary key value</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The entity if found, otherwise null</returns>
    public virtual Task<TEntity?> GetByIdAsync(TKey id,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = false,
        CancellationToken cancellationToken = default) =>
        // State instead of a closure: nothing is allocated for the measurement when nobody observes
        _observer.Measure("get_by_id", (Repository: this, Id: id, Includes: includes, DisableTracking: disableTracking, Ct: cancellationToken),
            static async state =>
            {
                var query = state.Repository.GetQueryable(state.DisableTracking);

                // Always a query, never DbSet.Find: Find returns an entity the context already tracks without applying
                // the query filters (tenant, soft delete, application filters), so a context whose tenant changed would
                // return another tenant's row

                if (state.Includes != null && state.Includes.Count != 0)
                {
                    query = query.ApplyInclude(state.Includes);
                }

                var id = state.Id;
                return await query.FirstOrDefaultAsync(e => e.Id.Equals(id), state.Ct);
            });

    /// <summary>
    /// Gets all entities from the repository
    /// </summary>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A read-only list of all entities</returns>
    public virtual async Task<IReadOnlyList<TEntity>> GetAllAsync(List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default)
    {
        return await Measure("get_all", async () =>
        {
            var query = GetQueryable(disableTracking);

            if (includes != null && includes.Count != 0)
            {
                query = query.ApplyInclude(includes);
            }

            return await query.ToListAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public virtual Task<IReadOnlyList<TEntity>> GetByIdsAsync(IReadOnlyCollection<TKey> ids, bool disableTracking = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return Measure("get_by_ids", async () =>
        {
            if (ids.Count == 0)
                return (IReadOnlyList<TEntity>)[];
            // One query; the keys are bound as parameters (how: EF Core's parameterized collection translation)
            var keys = ids as TKey[] ?? ids.ToArray();
            return (IReadOnlyList<TEntity>)await GetQueryable(disableTracking).Where(e => keys.Contains(e.Id)).ToListAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public virtual Task<TEntity?> MaxByAsync<TValue>(Expression<Func<TEntity, TValue>> selector,
        Expression<Func<TEntity, bool>>? predicate = null, bool disableTracking = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Measure("max_by", () =>
            WithKey(GetQueryable(disableTracking).ApplySpecification(predicate), selector).OrderByDescending(selector).FirstOrDefaultAsync(cancellationToken));
    }

    /// <inheritdoc />
    public virtual Task<TEntity?> MinByAsync<TValue>(Expression<Func<TEntity, TValue>> selector,
        Expression<Func<TEntity, bool>>? predicate = null, bool disableTracking = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Measure("min_by", () =>
            WithKey(GetQueryable(disableTracking).ApplySpecification(predicate), selector).OrderBy(selector).FirstOrDefaultAsync(cancellationToken));
    }

    /// <summary>
    /// Leaves out the rows whose <paramref name="selector"/> value is <see langword="null"/> (reference and nullable
    /// value types), as LINQ's <c>MaxBy</c>/<c>MinBy</c> do: providers sort NULL first or last differently, so the row
    /// with a NULL key would otherwise be returned on some providers only.
    /// </summary>
    private static IQueryable<TEntity> WithKey<TValue>(IQueryable<TEntity> query, Expression<Func<TEntity, TValue>> selector)
    {
        if (default(TValue) != null)
            return query; // a non-nullable value type has no null keys

        var hasKey = Expression.Lambda<Func<TEntity, bool>>(
            Expression.NotEqual(selector.Body, Expression.Constant(null, typeof(TValue))), selector.Parameters);
        return query.Where(hasKey);
    }

    /// <summary>
    /// Adds a new entity to the repository
    /// </summary>
    /// <param name="entity">The entity to add</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The added entity</returns>
    public virtual async Task<TEntity> AddAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        return await Measure("add", async () =>
        {
                await DbSet.AddAsync(entity, cancellationToken);
                if (saveChanges)
                    await SaveChangesAsync(cancellationToken);
                return entity;
        });
    }

    /// <summary>
    /// Updates an existing entity in the repository
    /// </summary>
    /// <param name="entity">The entity to update</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public virtual async Task UpdateAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("update", async () =>
        {
            Context.Entry(entity).State = EntityState.Modified;
            if (saveChanges)
                await SaveChangesAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Deletes an entity from the repository (supports soft delete)
    /// </summary>
    /// <param name="entity">The entity to delete</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public virtual async Task DeleteAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("delete", async () =>
        {
            Context.Entry(entity).State = EntityState.Deleted;

            if (saveChanges)
                await SaveChangesAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Deletes an entity by its primary key (supports soft delete)
    /// </summary>
    /// <param name="id">The primary key of the entity to delete</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public virtual async Task DeleteAsync(TKey id, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("delete", async () =>
        {
            var entity = await GetByIdAsync(id, cancellationToken: cancellationToken);
            if (entity != null)
                await DeleteAsync(entity, saveChanges, cancellationToken);
        });
    }

    /// <summary>
    /// Hard deletes an entity (permanently deletes it from the database)
    /// </summary>
    /// <param name="entity">The entity to delete</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public virtual async Task HardDeleteAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("hard_delete", async () =>
        {
            Context.Remove(entity);
            // Recorded after Remove(): an entity that cannot be removed (not an entity of the model) leaves no request
            Context.EnableBypassSoftDelete(entity);
            if (saveChanges)
                await SaveChangesAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Hard deletes an entity by its primary key (permanently deletes it from the database)
    /// </summary>
    /// <param name="id">The primary key of the entity to delete</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public virtual async Task HardDeleteAsync(TKey id, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("hard_delete", async () =>
        {
            var entity = await DbSet.IgnoreQueryFilters([SoftDeleteQueryFilter.Name])
                .FirstOrDefaultAsync(e => e.Id.Equals(id), cancellationToken);
            if (entity != null)
                await HardDeleteAsync(entity, saveChanges, cancellationToken);
        });
    }

    /// <summary>
    /// Restores a soft deleted entity (only if entity implements ISoftDelete)
    /// </summary>
    public virtual async Task RestoreAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("restore", async () =>
        {
            if (entity is not ISoftDelete softDeleteEntity)
            {
                throw new InvalidOperationException($"Entity {typeof(TEntity).Name} does not implement ISoftDelete interface");
            }

            softDeleteEntity.IsDeleted = false;
            softDeleteEntity.DeletedAt = null;
            softDeleteEntity.DeletedBy = null;
            Context.Entry(entity).State = EntityState.Modified;

            if (saveChanges)
                await SaveChangesAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Restores a soft deleted entity by its primary key (only if entity implements ISoftDelete)
    /// </summary>
    public virtual async Task RestoreAsync(TKey id, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("restore", async () =>
        {
            // Ignore only the library's soft delete filter: the application's own named filters (tenants, ...) stay active
            var entity = await DbSet.IgnoreQueryFilters([SoftDeleteQueryFilter.Name])
                .FirstOrDefaultAsync(e => e.Id.Equals(id), cancellationToken);

            if (entity != null)
                await RestoreAsync(entity, saveChanges, cancellationToken);
        });
    }

    /// <summary>
    /// Adds multiple entities to the repository in a single operation
    /// </summary>
    /// <param name="entities">The entities to add</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public virtual async Task BulkInsertAsync(IEnumerable<TEntity> entities, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("bulk_insert", async () =>
        {
            await DbSet.AddRangeAsync(entities, cancellationToken);
            if (saveChanges)
                await SaveChangesAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Updates multiple entities in the repository in a single operation
    /// </summary>
    /// <param name="entities">The entities to update</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [Obsolete("Use BulkUpdateAsync. BulkUpdate will be removed in the next major version.")]
    public virtual Task BulkUpdate(IEnumerable<TEntity> entities, bool saveChanges = false, CancellationToken cancellationToken = default) =>
        BulkUpdateAsync(entities, saveChanges, cancellationToken);

    /// <summary>
    /// Updates multiple entities: marks them modified and, with <paramref name="saveChanges"/>, saves them
    /// </summary>
    /// <param name="entities">The entities to update</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public virtual async Task BulkUpdateAsync(IEnumerable<TEntity> entities, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("bulk_update", async () =>
        {
            Context.UpdateRange(entities);
            if (saveChanges)
                await SaveChangesAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Deletes multiple entities matching the predicate in a single operation (supports soft delete)
    /// </summary>
    /// <param name="predicate">The predicate to filter entities for deletion</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public virtual async Task BulkDeleteAsync(Expression<Func<TEntity, bool>> predicate, bool saveChanges = false, CancellationToken cancellationToken = default)
    {
        await Measure("bulk_delete", async () =>
        {
            var hasIsDeleted = typeof(ISoftDelete).IsAssignableFrom(typeof(TEntity));
            if (hasIsDeleted)
            {
                var entities = await DbSet.Where(predicate).ToListAsync(cancellationToken);
                foreach (var entity in entities)
                {
                    Context.Entry(entity).State = EntityState.Deleted;
                }
            }
            else
            {
                var entities = await DbSet.Where(predicate).ToListAsync(cancellationToken);
                DbSet.RemoveRange(entities);
            }

            if (saveChanges)
                await SaveChangesAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Saves all pending changes to the database
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The number of state entries written to the database</returns>
    public virtual async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return await Measure("save_changes", async () =>
        {
            var result = await Context.SaveChangesAsync(cancellationToken);
            if(Context.IsBypassSoftDeleteEnabled())
                Context.DisableBypassSoftDelete();
            return result;
        });
    }

    /// <summary>
    /// Gets entities with string-based include for related data
    /// </summary>
    /// <param name="predicate">Filter predicate</param>
    /// <param name="orderBy">Ordering function</param>
    /// <param name="includeString">Include string for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A read-only list of entities</returns>
    public virtual async Task<IReadOnlyList<TEntity>> GetWithIncludeStringAsync(
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        string? includeString = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default)
    {
        return await Measure("get_with_include_string", async () =>
        {
            var query = GetQueryable(disableTracking);

            query = query.ApplySpecification(predicate)
                .ApplyInclude(includeString)
                .ApplyOrder(orderBy);

            return await query.ToListAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Gets entities with expression-based includes for related data
    /// </summary>
    /// <param name="predicate">Filter predicate</param>
    /// <param name="orderBy">Ordering function</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A read-only list of entities</returns>
    public virtual async Task<IReadOnlyList<TEntity>> GetWithIncludesAsync(
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default)
    {
        return await Measure("get_with_includes", async () =>
        {
            var query = GetQueryable(disableTracking);

            query = query.ApplySpecification(predicate)
                .ApplyInclude(includes)
                .ApplyOrder(orderBy);

            return await query.ToListAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Gets entities using the specification pattern
    /// </summary>
    /// <param name="spec">The specification containing query criteria</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A read-only list of entities matching the specification</returns>
    public virtual async Task<IReadOnlyList<TEntity>> GetAsync(BaseSpecification<TEntity> spec, CancellationToken cancellationToken = default) =>
        await Measure("get", () => ApplySpecification(spec).ToListAsync(cancellationToken));

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TEntity>> GetAsync(Domain.ISpecification<TEntity> specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);
        return await Measure("get", () => SpecificationQuery<TEntity>.Build(DbSet, specification).ToListAsync(cancellationToken));
    }

    /// <summary>
    /// Gets a paginated list of entities
    /// </summary>
    /// <param name="pageIndex">The zero-based page index (the first page is 0).</param>
    /// <param name="pageSize">The number of items per page</param>
    /// <param name="predicate">Filter predicate</param>
    /// <param name="orderBy">Ordering function</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A paginated result containing entities and pagination metadata</returns>
    public virtual async Task<IPaginate<TEntity>> GetPagedAsync(
        int pageIndex,
        int pageSize,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default)
    {
        IQueryablePaginateExtensions.Skip(pageIndex, pageSize, 0, nameof(pageIndex), nameof(pageSize));
        return await Measure("get_paged", async () =>
        {
            var query = GetQueryable(disableTracking);

            query = query.ApplySpecification(predicate)
                .ApplyInclude(includes)
                .ApplyOrder(orderBy);

            return await query.ToPaginateAsync(pageIndex, pageSize, 0, cancellationToken);
        });
    }

    /// <summary>
    /// Gets a paginated list of entities with dynamic filtering
    /// </summary>
    /// <param name="filter">The filter model for dynamic filtering</param>
    /// <param name="pageIndex">The zero-based page index (the first page is 0).</param>
    /// <param name="pageSize">The number of items per page</param>
    /// <param name="orderBy">Ordering function</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A paginated result containing filtered entities and pagination metadata</returns>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public virtual async Task<IPaginate<TEntity>> GetPagedWithFilterAsync(
        FilterModel filter,
        int pageIndex,
        int pageSize,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default)
    {
        IQueryablePaginateExtensions.Skip(pageIndex, pageSize, 0, nameof(pageIndex), nameof(pageSize));
        ValidateFilterPageSize(pageSize); // argument validation, before (and outside) the measured operation
        return await Measure("get_paged_with_filter", async () =>
        {
            var query = GetQueryable(disableTracking);

            var filterOptions = ResolveFilterOptions();
            query = query.ApplyFilter(filter, filterOptions)
                .ApplyInclude(includes);

            // Explicit orderBy takes precedence; fallback to FilterModel.Sorts
            query = orderBy != null
                ? query.ApplyOrder(orderBy)
                : query.ApplySort(filter, filterOptions);

            return await query.ToPaginateAsync(pageIndex, pageSize, 0, cancellationToken);
        });
    }

    /// <summary>
    /// Gets the first entity matching the predicate or null if not found
    /// </summary>
    /// <param name="predicate">The predicate to match</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The first matching entity or null</returns>
    public virtual Task<TEntity?> FirstOrDefaultAsync(Expression<Func<TEntity, bool>> predicate,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default) =>
        _observer.Measure("first_or_default", (Repository: this, Predicate: predicate, Includes: includes, DisableTracking: disableTracking, Ct: cancellationToken),
            static async state =>
            {
                var query = state.Repository.GetQueryable(state.DisableTracking);

                if (state.Includes != null && state.Includes.Count != 0)
                {
                    query = query.ApplyInclude(state.Includes);
                }

                return await query.FirstOrDefaultAsync(state.Predicate, state.Ct);
            });

    /// <summary>
    /// Finds entities matching the predicate with optional ordering and includes
    /// </summary>
    /// <param name="predicate">The predicate to match</param>
    /// <param name="orderBy">Ordering function</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An enumerable of matching entities</returns>
    public virtual async Task<IReadOnlyList<TEntity>> FindAsync(Expression<Func<TEntity, bool>> predicate, Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null, List<Expression<Func<TEntity, object>>>? includes = null, bool disableTracking = true, CancellationToken cancellationToken = default)
    {
        return await Measure("find", async () =>
        {
            var query = GetQueryable(disableTracking);

            query = query.ApplySpecification(predicate)
                .ApplyInclude(includes)
                .ApplyOrder(orderBy);

            return await query.ToListAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Checks if any entity matches the predicate
    /// </summary>
    /// <param name="predicate">The predicate to match</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if any entity matches the predicate; otherwise, false</returns>
    public Task<bool> ExistsAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default) =>
        _observer.Measure("exists", (Repository: this, Predicate: predicate, Ct: cancellationToken),
            static async state => await state.Repository.GetQueryable().AnyAsync(state.Predicate, state.Ct));

    /// <summary>
    /// Gets the count of entities matching the predicate
    /// </summary>
    /// <param name="predicate">The predicate to match (optional, counts all if null)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The count of matching entities</returns>
    public virtual Task<int> CountAsync(Expression<Func<TEntity, bool>>? predicate = null, CancellationToken cancellationToken = default) =>
        _observer.Measure("count", (Repository: this, Predicate: predicate, Ct: cancellationToken),
            static async state =>
            {
                var query = state.Repository.GetQueryable();

                if (state.Predicate != null)
                    query = query.Where(state.Predicate);
                return await query.CountAsync(state.Ct);
            });

    /// <summary>
    /// Gets the raw IQueryable for advanced LINQ operations
    /// </summary>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <returns>An IQueryable for the entity type</returns>
    public virtual IQueryable<TEntity> GetQueryable(bool disableTracking = true) => disableTracking ? DbSet.AsNoTracking() : DbSet;

    /// <inheritdoc />
    public virtual IAsyncEnumerable<TEntity> StreamAsync(Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default) =>
        Stream(() => GetQueryable().ApplySpecification(predicate).ApplyOrder(orderBy), cancellationToken);

    /// <inheritdoc />
    public virtual IAsyncEnumerable<TResult> StreamAsync<TResult>(Expression<Func<TEntity, bool>>? predicate,
        Expression<Func<TEntity, TResult>> selector,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Stream(() => GetQueryable().ApplySpecification(predicate).ApplyOrder(orderBy).Select(selector), cancellationToken);
    }

    /// <inheritdoc />
    public virtual IAsyncEnumerable<TEntity> StreamAsync(BaseSpecification<TEntity> spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return Stream(() => ApplySpecification(spec), cancellationToken);
    }

    /// <inheritdoc />
    public virtual IAsyncEnumerable<TEntity> StreamAsync(Domain.ISpecification<TEntity> specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);
        return Stream(() => SpecificationQuery<TEntity>.Build(DbSet, specification), cancellationToken);
    }

    /// <summary>
    /// The deferred, measured stream of a query: the query is built when the enumeration starts, and the
    /// <c>stream</c> operation is measured from then until the enumeration ends (completed, abandoned or failed).
    /// </summary>
    private IAsyncEnumerable<TResult> Stream<TResult>(Func<IQueryable<TResult>> query, CancellationToken cancellationToken) =>
        _observer.MeasureStream("stream", Enumerate(query, cancellationToken), cancellationToken);

    private static async IAsyncEnumerable<TResult> Enumerate<TResult>(Func<IQueryable<TResult>> query,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in query().AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    /// <inheritdoc />
    public virtual async Task<TEntity?> SingleOrDefaultAsync(
        Expression<Func<TEntity, bool>> predicate,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default)
    {
        return await Measure("single_or_default", async () =>
        {
            var query = GetQueryable(disableTracking);

            if (includes != null && includes.Count != 0)
            {
                query = query.ApplyInclude(includes);
            }

            return await query.SingleOrDefaultAsync(predicate, cancellationToken);
        });
    }

    /// <inheritdoc />
    public virtual Task<bool> AnyAsync(
        Expression<Func<TEntity, bool>>? predicate = null,
        CancellationToken cancellationToken = default) =>
        _observer.Measure("any", (Repository: this, Predicate: predicate, Ct: cancellationToken),
            static async state =>
            {
                var query = state.Repository.GetQueryable(true);

                return state.Predicate == null
                    ? await query.AnyAsync(state.Ct)
                    : await query.AnyAsync(state.Predicate, state.Ct);
            });

    #region Projection Methods Implementation

    /// <inheritdoc />
    public virtual async Task<TResult?> GetByIdAsync<TResult>(
        TKey id,
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await Measure("get_by_id", async () =>
        {
            return await DbSet
                .AsNoTracking()
                .Where(e => e.Id.Equals(id))
                .Select(selector)
                .FirstOrDefaultAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TResult>> GetAllAsync<TResult>(
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await Measure("get_all", async () =>
        {
            return await DbSet
                .AsNoTracking()
                .Select(selector)
                .ToListAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public virtual async Task<TResult?> FirstOrDefaultAsync<TResult>(
        Expression<Func<TEntity, bool>> predicate,
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await Measure("first_or_default", async () =>
        {
            return await DbSet
                .AsNoTracking()
                .Where(predicate)
                .Select(selector)
                .FirstOrDefaultAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public virtual async Task<TResult?> SingleOrDefaultAsync<TResult>(
        Expression<Func<TEntity, bool>> predicate,
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await Measure("single_or_default", async () =>
        {
            return await DbSet
                .AsNoTracking()
                .Where(predicate)
                .Select(selector)
                .SingleOrDefaultAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TResult>> FindAsync<TResult>(
        Expression<Func<TEntity, bool>> predicate,
        Expression<Func<TEntity, TResult>> selector,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default)
    {
        return await Measure("find", async () =>
        {
            var query = DbSet.AsNoTracking().Where(predicate);

            if (orderBy != null)
                query = orderBy(query);

            return await query.Select(selector).ToListAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public virtual async Task<IPaginate<TResult>> GetPagedAsync<TResult>(
        Expression<Func<TEntity, TResult>> selector,
        int pageIndex,
        int pageSize,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default)
    {
        IQueryablePaginateExtensions.Skip(pageIndex, pageSize, 0, nameof(pageIndex), nameof(pageSize));
        return await Measure("get_paged", async () =>
        {
            var query = DbSet.AsNoTracking();

            if (predicate != null)
                query = query.Where(predicate);

            if (orderBy != null)
                query = orderBy(query);

            return await query.Select(selector).ToPaginateAsync(pageIndex, pageSize, 0, cancellationToken);
        });
    }

    /// <inheritdoc />
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public virtual async Task<IPaginate<TResult>> GetPagedWithFilterAsync<TResult>(
        Expression<Func<TEntity, TResult>> selector,
        FilterModel filter,
        int pageIndex,
        int pageSize,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default)
    {
        IQueryablePaginateExtensions.Skip(pageIndex, pageSize, 0, nameof(pageIndex), nameof(pageSize));
        ValidateFilterPageSize(pageSize); // argument validation, before (and outside) the measured operation
        return await Measure("get_paged_with_filter", async () =>
        {
            var filterOptions = ResolveFilterOptions();
            var query = DbSet.AsNoTracking().ApplyFilter(filter, filterOptions);

            // Explicit orderBy takes precedence; fallback to FilterModel.Sorts
            query = orderBy != null
                ? orderBy(query)
                : query.ApplySort(filter, filterOptions);

            return await query.Select(selector).ToPaginateAsync(pageIndex, pageSize, 0, cancellationToken);
        });
    }

    private void ValidateFilterPageSize(int pageSize)
    {
        var maximum = ResolveFilterOptions().MaxPageSize;
        if (maximum is int limit && pageSize > limit)
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "The page size exceeds the configured maximum.");
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<TResult>> GetAsync<TResult>(
        BaseSpecification<TEntity> spec,
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await Measure("get", async () =>
        {
            return await ApplySpecification(spec).Select(selector).ToListAsync(cancellationToken);
        });
    }

    #endregion

    #region Cursor-Based Pagination Implementation

    /// <inheritdoc />
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public virtual Task<ICursorPaginate<TEntity, string>> GetKeysetPagedAsync(int pageSize, string? afterCursor,
        string? beforeCursor, Action<KeysetBuilder<TEntity>> keys, Expression<Func<TEntity, bool>>? predicate = null,
        CancellationToken cancellationToken = default)
    {
        var requested = KeysetArguments.Validate(pageSize, afterCursor, beforeCursor, keys);
        return Measure("get_keyset_paged", () => KeysetPaging.PageAsync(GetQueryable().ApplySpecification(predicate),
            EntityType, requested, pageSize, afterCursor, beforeCursor, cancellationToken));
    }

    /// <inheritdoc />
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public virtual Task<ICursorPaginate<TEntity, string>> GetKeysetPagedAsync(BaseSpecification<TEntity> spec, int pageSize,
        string? afterCursor, string? beforeCursor, Action<KeysetBuilder<TEntity>> keys, CancellationToken cancellationToken = default)
    {
        var requested = KeysetArguments.Validate(pageSize, afterCursor, beforeCursor, keys);
        ArgumentNullException.ThrowIfNull(spec);
        KeysetArguments.EnsureUnordered(spec);
        return Measure("get_keyset_paged", () => KeysetPaging.PageAsync(ApplySpecification(spec), EntityType, requested,
            pageSize, afterCursor, beforeCursor, cancellationToken));
    }

    /// <inheritdoc />
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public virtual Task<ICursorPaginate<TEntity, string>> GetKeysetPagedAsync(Domain.ISpecification<TEntity> specification,
        int pageSize, string? afterCursor, string? beforeCursor, Action<KeysetBuilder<TEntity>> keys,
        CancellationToken cancellationToken = default)
    {
        var requested = KeysetArguments.Validate(pageSize, afterCursor, beforeCursor, keys);
        ArgumentNullException.ThrowIfNull(specification);
        KeysetArguments.EnsureUnordered(specification);
        return Measure("get_keyset_paged", () => KeysetPaging.PageAsync(
            SpecificationQuery<TEntity>.Build(DbSet, specification, ordering: false, paging: false), EntityType, requested,
            pageSize, afterCursor, beforeCursor, cancellationToken));
    }

    /// <inheritdoc />
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public virtual Task<ICursorPaginate<TEntity, string>> GetKeysetPagedWithFilterAsync(FilterModel filter, int pageSize,
        string? afterCursor, string? beforeCursor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        KeysetArguments.Validate(pageSize, afterCursor, beforeCursor);
        ValidateFilterPageSize(pageSize);
        var options = ResolveFilterOptions();
        if (options.MaxSortItems is int maxSortItems && filter.Sorts.Count > maxSortItems)
            throw new ArgumentException("The filter contains more sort items than the configured limit.", nameof(filter));

        // The sorts of an untrusted filter are treated like ApplySort treats them: a field that is not allowed, not
        // mapped, nested or cannot be a keyset key (nullable, unordered type, value converter) is skipped, never an error
        var keys = new KeysetBuilder<TEntity>();
        var parameter = Expression.Parameter(typeof(TEntity), "x");
        foreach (var sort in filter.Sorts)
        {
            if (FilterPathResolver.Resolve(parameter, sort.Field, options, Context.Model, forSort: true) is { Expression: ParameterExpression } member &&
                KeysetPaging.CanBeKey(EntityType, member.Member.Name))
                keys.TryAdd(member.Member.Name, sort.Direction == SortDirection.Descending);
        }

        return Measure("get_keyset_paged_with_filter", () => KeysetPaging.PageAsync(
            GetQueryable().ApplyFilter(filter, options), EntityType, keys.Keys, pageSize, afterCursor, beforeCursor,
            cancellationToken));
    }

    /// <summary>The EF Core entity type of <typeparamref name="TEntity"/>.</summary>
    private IEntityType EntityType => DbSet.EntityType;

    /// <inheritdoc />
    public virtual async Task<ICursorPaginate<TEntity, TCursor>> GetCursorPagedAsync<TCursor>(
        int pageSize,
        TCursor? afterCursor,
        TCursor? beforeCursor,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default) where TCursor : IComparable<TCursor> =>
        await Measure("get_cursor_paged", () => CursorPageAsync(LegacyBounds(afterCursor, beforeCursor), pageSize, cursorSelector, predicate, orderBy, includes,
            disableTracking, cancellationToken));

    /// <inheritdoc />
    public virtual async Task<ICursorPaginate<TEntity, TCursor>> GetCursorPagedAsync<TCursor>(
        int pageSize,
        TCursor? afterCursor,
        TCursor? beforeCursor,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default) where TCursor : struct, IComparable<TCursor> =>
        await Measure("get_cursor_paged", () => CursorPageAsync(NullableBounds(afterCursor, beforeCursor), pageSize, cursorSelector, predicate, orderBy, includes,
            disableTracking, cancellationToken));

    private async Task<ICursorPaginate<TEntity, TCursor>> CursorPageAsync<TCursor>(
        CursorBounds<TCursor> bounds,
        int pageSize,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy,
        List<Expression<Func<TEntity, object>>>? includes,
        bool disableTracking,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        var query = GetQueryable(disableTracking);

        if (predicate != null)
            query = query.Where(predicate);

        if (includes != null && includes.Count != 0)
            query = query.ApplyInclude(includes);

        query = ApplyCursor(query, bounds, cursorSelector, orderBy);
        var backward = bounds.Backward;

        // The cursor values are read by the query next to each entity (no Compile() of the cursor selector per page,
        // and a cursor over a navigation that is not loaded still has its value). One extra row tells whether there
        // are more.
        var items = await query.Take(LookAhead(pageSize)).Select(BuildCombinedSelector(IdentitySelector, cursorSelector))
            .ToListAsync(cancellationToken);
        var hasMore = items.Count > pageSize;

        if (hasMore)
            items.RemoveAt(items.Count - 1);
        if (backward)
            items.Reverse();

        return new CursorPaginate<TEntity, TCursor>
        {
            Items = items.ConvertAll(x => x.Value),
            Size = pageSize,
            HasNext = backward || hasMore,
            HasPrevious = backward ? hasMore : bounds.HasCursor,
            FirstCursor = items.Count > 0 ? items[0].Cursor : default,
            LastCursor = items.Count > 0 ? items[^1].Cursor : default
        };
    }

    /// <inheritdoc />
    public virtual async Task<ICursorPaginate<TResult, TCursor>> GetCursorPagedAsync<TResult, TCursor>(
        Expression<Func<TEntity, TResult>> selector,
        int pageSize,
        TCursor? afterCursor,
        TCursor? beforeCursor,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default) where TCursor : IComparable<TCursor> =>
        await Measure("get_cursor_paged", () => CursorPageAsync(selector, LegacyBounds(afterCursor, beforeCursor), pageSize, cursorSelector, predicate, orderBy, cancellationToken));

    /// <inheritdoc />
    public virtual async Task<ICursorPaginate<TResult, TCursor>> GetCursorPagedAsync<TResult, TCursor>(
        Expression<Func<TEntity, TResult>> selector,
        int pageSize,
        TCursor? afterCursor,
        TCursor? beforeCursor,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default) where TCursor : struct, IComparable<TCursor> =>
        await Measure("get_cursor_paged", () => CursorPageAsync(selector, NullableBounds(afterCursor, beforeCursor), pageSize, cursorSelector, predicate, orderBy, cancellationToken));

    private async Task<ICursorPaginate<TResult, TCursor>> CursorPageAsync<TResult, TCursor>(
        Expression<Func<TEntity, TResult>> selector,
        CursorBounds<TCursor> bounds,
        int pageSize,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        var query = DbSet.AsNoTracking();

        if (predicate != null)
            query = query.Where(predicate);

        query = ApplyCursor(query, bounds, cursorSelector, orderBy);
        var backward = bounds.Backward;

        // We need to get cursors before projection, so we project with cursor
        var combinedSelector = BuildCombinedSelector(selector, cursorSelector);
        var items = await query.Take(LookAhead(pageSize)).Select(combinedSelector).ToListAsync(cancellationToken);

        var hasMore = items.Count > pageSize;
        if (hasMore)
            items.RemoveAt(items.Count - 1);
        if (backward)
            items.Reverse();

        return new CursorPaginate<TResult, TCursor>
        {
            Items = items.ConvertAll(x => x.Value),
            Size = pageSize,
            HasNext = backward || hasMore,
            HasPrevious = backward ? hasMore : bounds.HasCursor,
            FirstCursor = items.Count > 0 ? items[0].Cursor : default,
            LastCursor = items.Count > 0 ? items[^1].Cursor : default
        };
    }

    /// <summary>The selector of the entity itself, combined with the cursor selector by the entity overloads.</summary>
    private static readonly Expression<Func<TEntity, TEntity>> IdentitySelector = e => e;

    /// <summary>
    /// The number of rows to read for a page: one more than <paramref name="pageSize"/> to tell whether there are more
    /// (<see cref="int.MaxValue"/> cannot have one more: the page is everything, so there is never a next page).
    /// </summary>
    private static int LookAhead(int pageSize) => pageSize == int.MaxValue ? pageSize : pageSize + 1;

    /// <summary>
    /// Backward paging is selected when <paramref name="beforeCursor"/> is given and <paramref name="afterCursor"/> is
    /// not. For value-type cursors such as <see cref="int"/>, <c>TCursor?</c> is not nullable, so an omitted
    /// <paramref name="afterCursor"/> arrives as the default value (0); before, it always counted as given and backward
    /// paging could never be selected. A default <paramref name="beforeCursor"/> does not select backward paging, so a
    /// default <paramref name="afterCursor"/> alone still means "after the default value", as before.
    /// </summary>
    private static bool IsBackward<TCursor>(TCursor? afterCursor, TCursor? beforeCursor) =>
        beforeCursor != null && !EqualityComparer<TCursor>.Default.Equals(beforeCursor, default!) &&
        (afterCursor == null || EqualityComparer<TCursor>.Default.Equals(afterCursor, default!));

    /// <summary>The cursor to apply: none (first page), after <see cref="Value"/> (forward) or before it (backward).</summary>
    private readonly record struct CursorBounds<TCursor>(bool HasCursor, bool Backward, TCursor Value);

    /// <summary>
    /// Overloads with <c>TCursor?</c> on an unconstrained <typeparamref name="TCursor"/>: <see langword="null"/>
    /// (reference types) is "no cursor"; a value-type <paramref name="afterCursor"/> is always a cursor (see
    /// <see cref="IsBackward{TCursor}"/>).
    /// </summary>
    private static CursorBounds<TCursor> LegacyBounds<TCursor>(TCursor? afterCursor, TCursor? beforeCursor) =>
        IsBackward(afterCursor, beforeCursor) ? new(true, true, beforeCursor!)
        : afterCursor != null ? new(true, false, afterCursor)
        : new(false, false, default!);

    /// <summary>Overloads with nullable value-type cursors: <see langword="null"/> is "no cursor".</summary>
    private static CursorBounds<TCursor> NullableBounds<TCursor>(TCursor? afterCursor, TCursor? beforeCursor) where TCursor : struct =>
        afterCursor is { } after ? new(true, false, after)
        : beforeCursor is { } before ? new(true, true, before)
        : new(false, false, default);

    /// <summary>
    /// The field-path policy for <see cref="FilterModel"/> filters and sorts: the <see cref="FilterOptions"/> registered
    /// in the application's container (<c>WithNestedFilterPaths()</c>), otherwise <see cref="FilterOptions.Default"/>.
    /// </summary>
    private FilterOptions ResolveFilterOptions() =>
        Context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
            ?.GetService(typeof(FilterOptions)) as FilterOptions ?? FilterOptions.Default;

    /// <summary>
    /// Filters by the cursor and orders the query. For backward paging (a "before" cursor) the
    /// order is reversed so the page nearest to the cursor is read first; the caller flips the items back.
    /// "After" and "before" follow the direction of the primary sort of <paramref name="orderBy"/>: with a descending
    /// order, "after" means smaller cursor values.
    /// </summary>
    private static IQueryable<TEntity> ApplyCursor<TCursor>(
        IQueryable<TEntity> query,
        CursorBounds<TCursor> bounds,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy)
    {
        var parameter = cursorSelector.Parameters[0];
        var descending = orderBy != null && IsPrimarySortDescending(orderBy(query).Expression);

        if (bounds.HasCursor)
        {
            // Backward: before the cursor in the order's direction; forward: after it
            var comparison = bounds.Backward == descending ? ExpressionType.GreaterThan : ExpressionType.LessThan;
            var condition = CompareCursor(cursorSelector.Body, bounds.Value, comparison);
            query = query.Where(Expression.Lambda<Func<TEntity, bool>>(condition, parameter));
        }

        // Apply ordering or default to cursor ascending
        IQueryable<TEntity> ordered = orderBy != null ? orderBy(query) : query.OrderBy(cursorSelector);
        return bounds.Backward ? ordered.Reverse() : ordered;
    }

    /// <summary>
    /// Whether the first sort key of an ordered query (its innermost <c>OrderBy</c>/<c>OrderByDescending</c>; the
    /// <c>ThenBy</c> calls wrap it) is descending.
    /// </summary>
    private static bool IsPrimarySortDescending(Expression ordered)
    {
        var current = ordered;
        while (current is MethodCallExpression call)
        {
            if (call.Method.DeclaringType == typeof(Queryable) && call.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending))
                return call.Method.Name == nameof(Queryable.OrderByDescending);
            if (call.Arguments.Count == 0)
                break;
            current = call.Arguments[0];
        }

        return false;
    }

    private static Expression CompareCursor<TCursor>(Expression cursor, TCursor value, ExpressionType comparison)
    {
        Expression left = cursor;
        // A parameter, never a constant: one query plan for every page, and the value stays out of the SQL text
        Expression right = QueryParameter.Bind(value);

        // string has no < and > operators: compare string.Compare(cursor, value) with 0, which providers translate
        // to a plain comparison of the two strings
        if (typeof(TCursor) == typeof(string))
        {
            left = Expression.Call(StringCompareMethod, cursor, right);
            right = Expression.Constant(0);
        }

        return Expression.MakeBinary(comparison, left, right);
    }

    private static readonly System.Reflection.MethodInfo StringCompareMethod =
        typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    /// <summary>
    /// <c>e =&gt; (selector(e), cursorSelector(e))</c>. The lambda keeps the cursor selector's parameter, and only the
    /// selector's own parameter is replaced in the selector's body, so a parameter of a nested lambda
    /// (<c>c =&gt; c.Products.Count(p =&gt; p.Id &gt; 0)</c>) is left alone.
    /// </summary>
    private static Expression<Func<TEntity, (TResult Value, TCursor Cursor)>> BuildCombinedSelector<TResult, TCursor>(
        Expression<Func<TEntity, TResult>> selector,
        Expression<Func<TEntity, TCursor>> cursorSelector)
    {
        var parameter = cursorSelector.Parameters[0];
        var resultBody = new ParameterReplacer(selector.Parameters[0], parameter).Visit(selector.Body);

        var tupleConstructor = typeof(ValueTuple<TResult, TCursor>).GetConstructor([typeof(TResult), typeof(TCursor)])!;
        var newTuple = Expression.New(tupleConstructor, resultBody, cursorSelector.Body);

        return Expression.Lambda<Func<TEntity, (TResult Value, TCursor Cursor)>>(newTuple, parameter);
    }

    /// <summary>Replaces one parameter (and only that one) with another.</summary>
    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    #endregion

    /// <summary>
    /// Applies a specification to the queryable and returns the configured query
    /// </summary>
    /// <param name="spec">The specification to apply</param>
    /// <returns>The configured query with specification applied</returns>
    private IQueryable<TEntity> ApplySpecification(BaseSpecification<TEntity> spec)
    {
        var query = GetQueryable();

        if (spec.Criteria != null)
            query = query.Where(spec.Criteria);

        query = spec.Includes.Aggregate(query, (current, include) => current.Include(include));

        query = spec.IncludeStrings.Aggregate(query, (current, include) => current.Include(include));

        if (spec.GroupBy != null)
        {
            // EF Core cannot translate GroupBy(...).SelectMany(g => g). Grouping a flat entity list means keeping the
            // rows of each group together: the group key is the primary sort key, the specification's order applies
            // within each group.
            var grouped = query.OrderBy(spec.GroupBy);
            if (spec.OrderBy != null)
                grouped = grouped.ThenBy(spec.OrderBy);
            if (spec.OrderByDescending != null)
                grouped = grouped.ThenByDescending(spec.OrderByDescending);
            query = grouped;
        }
        else
        {
            if (spec.OrderBy != null)
                query = query.OrderBy(spec.OrderBy);

            if (spec.OrderByDescending != null)
                query = query.OrderByDescending(spec.OrderByDescending);
        }

        if (spec.IsPagingEnabled)
            query = query.Skip(spec.Skip).Take(spec.Take);

        return query;
    }
}
