using System.Linq.Expressions;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Paging;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace FS.EntityFramework.Library.Infrastructure;

/// <summary>
/// Enhanced domain repository implementation with comprehensive specification support.
/// Provides domain-centric operations with ordering, pagination, projection, and eager loading capabilities.
/// </summary>
/// <typeparam name="TAggregate">The aggregate root type</typeparam>
/// <typeparam name="TKey">The aggregate identifier type</typeparam>
public class DomainRepository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TAggregate, TKey> : Domain.IDomainRepository<TAggregate, TKey>
    where TAggregate : AggregateRoot<TKey>
    where TKey : IEquatable<TKey>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly Interfaces.IRepository<TAggregate, TKey> _efRepository;
    private readonly DbContext _context;
    private readonly RepositoryOperationObserver _observer;

    /// <summary>
    /// Initializes a new instance of the DomainRepository class over the context of <paramref name="unitOfWork"/>.
    /// </summary>
    /// <param name="unitOfWork">The unit of work: the library's <see cref="UnitOfWork"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="unitOfWork"/> is not a <see cref="UnitOfWork"/>, whose context
    /// is known; use the constructor that takes the context.</exception>
    public DomainRepository(IUnitOfWork unitOfWork)
        : this(unitOfWork, (unitOfWork as UnitOfWork)?.Context ?? throw new ArgumentException(
            $"The context of a '{unitOfWork?.GetType().Name}' is not known; pass it to DomainRepository(IUnitOfWork, DbContext).",
            nameof(unitOfWork)))
    {
    }

    /// <summary>
    /// Initializes a new instance of the DomainRepository class
    /// </summary>
    /// <param name="unitOfWork">The unit of work</param>
    /// <param name="context">The DbContext instance; with the library's <see cref="UnitOfWork"/> it must be the context of
    /// that unit of work</param>
    /// <exception cref="ArgumentException"><paramref name="context"/> is not the context of the library's
    /// <see cref="UnitOfWork"/> <paramref name="unitOfWork"/>: reads would go to one context and writes to another.</exception>
    public DomainRepository(IUnitOfWork unitOfWork, DbContext context)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        ArgumentNullException.ThrowIfNull(context);
        if (unitOfWork is UnitOfWork own && !ReferenceEquals(own.Context, context))
            throw new ArgumentException(
                $"The context '{context.GetType().Name}' is not the context of the unit of work ('{own.Context.GetType().Name}'): " +
                "a domain repository reads through the context and writes through the unit of work, so both must be the same. " +
                "With several contexts the untyped IUnitOfWork belongs to the first configured context; register DbContext for it " +
                "or use DomainRepository(IUnitOfWork).", nameof(context));
        _unitOfWork = unitOfWork;
        _context = context;
        _efRepository = _unitOfWork.GetRepository<TAggregate, TKey>();
        // Metrics, clock and WithTracing() from the context's services; the methods that delegate to the
        // IRepository (GetByIdAsync, AddAsync, ...) are measured there
        _observer = RepositoryOperationObserver.ForContext(context, typeof(TAggregate));
    }

    /// <summary>The specification's complete query over the aggregate set.</summary>
    private IQueryable<TAggregate> Query(Domain.ISpecification<TAggregate> specification) =>
        SpecificationQuery<TAggregate>.Build(_context.Set<TAggregate>(), specification);

    /// <inheritdoc />
    public IAsyncEnumerable<TAggregate> StreamAsync(Domain.ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);
        // The query is built when the enumeration starts; the operation is measured from then to its end
        return _observer.MeasureStream("stream", Stream(specification, cancellationToken), cancellationToken);
    }

    private async IAsyncEnumerable<TAggregate> Stream(Domain.ISpecification<TAggregate> specification,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var aggregate in Query(specification).AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return aggregate;
    }

    /// <inheritdoc />
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public Task<ICursorPaginate<TAggregate, string>> FindKeysetPagedAsync(
        Domain.ISpecification<TAggregate> specification,
        int pageSize,
        string? afterCursor,
        string? beforeCursor,
        Action<KeysetBuilder<TAggregate>> keys,
        CancellationToken cancellationToken = default)
    {
        var requested = KeysetArguments.Validate(pageSize, afterCursor, beforeCursor, keys);
        ArgumentNullException.ThrowIfNull(specification);
        KeysetArguments.EnsureUnordered(specification);
        return _observer.Measure("find_keyset_paged", () => KeysetPaging.PageAsync(
            SpecificationQuery<TAggregate>.Build(_context.Set<TAggregate>(), specification, ordering: false, paging: false),
            _context.Model.FindEntityType(typeof(TAggregate))!, requested, pageSize, afterCursor, beforeCursor, cancellationToken));
    }

    /// <summary>
    /// Gets an aggregate by its identifier
    /// </summary>
    public async Task<TAggregate?> GetByIdAsync(TKey id,
        List<Expression<Func<TAggregate, object>>>? includes = null,
        bool disableTracking = false,
        CancellationToken cancellationToken = default)
    {
        return await _efRepository.GetByIdAsync(id,
            includes: includes,
            disableTracking: disableTracking,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Gets an aggregate by its identifier, throwing exception if not found
    /// </summary>
    public async Task<TAggregate> GetByIdRequiredAsync(TKey id,
        List<Expression<Func<TAggregate, object>>>? includes = null,
        bool disableTracking = false,
        CancellationToken cancellationToken = default)
    {
        var aggregate = await GetByIdAsync(id,
            includes: includes,
            disableTracking: disableTracking,
            cancellationToken: cancellationToken);
        return aggregate == null ? throw new Domain.AggregateNotFoundException(typeof(TAggregate), id!) : aggregate;
    }

    /// <summary>
    /// Adds a new aggregate to the repository
    /// </summary>
    public async Task AddAsync(TAggregate aggregate, CancellationToken cancellationToken = default)
    {
        await _efRepository.AddAsync(aggregate, saveChanges: false, cancellationToken);
    }

    /// <summary>
    /// Updates an existing aggregate in the repository
    /// </summary>
    public async Task UpdateAsync(TAggregate aggregate, CancellationToken cancellationToken = default)
    {
        await _efRepository.UpdateAsync(aggregate, saveChanges: false, cancellationToken);
    }

    /// <summary>
    /// Removes an aggregate from the repository
    /// </summary>
    public async Task RemoveAsync(TAggregate aggregate, CancellationToken cancellationToken = default)
    {
        await _efRepository.DeleteAsync(aggregate, saveChanges: false, cancellationToken);
    }

    /// <summary>
    /// Finds aggregates that satisfy the given specification with comprehensive query support.
    /// Automatically applies all includes, ordering, pagination, and other query configurations.
    /// </summary>
    /// <param name="specification">The specification to apply</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Collection of aggregates matching the specification</returns>
    public async Task<IReadOnlyList<TAggregate>> FindAsync(Domain.ISpecification<TAggregate> specification, CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("find", async () =>
        {
            var query = Query(specification);
            return await query.ToListAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Checks if any aggregate satisfies the given specification.
    /// Note: Only applies the predicate, ignores includes and ordering for optimal performance.
    /// </summary>
    public async Task<bool> AnyAsync(Domain.ISpecification<TAggregate> specification, CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("any", async () =>
        {
            var query = SpecificationQuery<TAggregate>.Filter(_context.Set<TAggregate>(), specification);
            return await query.AnyAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Counts aggregates that satisfy the given specification.
    /// Note: Only applies the predicate, ignores includes and ordering for optimal performance.
    /// </summary>
    public async Task<int> CountAsync(Domain.ISpecification<TAggregate> specification, CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("count", async () =>
        {
            var query = SpecificationQuery<TAggregate>.Filter(_context.Set<TAggregate>(), specification);
            return await query.CountAsync(cancellationToken);
        });
    }

    #region Single Entity Methods

    /// <inheritdoc />
    public async Task<TAggregate?> FirstOrDefaultAsync(
        Domain.ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("first_or_default", async () =>
        {
            var query = Query(specification);
            return await query.FirstOrDefaultAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public async Task<TAggregate?> SingleOrDefaultAsync(
        Domain.ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("single_or_default", async () =>
        {
            var query = Query(specification);
            return await query.SingleOrDefaultAsync(cancellationToken);
        });
    }

    #endregion

    #region Projection Methods Implementation

    /// <inheritdoc />
    public async Task<TResult?> GetByIdAsync<TResult>(
        TKey id,
        Expression<Func<TAggregate, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("get_by_id", async () =>
        {
            return await _context.Set<TAggregate>()
                .AsNoTracking()
                .Where(a => a.Id.Equals(id))
                .Select(selector)
                .FirstOrDefaultAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TResult>> FindAsync<TResult>(
        Domain.ISpecification<TAggregate> specification,
        Expression<Func<TAggregate, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("find", async () =>
        {
            var query = Query(specification);
            return await query.Select(selector).ToListAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TResult>> FindWithSelectorAsync<TResult>(
        Domain.ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("find_with_selector", async () =>
        {
            if (specification.Selector == null)
            {
                throw new InvalidOperationException(
                    "Specification does not have a selector defined. " +
                    "Use ApplySelector<TResult>() in your specification or use FindAsync<TResult> with an explicit selector parameter.");
            }

            if (specification.SelectorResultType != typeof(TResult))
            {
                throw new InvalidOperationException(
                    $"Specification's selector returns {specification.SelectorResultType?.Name ?? "unknown"} " +
                    $"but {typeof(TResult).Name} was requested. " +
                    "Ensure the generic type parameter matches the selector's return type.");
            }

            var query = Query(specification);
            var selector = (Expression<Func<TAggregate, TResult>>)specification.Selector;
            return await query.Select(selector).ToListAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public async Task<TResult?> FirstOrDefaultAsync<TResult>(
        Domain.ISpecification<TAggregate> specification,
        Expression<Func<TAggregate, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("first_or_default", async () =>
        {
            var query = Query(specification);
            return await query.Select(selector).FirstOrDefaultAsync(cancellationToken);
        });
    }

    #endregion

    #region Paginated Results

    /// <summary>
    /// Checks the paging of <paramref name="specification"/> before any query runs: paging must be enabled, and a custom
    /// <see cref="Domain.ISpecification{T}"/> must not have a negative <c>Skip</c> or a <c>Take</c> that is not
    /// positive (a zero <c>Take</c> divided by zero when the page index was computed).
    /// </summary>
    private static void EnsurePaging(Domain.ISpecification<TAggregate> specification)
    {
        if (!specification.IsPagingEnabled)
        {
            throw new InvalidOperationException(
                "Specification must have pagination enabled. Use ApplyPagingByIndex() or ApplyPagingBySkipAndTake().");
        }

        if (specification.Skip < 0 || specification.Take <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(specification),
                $"Specification paging needs Skip >= 0 and Take > 0 (Skip: {specification.Skip}, Take: {specification.Take}).");
        }
    }

    /// <inheritdoc />
    public async Task<IPaginate<TAggregate>> FindPagedAsync(
        Domain.ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("find_paged", async () =>
        {
            EnsurePaging(specification);

            // Build query without pagination to get total count
            var baseQuery = SpecificationQuery<TAggregate>.Filter(_context.Set<TAggregate>(), specification, distinct: true);
            var totalCount = await baseQuery.CountAsync(cancellationToken);

            // Build query with pagination
            var query = Query(specification);
            var items = await query.ToListAsync(cancellationToken);

            var pageIndex = specification.Skip / specification.Take;
            var pageSize = specification.Take;

            return new Paginate<TAggregate>
            {
                Index = pageIndex,
                Size = pageSize,
                Count = totalCount,
                Items = items,
                Pages = IQueryablePaginateExtensions.PageCount(totalCount, pageSize)
            };
        });
    }

    /// <inheritdoc />
    public async Task<IPaginate<TResult>> FindPagedAsync<TResult>(
        Domain.ISpecification<TAggregate> specification,
        Expression<Func<TAggregate, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("find_paged", async () =>
        {
            EnsurePaging(specification);

            // Build query without pagination to get total count
            var baseQuery = SpecificationQuery<TAggregate>.Filter(_context.Set<TAggregate>(), specification, distinct: true);
            var totalCount = await baseQuery.CountAsync(cancellationToken);

            // Build query with pagination and projection
            var query = Query(specification);
            var items = await query.Select(selector).ToListAsync(cancellationToken);

            var pageIndex = specification.Skip / specification.Take;
            var pageSize = specification.Take;

            return new Paginate<TResult>
            {
                Index = pageIndex,
                Size = pageSize,
                Count = totalCount,
                Items = items,
                Pages = IQueryablePaginateExtensions.PageCount(totalCount, pageSize)
            };
        });
    }

    #endregion
}
