using FS.EntityFramework.Library.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Paging;
using FS.EntityFramework.Library.Specifications;
using Microsoft.EntityFrameworkCore.Query;

namespace FS.EntityFramework.Library.Interfaces;

/// <summary>
/// Generic repository interface for entities that provides common CRUD operations,
/// advanced querying capabilities, and support for specification pattern.
/// </summary>
/// <typeparam name="TEntity">The entity type that implements IEntity</typeparam>
/// <typeparam name="TKey">The type of the entity's primary key</typeparam>
public interface IRepository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity, in TKey> 
    where TEntity : IEntity<TKey>
    where TKey : IEquatable<TKey>
{
    #region Set-based operations

    /// <summary>Soft-deletes matching <see cref="ISoftDelete"/> rows without loading them.</summary>
    /// <param name="predicate">Rows to soft-delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <remarks>Filters remain active. The change tracker, domain events and save interceptors are bypassed.</remarks>
    Task<int> SoftDeleteWhereAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default);

    /// <summary>Restores matching soft-deleted rows without loading them.</summary>
    /// <param name="predicate">Rows to restore.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <remarks>Only the soft-delete filter is ignored; other filters remain active.</remarks>
    Task<int> RestoreWhereAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default);

    /// <summary>Permanently deletes soft-deleted rows before an optional cutoff.</summary>
    /// <param name="deletedBefore">
    /// Exclusive cutoff; null includes every soft-deleted row. Local times are converted to UTC; an unspecified kind
    /// throws <see cref="ArgumentException"/> because the delete is irreversible.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    Task<int> PurgeDeletedAsync(DateTime? deletedBefore = null, CancellationToken cancellationToken = default);

    /// <summary>Deletes matching rows in one command; soft-deletable entities are soft-deleted by default.</summary>
    /// <param name="predicate">Rows to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    Task<int> ExecuteDeleteWhereAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default);

    /// <summary>Permanently deletes matching rows in one command, also for soft-deletable entities.</summary>
    /// <param name="predicate">Rows to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    Task<int> HardDeleteWhereAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default);

    /// <summary>Updates matching rows in one command.</summary>
    /// <param name="predicate">Rows to update.</param>
    /// <param name="setters">EF Core property setters.</param>
    /// <param name="stampAudit">
    /// Set <c>UpdatedAt</c>/<c>UpdatedBy</c> automatically (when audit is configured); pass false when your setters write
    /// them. Do not set <c>UpdatedAt</c>, <c>UpdatedBy</c> or <c>Version</c> while true: two setters for one property fail on
    /// PostgreSQL and SQL Server. A <c>TenantId</c> setter is always rejected (multi-tenancy).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    /// <remarks>Automatic audit stamps apply to modification-auditable entities. Change tracking and save interceptors are bypassed.</remarks>
    Task<int> ExecuteUpdateWhereAsync(Expression<Func<TEntity, bool>> predicate,
        Action<UpdateSettersBuilder<TEntity>> setters, bool stampAudit = true, CancellationToken cancellationToken = default);

    #endregion

    // Basic CRUD operations

    /// <summary>
    /// Gets an entity by its primary key
    /// </summary>
    /// <param name="id">The primary key value</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The entity if found, otherwise null</returns>
    Task<TEntity?> GetByIdAsync(TKey id,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all entities from the repository
    /// </summary>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A read-only list of all entities</returns>
    Task<IReadOnlyList<TEntity>> GetAllAsync(List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Adds a new entity to the repository
    /// </summary>
    /// <param name="entity">The entity to add</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The added entity</returns>
    Task<TEntity> AddAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Updates an existing entity in the repository
    /// </summary>
    /// <param name="entity">The entity to update</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task UpdateAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Deletes an entity from the repository
    /// </summary>
    /// <param name="entity">The entity to delete</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task DeleteAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Deletes an entity by its primary key
    /// </summary>
    /// <param name="id">The primary key of the entity to delete</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task DeleteAsync(TKey id, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Hard deletes an entity (permanently deletes it from the database)
    /// </summary>
    /// <param name="entity">The entity to delete</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task HardDeleteAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Hard deletes an entity by its primary key (permanently deletes it from the database)
    /// </summary>
    /// <param name="id">The primary key of the entity to delete</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task HardDeleteAsync(TKey id, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Restores a soft deleted entity (only if entity implements ISoftDelete)
    /// </summary>
    /// <param name="entity">The entity to restore</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task RestoreAsync(TEntity entity, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Restores a soft deleted entity by its primary key (only if entity implements ISoftDelete)
    /// </summary>
    /// <param name="id">The primary key of the entity to restore</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task RestoreAsync(TKey id, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    // Bulk Operations
    
    /// <summary>
    /// Adds multiple entities to the repository in a single operation
    /// </summary>
    /// <param name="entities">The entities to add</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BulkInsertAsync(IEnumerable<TEntity> entities, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Updates multiple entities in the repository in a single operation
    /// </summary>
    /// <param name="entities">The entities to update</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [Obsolete("Use BulkUpdateAsync. BulkUpdate will be removed in the next major version.")]
    Task BulkUpdate(IEnumerable<TEntity> entities, bool saveChanges = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates multiple entities through the change tracker (<c>UpdateRange</c>: every entity is marked
    /// <c>Modified</c>, all columns are written, interceptors, audit and concurrency tokens apply) and, with
    /// <paramref name="saveChanges"/>, saves them. Not a set-based <c>ExecuteUpdate</c>: use
    /// <c>ExecuteUpdateWhereAsync</c> for that.
    /// </summary>
    /// <param name="entities">The entities to update</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BulkUpdateAsync(IEnumerable<TEntity> entities, bool saveChanges = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the entities whose primary key is in <paramref name="ids"/>, in one query: <c>WHERE Id IN (...)</c> with
    /// the keys bound as parameters, never as SQL text (EF Core's parameterized collection translation; how many
    /// parameters, padded or a single array/JSON parameter, depends on EF Core and the provider). Keys without an
    /// entity are left out; the order of the result is not defined.
    /// </summary>
    /// <param name="ids">The primary keys; an empty collection returns an empty list without a query.</param>
    /// <param name="disableTracking">Whether to disable change tracking (default: untracked).</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The entities found.</returns>
    Task<IReadOnlyList<TEntity>> GetByIdsAsync(IReadOnlyCollection<TKey> ids, bool disableTracking = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the entity with the greatest <paramref name="selector"/> value (<c>OrderByDescending(selector).FirstOrDefault()</c>,
    /// one row read), or <see langword="null"/> when no entity matches. Ties are resolved by the database. Rows whose
    /// value is <see langword="null"/> are skipped, as by LINQ's <c>MaxBy</c>/<c>MinBy</c> (the same on every provider).
    /// </summary>
    /// <typeparam name="TValue">The type of the compared value.</typeparam>
    /// <param name="selector">The compared value, for example <c>o =&gt; o.CreatedAt</c>.</param>
    /// <param name="predicate">Optional filter.</param>
    /// <param name="disableTracking">Whether to disable change tracking (default: untracked).</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The entity, or <see langword="null"/>.</returns>
    Task<TEntity?> MaxByAsync<TValue>(Expression<Func<TEntity, TValue>> selector,
        Expression<Func<TEntity, bool>>? predicate = null, bool disableTracking = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the entity with the least <paramref name="selector"/> value (<c>OrderBy(selector).FirstOrDefault()</c>,
    /// one row read), or <see langword="null"/> when no entity matches. Ties are resolved by the database. Rows whose
    /// value is <see langword="null"/> are skipped, as by LINQ's <c>MaxBy</c>/<c>MinBy</c> (the same on every provider).
    /// </summary>
    /// <typeparam name="TValue">The type of the compared value.</typeparam>
    /// <param name="selector">The compared value, for example <c>o =&gt; o.CreatedAt</c>.</param>
    /// <param name="predicate">Optional filter.</param>
    /// <param name="disableTracking">Whether to disable change tracking (default: untracked).</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The entity, or <see langword="null"/>.</returns>
    Task<TEntity?> MinByAsync<TValue>(Expression<Func<TEntity, TValue>> selector,
        Expression<Func<TEntity, bool>>? predicate = null, bool disableTracking = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes multiple entities matching the predicate in a single operation
    /// </summary>
    /// <param name="predicate">The predicate to filter entities for deletion</param>
    /// <param name="saveChanges">Whether to immediately save changes to the database</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BulkDeleteAsync(Expression<Func<TEntity, bool>> predicate, bool saveChanges = false, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Saves all pending changes to the database
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The number of state entries written to the database</returns>
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    // Advanced queries
    
    /// <summary>
    /// Gets entities with string-based include for related data
    /// </summary>
    /// <param name="predicate">Filter predicate</param>
    /// <param name="orderBy">Ordering function</param>
    /// <param name="includeString">Include string for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A read-only list of entities</returns>
    Task<IReadOnlyList<TEntity>> GetWithIncludeStringAsync(
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        string? includeString = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets entities with expression-based includes for related data
    /// </summary>
    /// <param name="predicate">Filter predicate</param>
    /// <param name="orderBy">Ordering function</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A read-only list of entities</returns>
    Task<IReadOnlyList<TEntity>> GetWithIncludesAsync(
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default);
    
    // Specification pattern kullanarak sorgulama
    
    /// <summary>
    /// Gets entities using the specification pattern
    /// </summary>
    /// <param name="spec">The specification containing query criteria</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A read-only list of entities matching the specification</returns>
    Task<IReadOnlyList<TEntity>> GetAsync(BaseSpecification<TEntity> spec,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the entities of a domain specification (<see cref="Domain.DomainSpecification{T}"/>) exactly as
    /// <c>IDomainRepository.FindAsync</c> reads them: query filter settings, tag, split query, criteria, additional
    /// criteria, search, includes (also filtered and <c>ThenInclude</c> chains), distinct, grouping, ordering, paging
    /// or limit, and tracking (untracked by default).
    /// </summary>
    /// <param name="specification">The specification.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The entities.</returns>
    Task<IReadOnlyList<TEntity>> GetAsync(Domain.ISpecification<TEntity> specification, CancellationToken cancellationToken = default);

    // Streaming

    /// <summary>
    /// Streams the matching entities, untracked, without loading them all: the query runs when the enumeration starts
    /// and rows are read as they are consumed (<c>AsAsyncEnumerable()</c>). Measured as the <c>stream</c> operation,
    /// from the start of the enumeration to its end (completed, abandoned or failed).
    /// </summary>
    /// <param name="predicate">Optional filter.</param>
    /// <param name="orderBy">Optional ordering.</param>
    /// <param name="cancellationToken">Cancels the enumeration (combined with a token passed to <c>WithCancellation</c>).</param>
    /// <returns>A deferred asynchronous sequence; enumerate it once, and do not use the context while enumerating.</returns>
    IAsyncEnumerable<TEntity> StreamAsync(Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null, CancellationToken cancellationToken = default);

    /// <summary>Streams a projection of the matching entities (see <see cref="StreamAsync(Expression{Func{TEntity, bool}}?, Func{IQueryable{TEntity}, IOrderedQueryable{TEntity}}?, CancellationToken)"/>).</summary>
    /// <typeparam name="TResult">The projected type.</typeparam>
    /// <param name="predicate">Filter, or <see langword="null"/> for all entities.</param>
    /// <param name="selector">The projection.</param>
    /// <param name="orderBy">Optional ordering, applied before the projection.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>A deferred asynchronous sequence.</returns>
    IAsyncEnumerable<TResult> StreamAsync<TResult>(Expression<Func<TEntity, bool>>? predicate,
        Expression<Func<TEntity, TResult>> selector,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null, CancellationToken cancellationToken = default);

    /// <summary>Streams the entities of a specification, untracked (see <see cref="GetAsync(BaseSpecification{TEntity}, CancellationToken)"/>).</summary>
    /// <param name="spec">The specification.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>A deferred asynchronous sequence.</returns>
    IAsyncEnumerable<TEntity> StreamAsync(BaseSpecification<TEntity> spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams the entities of a domain specification; tracking follows the specification (untracked by default). See
    /// <see cref="GetAsync(Domain.ISpecification{TEntity}, CancellationToken)"/>.
    /// </summary>
    /// <param name="specification">The specification.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>A deferred asynchronous sequence.</returns>
    IAsyncEnumerable<TEntity> StreamAsync(Domain.ISpecification<TEntity> specification, CancellationToken cancellationToken = default);

    // Paging

    /// <summary>
    /// Reads one keyset (seek) page, ordered by <paramref name="keys"/> with the primary key appended as a tie-breaker:
    /// <c>GetKeysetPagedAsync(20, page.LastCursor, null, k =&gt; k.Descending(o =&gt; o.CreatedAt))</c>. Unlike
    /// offset paging, a page costs the same at any depth and rows inserted or deleted elsewhere do not shift pages.
    /// </summary>
    /// <param name="pageSize">The number of entities per page (at least 1).</param>
    /// <param name="afterCursor">The <c>LastCursor</c> of a page, for the page after it; <see langword="null"/> for the first page.</param>
    /// <param name="beforeCursor">The <c>FirstCursor</c> of a page, for the page before it (in the same order).</param>
    /// <param name="keys">The sort keys; mixed directions are allowed. See <see cref="KeysetBuilder{T}"/> for supported keys.</param>
    /// <param name="predicate">Optional filter.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>
    /// The page (untracked) with opaque <c>FirstCursor</c>/<c>LastCursor</c> (<see langword="null"/> for an empty
    /// page). <c>HasNext</c>/<c>HasPrevious</c> follow <c>GetCursorPagedAsync</c>: the side a cursor came from counts
    /// as having a page.
    /// </returns>
    /// <remarks>
    /// A cursor is Base64Url JSON of the key values with a checksum. The checksum detects a cursor issued for other keys
    /// or another entity and corrupted cursors; it is not a signature, so a client can build a cursor. That only moves
    /// where the page starts inside the same query (filters and query filters still apply), and cursor values are
    /// always bound as query parameters. Cursors stay valid while the keys stay the same.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// A cursor is malformed, too long or was issued for other keys; both cursors are given; or a key is not supported.
    /// </exception>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    Task<ICursorPaginate<TEntity, string>> GetKeysetPagedAsync(int pageSize, string? afterCursor, string? beforeCursor,
        Action<KeysetBuilder<TEntity>> keys, Expression<Func<TEntity, bool>>? predicate = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one keyset page of the entities of a specification (criteria and includes); see
    /// <see cref="GetKeysetPagedAsync(int, string?, string?, Action{KeysetBuilder{TEntity}}, Expression{Func{TEntity, bool}}?, CancellationToken)"/>.
    /// </summary>
    /// <param name="spec">Criteria and includes; it must not order, group or page (the keys define that).</param>
    /// <param name="pageSize">The number of entities per page (at least 1).</param>
    /// <param name="afterCursor">The <c>LastCursor</c> of a page, for the page after it.</param>
    /// <param name="beforeCursor">The <c>FirstCursor</c> of a page, for the page before it.</param>
    /// <param name="keys">The sort keys.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The page with opaque cursors.</returns>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    Task<ICursorPaginate<TEntity, string>> GetKeysetPagedAsync(BaseSpecification<TEntity> spec, int pageSize,
        string? afterCursor, string? beforeCursor, Action<KeysetBuilder<TEntity>> keys, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one keyset page of the entities of a domain specification (criteria, search, includes, query filter
    /// settings, tracking); see
    /// <see cref="GetKeysetPagedAsync(int, string?, string?, Action{KeysetBuilder{TEntity}}, Expression{Func{TEntity, bool}}?, CancellationToken)"/>.
    /// </summary>
    /// <param name="specification">The specification; it must not order, group, page or limit (the keys define that).</param>
    /// <param name="pageSize">The number of entities per page (at least 1).</param>
    /// <param name="afterCursor">The <c>LastCursor</c> of a page, for the page after it.</param>
    /// <param name="beforeCursor">The <c>FirstCursor</c> of a page, for the page before it.</param>
    /// <param name="keys">The sort keys.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The page with opaque cursors.</returns>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    Task<ICursorPaginate<TEntity, string>> GetKeysetPagedAsync(Domain.ISpecification<TEntity> specification, int pageSize,
        string? afterCursor, string? beforeCursor, Action<KeysetBuilder<TEntity>> keys, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one keyset page for an (untrusted) <see cref="FilterModel"/>: its filters and search term select the rows
    /// and its <see cref="FilterModel.Sorts"/> are the keys, under the registered <see cref="FilterOptions"/>
    /// (<c>FilterableProperties</c>, <c>SortableProperties</c>, <c>MaxSortItems</c>, <c>MaxPageSize</c>,
    /// <c>ExcludeFromFiltering()</c>). As with <c>ApplySort</c>, a sort field that is not allowed, unknown, nested or
    /// cannot be a keyset key (nullable, unordered type, value converter) is skipped; the primary key is always appended.
    /// </summary>
    /// <param name="filter">The filter, search term and sorts.</param>
    /// <param name="pageSize">The number of entities per page (at least 1, at most <c>FilterOptions.MaxPageSize</c>).</param>
    /// <param name="afterCursor">The <c>LastCursor</c> of a page, for the page after it.</param>
    /// <param name="beforeCursor">The <c>FirstCursor</c> of a page, for the page before it.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The page with opaque cursors.</returns>
    /// <exception cref="ArgumentException">A cursor is invalid, or a request limit of <see cref="FilterOptions"/> is exceeded.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="pageSize"/> is not positive or exceeds <c>MaxPageSize</c>.</exception>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    Task<ICursorPaginate<TEntity, string>> GetKeysetPagedWithFilterAsync(FilterModel filter, int pageSize,
        string? afterCursor, string? beforeCursor, CancellationToken cancellationToken = default);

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
    Task<IPaginate<TEntity>> GetPagedAsync(
        int pageIndex, 
        int pageSize,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default);
    
    // Dinamik Filtreleme
    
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
    Task<IPaginate<TEntity>> GetPagedWithFilterAsync(
        FilterModel filter,
        int pageIndex,
        int pageSize,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default);
    
    // Advanced Query Operations

    /// <summary>
    /// Gets the first entity matching the predicate or null if not found
    /// </summary>
    /// <param name="predicate">The predicate to match</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The first matching entity or null</returns>
    Task<TEntity?> FirstOrDefaultAsync(Expression<Func<TEntity, bool>> predicate,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds entities matching the predicate with optional ordering and includes
    /// </summary>
    /// <param name="predicate">The predicate to match</param>
    /// <param name="orderBy">Ordering function</param>
    /// <param name="includes">Include expressions for related data</param>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An enumerable of matching entities</returns>
    Task<IReadOnlyList<TEntity>> FindAsync(Expression<Func<TEntity, bool>> predicate,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Checks if any entity matches the predicate
    /// </summary>
    /// <param name="predicate">The predicate to match</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if any entity matches the predicate; otherwise, false</returns>
    Task<bool> ExistsAsync(Expression<Func<TEntity, bool>> predicate, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Gets the count of entities matching the predicate
    /// </summary>
    /// <param name="predicate">The predicate to match (optional, counts all if null)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The count of matching entities</returns>
    Task<int> CountAsync(Expression<Func<TEntity, bool>>? predicate = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the single entity matching the predicate or null if not found.
    /// Throws an exception if more than one entity matches the predicate.
    /// Use this for queries where you expect zero or one result.
    /// </summary>
    /// <param name="predicate">A filter expression that should match at most one entity.</param>
    /// <param name="includes">Include expressions for related data.</param>
    /// <param name="disableTracking">Whether to disable change tracking.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>The entity if found; otherwise null.</returns>
    /// <exception cref="InvalidOperationException">Thrown when more than one entity matches the predicate.</exception>
    Task<TEntity?> SingleOrDefaultAsync(
        Expression<Func<TEntity, bool>> predicate,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks if any entity matches the optional predicate.
    /// More readable alternative to ExistsAsync.
    /// </summary>
    /// <param name="predicate">Optional filter predicate. If null, checks if any entities exist.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>True if any entity matches; otherwise false.</returns>
    Task<bool> AnyAsync(
        Expression<Func<TEntity, bool>>? predicate = null,
        CancellationToken cancellationToken = default);

    // Raw IQueryable for advanced LINQ queries

    /// <summary>
    /// Gets the raw IQueryable for advanced LINQ operations
    /// </summary>
    /// <param name="disableTracking">Whether to disable change tracking</param>
    /// <returns>An IQueryable for the entity type</returns>
    IQueryable<TEntity> GetQueryable(bool disableTracking = true);

    #region Projection Methods

    /// <summary>
    /// Gets an entity by its primary key and projects it to the specified result type.
    /// This method is ideal for retrieving a single entity and transforming it to a DTO or view model
    /// without loading the entire entity graph into memory.
    /// </summary>
    /// <typeparam name="TResult">The type to project the entity to. Can be a DTO, anonymous type, or any class.</typeparam>
    /// <param name="id">The primary key value of the entity to retrieve.</param>
    /// <param name="selector">
    /// A projection expression that defines how to transform the entity to the result type.
    /// Example: x => new ProductDto { Id = x.Id, Name = x.Name, CategoryName = x.Category.Name }
    /// </param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>
    /// The projected result if the entity is found; otherwise null.
    /// The query is executed with tracking disabled for optimal read performance.
    /// </returns>
    Task<TResult?> GetByIdAsync<TResult>(
        TKey id,
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all entities and projects them to the specified result type.
    /// This method is optimized for read-only scenarios where you need to retrieve
    /// all records transformed to DTOs or view models.
    /// </summary>
    /// <typeparam name="TResult">The type to project each entity to.</typeparam>
    /// <param name="selector">
    /// A projection expression that defines how to transform each entity.
    /// The expression is translated to SQL SELECT, so only the specified columns are fetched.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A read-only list of projected results. Returns an empty list if no entities exist.</returns>
    Task<IReadOnlyList<TResult>> GetAllAsync<TResult>(
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the first entity matching the predicate and projects it to the specified result type.
    /// Useful for finding a single entity by a business condition and transforming it in one query.
    /// </summary>
    /// <typeparam name="TResult">The type to project the entity to.</typeparam>
    /// <param name="predicate">A filter expression to find the entity.</param>
    /// <param name="selector">A projection expression defining the transformation.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>The projected result if found; otherwise null.</returns>
    Task<TResult?> FirstOrDefaultAsync<TResult>(
        Expression<Func<TEntity, bool>> predicate,
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the single entity matching the predicate and projects it to the specified result type.
    /// Throws an exception if zero or more than one entity matches the predicate.
    /// Use this method when you expect exactly one result for data integrity.
    /// </summary>
    /// <typeparam name="TResult">The type to project the entity to.</typeparam>
    /// <param name="predicate">A filter expression that should match exactly one entity.</param>
    /// <param name="selector">A projection expression defining the transformation.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>The projected result, or default if no entity matches.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when more than one entity matches the predicate.
    /// </exception>
    Task<TResult?> SingleOrDefaultAsync<TResult>(
        Expression<Func<TEntity, bool>> predicate,
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds all entities matching the predicate, applies optional ordering, and projects to result type.
    /// Provides full control over filtering, ordering, and projection in a single optimized query.
    /// </summary>
    /// <typeparam name="TResult">The type to project each entity to.</typeparam>
    /// <param name="predicate">A filter expression to match entities.</param>
    /// <param name="selector">A projection expression defining the transformation.</param>
    /// <param name="orderBy">Optional ordering function applied before projection.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A collection of projected results matching the predicate.</returns>
    Task<IReadOnlyList<TResult>> FindAsync<TResult>(
        Expression<Func<TEntity, bool>> predicate,
        Expression<Func<TEntity, TResult>> selector,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a paginated list of entities and projects each to the specified result type.
    /// Essential for building efficient list views with pagination where only specific fields are needed.
    /// </summary>
    /// <typeparam name="TResult">The type to project each entity to.</typeparam>
    /// <param name="selector">A projection expression defining the transformation.</param>
    /// <param name="pageIndex">The zero-based page index.</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="predicate">Optional filter to apply before pagination.</param>
    /// <param name="orderBy">Optional ordering function. Recommended for consistent pagination.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A paginated result containing projected items and pagination metadata.</returns>
    Task<IPaginate<TResult>> GetPagedAsync<TResult>(
        Expression<Func<TEntity, TResult>> selector,
        int pageIndex,
        int pageSize,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a paginated list with dynamic filtering and projects to the specified result type.
    /// Combines the power of dynamic filtering with projection for advanced search interfaces.
    /// </summary>
    /// <typeparam name="TResult">The type to project each entity to.</typeparam>
    /// <param name="selector">A projection expression defining the transformation.</param>
    /// <param name="filter">Dynamic filter model containing search term and field-specific filters.</param>
    /// <param name="pageIndex">The zero-based page index.</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="orderBy">Optional ordering function.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A paginated result of projected items matching the filter criteria.</returns>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    Task<IPaginate<TResult>> GetPagedWithFilterAsync<TResult>(
        Expression<Func<TEntity, TResult>> selector,
        FilterModel filter,
        int pageIndex,
        int pageSize,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets entities using the specification pattern and projects to the specified result type.
    /// Allows combining reusable query specifications with flexible projection.
    /// </summary>
    /// <typeparam name="TResult">The type to project each entity to.</typeparam>
    /// <param name="spec">The specification containing query criteria, includes, and ordering.</param>
    /// <param name="selector">A projection expression defining the transformation.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A read-only list of projected results matching the specification.</returns>
    Task<IReadOnlyList<TResult>> GetAsync<TResult>(
        BaseSpecification<TEntity> spec,
        Expression<Func<TEntity, TResult>> selector,
        CancellationToken cancellationToken = default);

    #endregion

    #region Cursor-Based Pagination

    /// <summary>
    /// Gets a cursor-based paginated list of entities.
    /// Cursor pagination is more efficient than offset pagination for large datasets.
    /// </summary>
    /// <typeparam name="TCursor">The type of the cursor (usually the entity's ID type).</typeparam>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="afterCursor">Return items after this cursor value (for forward pagination). With a value-type cursor (for example <c>int</c>) an omitted value is the default (0); it is ignored when a non-default <paramref name="beforeCursor"/> is given.</param>
    /// <param name="beforeCursor">Return items before this cursor value (for backward pagination). Used when <paramref name="afterCursor"/> is <see langword="null"/> or, for value-type cursors, the default value; a default <paramref name="beforeCursor"/> is ignored.</param>
    /// <param name="cursorSelector">Expression to select the cursor value from the entity.</param>
    /// <param name="predicate">Optional filter predicate.</param>
    /// <param name="orderBy">Optional ordering function; its primary sort should be by the cursor. "After" and "before" follow its direction: with <c>OrderByDescending</c>, "after" returns smaller cursor values. Default: the cursor ascending.</param>
    /// <param name="includes">Include expressions for related data.</param>
    /// <param name="disableTracking">Whether to disable change tracking.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A cursor-paginated result.</returns>
    Task<ICursorPaginate<TEntity, TCursor>> GetCursorPagedAsync<TCursor>(
        int pageSize,
        TCursor? afterCursor,
        TCursor? beforeCursor,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default) where TCursor : IComparable<TCursor>;

    /// <summary>
    /// Gets a cursor-based paginated list with projection.
    /// </summary>
    /// <typeparam name="TResult">The type to project each entity to.</typeparam>
    /// <typeparam name="TCursor">The type of the cursor.</typeparam>
    /// <param name="selector">A projection expression defining the transformation.</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="afterCursor">Return items after this cursor value (for forward pagination). With a value-type cursor (for example <c>int</c>) an omitted value is the default (0); it is ignored when a non-default <paramref name="beforeCursor"/> is given.</param>
    /// <param name="beforeCursor">Return items before this cursor value (for backward pagination). Used when <paramref name="afterCursor"/> is <see langword="null"/> or, for value-type cursors, the default value; a default <paramref name="beforeCursor"/> is ignored.</param>
    /// <param name="cursorSelector">Expression to select the cursor value from the entity.</param>
    /// <param name="predicate">Optional filter predicate.</param>
    /// <param name="orderBy">Optional ordering function; its primary sort should be by the cursor. "After" and "before" follow its direction: with <c>OrderByDescending</c>, "after" returns smaller cursor values. Default: the cursor ascending.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A cursor-paginated result with projected items.</returns>
    Task<ICursorPaginate<TResult, TCursor>> GetCursorPagedAsync<TResult, TCursor>(
        Expression<Func<TEntity, TResult>> selector,
        int pageSize,
        TCursor? afterCursor,
        TCursor? beforeCursor,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default) where TCursor : IComparable<TCursor>;

    /// <summary>
    /// Gets a cursor-based paginated list of entities, for a value-type cursor (<c>int</c>, <c>long</c>, <c>Guid</c>,
    /// <c>DateTime</c>...) where <see langword="null"/> means "no cursor": pass <c>afterCursor: null, beforeCursor:
    /// null</c> for the first page, whatever the order and whatever the key values (0 and negative keys included).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="afterCursor"/> set: the items after it in the order of <paramref name="orderBy"/> (forward,
    /// <see cref="ICursorPaginate{TItem,TCursor}.HasPrevious"/> is <see langword="true"/>). Only
    /// <paramref name="beforeCursor"/> set: the items before it (backward). Neither: the first page
    /// (<see cref="ICursorPaginate{TItem,TCursor}.HasPrevious"/> is <see langword="false"/>).
    /// </para>
    /// <para>
    /// The overload with non-nullable value-type cursors treats every <paramref name="afterCursor"/>, the default
    /// value included, as a real cursor (<c>afterCursor: 0</c> means "keys after 0"); it is kept for source
    /// compatibility.
    /// </para>
    /// </remarks>
    /// <typeparam name="TCursor">The value type of the cursor.</typeparam>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="afterCursor">The last cursor of the previous page, or <see langword="null"/>.</param>
    /// <param name="beforeCursor">The first cursor of the next page (backward paging), or <see langword="null"/>. Ignored when <paramref name="afterCursor"/> is set.</param>
    /// <param name="cursorSelector">Expression to select the cursor value from the entity.</param>
    /// <param name="predicate">Optional filter predicate.</param>
    /// <param name="orderBy">Optional ordering function; its primary sort should be by the cursor. "After" and "before" follow its direction. Default: the cursor ascending.</param>
    /// <param name="includes">Include expressions for related data.</param>
    /// <param name="disableTracking">Whether to disable change tracking.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A cursor-paginated result.</returns>
    Task<ICursorPaginate<TEntity, TCursor>> GetCursorPagedAsync<TCursor>(
        int pageSize,
        TCursor? afterCursor,
        TCursor? beforeCursor,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        List<Expression<Func<TEntity, object>>>? includes = null,
        bool disableTracking = true,
        CancellationToken cancellationToken = default) where TCursor : struct, IComparable<TCursor>;

    /// <summary>
    /// Gets a cursor-based paginated list with projection, for a value-type cursor where <see langword="null"/> means
    /// "no cursor" (see the entity overload with nullable cursors).
    /// </summary>
    /// <typeparam name="TResult">The type to project each entity to.</typeparam>
    /// <typeparam name="TCursor">The value type of the cursor.</typeparam>
    /// <param name="selector">A projection expression defining the transformation.</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="afterCursor">The last cursor of the previous page, or <see langword="null"/>.</param>
    /// <param name="beforeCursor">The first cursor of the next page (backward paging), or <see langword="null"/>. Ignored when <paramref name="afterCursor"/> is set.</param>
    /// <param name="cursorSelector">Expression to select the cursor value from the entity.</param>
    /// <param name="predicate">Optional filter predicate.</param>
    /// <param name="orderBy">Optional ordering function; its primary sort should be by the cursor. Default: the cursor ascending.</param>
    /// <param name="cancellationToken">A token to cancel the asynchronous operation.</param>
    /// <returns>A cursor-paginated result with projected items.</returns>
    Task<ICursorPaginate<TResult, TCursor>> GetCursorPagedAsync<TResult, TCursor>(
        Expression<Func<TEntity, TResult>> selector,
        int pageSize,
        TCursor? afterCursor,
        TCursor? beforeCursor,
        Expression<Func<TEntity, TCursor>> cursorSelector,
        Expression<Func<TEntity, bool>>? predicate = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken cancellationToken = default) where TCursor : struct, IComparable<TCursor>;

    #endregion
}
