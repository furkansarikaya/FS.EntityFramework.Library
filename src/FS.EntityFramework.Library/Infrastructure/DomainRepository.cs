using System.Linq.Expressions;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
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
    private static readonly MethodInfo StringContainsMethod = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;
    private static readonly MethodInfo StringToLowerMethod = typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!;
    private static readonly ConditionalWeakTable<Type, ToStringMethodCache> ToStringMethods = new();

    private sealed class ToStringMethodCache(MethodInfo? method)
    {
        public MethodInfo? Method { get; } = method;
    }

    private readonly IUnitOfWork _unitOfWork;
    private readonly Interfaces.IRepository<TAggregate, TKey> _efRepository;
    private readonly DbContext _context;
    private readonly RepositoryOperationObserver _observer;

    /// <summary>
    /// <c>RelationalQueryableExtensions.AsSplitQuery&lt;TAggregate&gt;</c>, or <see langword="null"/> when
    /// Microsoft.EntityFrameworkCore.Relational is not loaded (non-relational provider). Resolved by reflection so
    /// the core package does not depend on the relational package.
    /// </summary>
    private static readonly MethodInfo? AsSplitQueryMethod = FindAsSplitQueryMethod();

    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "AsSplitQuery is instantiated over the aggregate type, which is already referenced by this class.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The aggregate is a reference type, whose generic instantiations share canonical code and need no extra native code.")]
    private static MethodInfo? FindAsSplitQueryMethod()
    {
        var relationalExtensionsType = Type.GetType(
            "Microsoft.EntityFrameworkCore.RelationalQueryableExtensions, Microsoft.EntityFrameworkCore.Relational",
            throwOnError: false);

        return relationalExtensionsType?
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m is { Name: "AsSplitQuery", IsGenericMethodDefinition: true } && m.GetParameters().Length == 1)?
            .MakeGenericMethod(typeof(TAggregate));
    }

    /// <summary>
    /// Initializes a new instance of the DomainRepository class
    /// </summary>
    /// <param name="unitOfWork">The unit of work</param>
    /// <param name="context">The DbContext instance</param>
    public DomainRepository(IUnitOfWork unitOfWork, DbContext context)
    {
        _unitOfWork = unitOfWork;
        _context = context;
        _efRepository = _unitOfWork.GetRepository<TAggregate, TKey>();
        // Metrics, clock and WithTracing() from the context's services; the methods that delegate to the
        // IRepository (GetByIdAsync, AddAsync, ...) are measured there
        _observer = RepositoryOperationObserver.ForContext(context, typeof(TAggregate));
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
    public async Task<IEnumerable<TAggregate>> FindAsync(Domain.ISpecification<TAggregate> specification, CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("find", async () =>
        {
            var query = BuildQuery(specification);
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
            var query = _context.Set<TAggregate>().AsQueryable();

            query = ApplyQueryFilterSettings(query, specification);

            query = query.Where(specification.ToExpression());

            foreach (var criteria in specification.AdditionalCriteria)
                query = query.Where(criteria);

            if (!string.IsNullOrWhiteSpace(specification.SearchTerm) &&
                specification.SearchProperties != null &&
                specification.SearchProperties.Any())
            {
                query = ApplySearch(query, specification);
            }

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
            var query = _context.Set<TAggregate>().AsQueryable();

            query = ApplyQueryFilterSettings(query, specification);

            query = query.Where(specification.ToExpression());

            foreach (var criteria in specification.AdditionalCriteria)
                query = query.Where(criteria);

            if (!string.IsNullOrWhiteSpace(specification.SearchTerm) &&
                specification.SearchProperties != null &&
                specification.SearchProperties.Any())
            {
                query = ApplySearch(query, specification);
            }

            return await query.CountAsync(cancellationToken);
        });
    }

    /// <summary>
    /// Builds a complete query from the specification with all configurations applied.
    /// This is the core method that transforms a specification into an executable query.
    /// </summary>
    /// <param name="specification">The specification to build query from</param>
    /// <returns>A configured IQueryable ready for execution</returns>
    private IQueryable<TAggregate> BuildQuery(Domain.ISpecification<TAggregate> specification)
    {
        // Start with DbSet to get proper IQueryable<T>
        IQueryable<TAggregate> query = _context.Set<TAggregate>();

        // Apply tracking configuration
        if (specification.DisableTracking)
        {
            query = specification.UseIdentityResolution
                ? query.AsNoTrackingWithIdentityResolution()
                : query.AsNoTracking();
        }

        // 1. Apply query filters setting
        query = ApplyQueryFilterSettings(query, specification);

        // 2. Apply query tag for debugging
        if (!string.IsNullOrWhiteSpace(specification.QueryTag))
        {
            query = query.TagWith(specification.QueryTag);
        }

        // 3. Apply split query setting (must be before includes)
        // Uses reflection to support both relational and non-relational providers
        if (specification.AsSplitQuery)
        {
            query = ApplySplitQueryIfAvailable(query);
        }

        // 4. Apply the core predicate
        query = query.Where(specification.ToExpression());

        // 4.5. Apply additional criteria
        foreach (var criteria in specification.AdditionalCriteria)
        {
            query = query.Where(criteria);
        }

        // 5. Apply search if configured
        if (!string.IsNullOrWhiteSpace(specification.SearchTerm) &&
            specification.SearchProperties != null &&
            specification.SearchProperties.Any())
        {
            query = ApplySearch(query, specification);
        }

        // 6. Apply expression-based includes (simple)
        foreach (var include in specification.Includes)
        {
            query = query.Include(include);
        }

        // 7. Apply advanced includes with ThenInclude support
        query = ApplyAdvancedIncludes(query, specification);

        // 8. Apply string-based includes
        foreach (var includeString in specification.IncludeStrings)
        {
            query = query.Include(includeString);
        }

        // 9. Grouping is applied as the primary sort key in step 11 (EF Core cannot translate GroupBy(...).SelectMany(g => g))

        // 10. Apply distinct if configured
        if (specification.IsDistinct)
        {
            query = query.Distinct();
        }

        // 11. Apply ordering
        query = ApplyOrdering(query, specification);

        // 12. Apply pagination if enabled
        if (specification.IsPagingEnabled)
        {
            query = query.Skip(specification.Skip).Take(specification.Take);
        }
        // 13. Apply limit if set (without pagination)
        else if (specification.Limit.HasValue)
        {
            query = query.Take(specification.Limit.Value);
        }

        return query;
    }

    /// <summary>
    /// Applies advanced includes with ThenInclude support using reflection.
    /// </summary>
    private IQueryable<TAggregate> ApplyAdvancedIncludes(
        IQueryable<TAggregate> query,
        Domain.ISpecification<TAggregate> specification)
    {
        if (!specification.IncludeExpressions.Any())
            return query;

        // Group include expressions by their root (expressions without previous include)
        var rootIncludes = specification.IncludeExpressions
            .Where(e => e.PreviousInclude == null)
            .ToList();

        foreach (var rootInclude in rootIncludes)
        {
            query = ApplyIncludeChain(query, rootInclude, specification.IncludeExpressions.ToList());
        }

        return query;
    }

    /// <summary>
    /// Applies an include chain starting from a root include expression.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "Include/ThenInclude are instantiated over the aggregate and the navigation types named by the caller's own include expressions, which are therefore already referenced.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Navigation types are reference types (or IEnumerable of them), whose generic instantiations share canonical code and need no extra native code.")]
    private IQueryable<TAggregate> ApplyIncludeChain(
        IQueryable<TAggregate> query,
        Domain.IncludeExpressionInfo rootInclude,
        List<Domain.IncludeExpressionInfo> allIncludes)
    {
        // Apply the root include
        // Use expression's ReturnType instead of PropertyType:
        // For reference includes: ReturnType = PropertyType (e.g., Customer)
        // For collection includes: ReturnType = IEnumerable<PropertyType> (e.g., IEnumerable<OrderItem>)
        // This ensures the generic type matches the expression's delegate signature
        var genericIncludeMethod = EfIncludeMethods.Include.Value.MakeGenericMethod(typeof(TAggregate), rootInclude.Expression.ReturnType);

        var includableQuery = genericIncludeMethod.Invoke(null, [query, rootInclude.Expression]);

        // Find and apply ThenIncludes
        var childIncludes = allIncludes
            .Where(e => e.PreviousInclude == rootInclude)
            .ToList();

        foreach (var childInclude in childIncludes)
        {
            includableQuery = ApplyThenIncludeChain(includableQuery!, rootInclude, childInclude, allIncludes);
        }

        return (IQueryable<TAggregate>)includableQuery!;
    }

    /// <summary>
    /// Applies ThenInclude recursively.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "Include/ThenInclude are instantiated over the aggregate and the navigation types named by the caller's own include expressions, which are therefore already referenced.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Navigation types are reference types (or IEnumerable of them), whose generic instantiations share canonical code and need no extra native code.")]
    private object ApplyThenIncludeChain(
        object includableQuery,
        Domain.IncludeExpressionInfo parentInclude,
        Domain.IncludeExpressionInfo currentInclude,
        List<Domain.IncludeExpressionInfo> allIncludes)
    {
        // Get the appropriate ThenInclude method based on whether parent is collection
        var thenIncludeMethod = parentInclude.IsCollection
            ? EfIncludeMethods.ThenIncludeCollection.Value
            : EfIncludeMethods.ThenIncludeReference.Value;

        // parentInclude.PropertyType is the element type (e.g., OrderItem) which is correct
        // for TPreviousProperty - the IEnumerable<> wrapper is in the method's parameter type.
        // currentInclude uses Expression.ReturnType to handle collection ThenIncludes:
        // For reference: ReturnType = PropertyType (e.g., Product)
        // For collection: ReturnType = IEnumerable<PropertyType> (e.g., IEnumerable<Tag>)
        var genericThenIncludeMethod = thenIncludeMethod.MakeGenericMethod(
            typeof(TAggregate),
            parentInclude.PropertyType,
            currentInclude.Expression.ReturnType);

        var newIncludableQuery = genericThenIncludeMethod.Invoke(null, [includableQuery, currentInclude.Expression]);

        // Apply child ThenIncludes recursively
        var childIncludes = allIncludes
            .Where(e => e.PreviousInclude == currentInclude)
            .ToList();

        foreach (var childInclude in childIncludes)
        {
            newIncludableQuery = ApplyThenIncludeChain(newIncludableQuery!, currentInclude, childInclude, allIncludes);
        }

        return newIncludableQuery!;
    }

    /// <summary>
    /// Applies the specification's query filter settings: <see cref="Domain.ISpecification{T}.IgnoreQueryFilters"/>
    /// disables every filter; <see cref="Domain.ISpecification{T}.IgnoreSoftDeleteFilter"/> disables only the soft
    /// delete filter (<see cref="SoftDeleteQueryFilter.Name"/>), so application filters such as tenants stay active.
    /// </summary>
    private static IQueryable<TAggregate> ApplyQueryFilterSettings(IQueryable<TAggregate> query, Domain.ISpecification<TAggregate> specification)
    {
        if (specification.IgnoreQueryFilters)
            return query.IgnoreQueryFilters();

        return specification.IgnoreSoftDeleteFilter
            ? query.IgnoreQueryFilters([SoftDeleteQueryFilter.Name])
            : query;
    }

    /// <summary>
    /// Applies split query optimization if available in the current EF Core provider.
    /// This method uses reflection to ensure compatibility with both relational and non-relational providers.
    /// Split query prevents cartesian explosion when loading multiple collections.
    /// </summary>
    /// <remarks>
    /// Only the query is configured here; nothing is caught. Since EF Core 11 executing a split query throws
    /// <c>DbQueryConcurrencyException</c> when the data changes between its SQL queries, and that exception
    /// reaches the caller unchanged.
    /// </remarks>
    /// <param name="query">The query to apply split query to</param>
    /// <returns>The query with split query applied, or the original query if the provider is not relational</returns>
    private static IQueryable<TAggregate> ApplySplitQueryIfAvailable(IQueryable<TAggregate> query)
    {
        if (AsSplitQueryMethod == null)
            return query;

        return (IQueryable<TAggregate>)AsSplitQueryMethod.Invoke(
            null, BindingFlags.DoNotWrapExceptions, binder: null, [query], culture: null)!;
    }

    /// <summary>
    /// Applies all ordering expressions from the specification to the query.
    /// Handles multiple order expressions correctly (OrderBy → ThenBy chain).
    /// </summary>
    /// <param name="query">The query to apply ordering to</param>
    /// <param name="specification">The specification containing ordering expressions</param>
    /// <returns>The query with ordering applied</returns>
    private static IQueryable<TAggregate> ApplyOrdering(
        IQueryable<TAggregate> query,
        Domain.ISpecification<TAggregate> specification)
    {
        IOrderedQueryable<TAggregate>? orderedQuery = null;

        // Grouping a flat entity list means keeping the rows of each group together: the group key is the primary
        // sort key and the specification's order expressions apply within each group
        if (specification.GroupBy != null)
        {
            orderedQuery = query.OrderBy(specification.GroupBy);
        }

        // The first ordering expression uses OrderBy/OrderByDescending, the following ones ThenBy/ThenByDescending
        foreach (var (keySelector, ascending) in specification.OrderExpressions)
        {
            orderedQuery = orderedQuery == null
                ? ascending ? query.OrderBy(keySelector) : query.OrderByDescending(keySelector)
                : ascending ? orderedQuery.ThenBy(keySelector) : orderedQuery.ThenByDescending(keySelector);
        }

        return orderedQuery ?? query;
    }

    /// <summary>
    /// Applies text-based search across multiple properties using OR logic.
    /// Search is case-insensitive and uses Contains semantics.
    /// </summary>
    /// <param name="query">The query to apply search to</param>
    /// <param name="specification">The specification containing search configuration</param>
    /// <returns>The query with search filter applied</returns>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "ToString() is declared on object and is never trimmed, so it is found on every property type.")]
    private static IQueryable<TAggregate> ApplySearch(
        IQueryable<TAggregate> query,
        Domain.ISpecification<TAggregate> specification)
    {
        if (string.IsNullOrWhiteSpace(specification.SearchTerm) ||
            specification.SearchProperties == null ||
            !specification.SearchProperties.Any())
        {
            return query;
        }

        // Build a combined OR expression for all search properties
        var parameter = Expression.Parameter(typeof(TAggregate), "x");
        Expression? searchExpression = null;

        // Invariant: under tr-TR, ToLower() turns "I" into the dotless "ı", which never matches the database's lower()
        var searchTerm = specification.SearchTerm.ToLowerInvariant();
        // A query parameter, never a constant: one query plan for every term, and the term stays out of the SQL text
        // and logs
        var searchValue = Extensions.QueryParameter.Bind(searchTerm);

        foreach (var propertySelector in specification.SearchProperties)
        {
            // Get the property from the expression by replacing the parameter
            var propertyExpression = new ParameterReplacer(propertySelector.Parameters[0], parameter).Visit(propertySelector.Body);

            // Search properties are Expression<Func<T, object>>: a value-type property arrives boxed
            // (Convert(x.Priority, object)), and object.ToString() cannot be translated. Search the property itself.
            if (propertyExpression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } boxed)
                propertyExpression = boxed.Operand;

            // Ensure it's a string property
            if (propertyExpression.Type != typeof(string))
            {
                // Try to convert to string
                var toStringMethod = ToStringMethods.GetValue(propertyExpression.Type,
                    static type => new ToStringMethodCache(type.GetMethod(nameof(ToString), Type.EmptyTypes))).Method;
                if (toStringMethod != null)
                {
                    propertyExpression = Expression.Call(propertyExpression, toStringMethod);
                }
                else
                {
                    continue; // Skip non-string properties without ToString
                }
            }


            // Create null check
            var nullCheck = Expression.NotEqual(
                propertyExpression,
                Expression.Constant(null, typeof(string)));

            // Create: property.ToLower().Contains(searchTerm)
            var toLowerCall = Expression.Call(propertyExpression, StringToLowerMethod);
            var containsCall = Expression.Call(
                toLowerCall,
                StringContainsMethod,
                searchValue);

            // Combine with null check: property != null && property.ToLower().Contains(searchTerm)
            var propertyCondition = Expression.AndAlso(nullCheck, containsCall);

            // Combine with OR
            searchExpression = searchExpression == null
                ? propertyCondition
                : Expression.OrElse(searchExpression, propertyCondition);
        }

        if (searchExpression != null)
        {
            var searchLambda = Expression.Lambda<Func<TAggregate, bool>>(searchExpression, parameter);
            query = query.Where(searchLambda);
        }

        return query;
    }

    /// <summary>
    /// Replaces one parameter (and only that one) with another: the parameters of nested lambdas
    /// (<c>o =&gt; o.Notes.Select(n =&gt; n.Text)...</c>) are left alone.
    /// </summary>
    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    #region Single Entity Methods

    /// <inheritdoc />
    public async Task<TAggregate?> FirstOrDefaultAsync(
        Domain.ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("first_or_default", async () =>
        {
            var query = BuildQuery(specification);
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
            var query = BuildQuery(specification);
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
    public async Task<IEnumerable<TResult>> FindAsync<TResult>(
        Domain.ISpecification<TAggregate> specification,
        Expression<Func<TAggregate, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return await _observer.Measure("find", async () =>
        {
            var query = BuildQuery(specification);
            return await query.Select(selector).ToListAsync(cancellationToken);
        });
    }

    /// <inheritdoc />
    public async Task<IEnumerable<TResult>> FindWithSelectorAsync<TResult>(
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

            var query = BuildQuery(specification);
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
            var query = BuildQuery(specification);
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
            var baseQuery = BuildQueryWithoutPaging(specification);
            var totalCount = await baseQuery.CountAsync(cancellationToken);

            // Build query with pagination
            var query = BuildQuery(specification);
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
            var baseQuery = BuildQueryWithoutPaging(specification);
            var totalCount = await baseQuery.CountAsync(cancellationToken);

            // Build query with pagination and projection
            var query = BuildQuery(specification);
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

    /// <summary>
    /// Builds query without pagination for counting total items.
    /// </summary>
    private IQueryable<TAggregate> BuildQueryWithoutPaging(Domain.ISpecification<TAggregate> specification)
    {
        IQueryable<TAggregate> query = _context.Set<TAggregate>();

        query = ApplyQueryFilterSettings(query, specification);

        query = query.Where(specification.ToExpression());

        foreach (var criteria in specification.AdditionalCriteria)
            query = query.Where(criteria);

        if (!string.IsNullOrWhiteSpace(specification.SearchTerm) &&
            specification.SearchProperties != null &&
            specification.SearchProperties.Any())
        {
            query = ApplySearch(query, specification);
        }

        if (specification.IsDistinct)
            query = query.Distinct();

        return query;
    }

    #endregion
}


/// <summary>
/// The Include/ThenInclude overloads of EF Core, resolved once on first use. Not generic, so every repository type
/// shares one lookup; a lookup that fails throws a descriptive error on use and is retried, instead of breaking the
/// type initialization of every repository.
/// </summary>
internal static class EfIncludeMethods
{
    internal static readonly Lazy<MethodInfo> Include = new(() => Find(nameof(EntityFrameworkQueryableExtensions.Include), 2,
        typeof(IQueryable<>), collection: null), LazyThreadSafetyMode.PublicationOnly);

    internal static readonly Lazy<MethodInfo> ThenIncludeCollection = new(() => Find(nameof(EntityFrameworkQueryableExtensions.ThenInclude), 3,
        typeof(IIncludableQueryable<,>), collection: true), LazyThreadSafetyMode.PublicationOnly);

    internal static readonly Lazy<MethodInfo> ThenIncludeReference = new(() => Find(nameof(EntityFrameworkQueryableExtensions.ThenInclude), 3,
        typeof(IIncludableQueryable<,>), collection: false), LazyThreadSafetyMode.PublicationOnly);

    private static MethodInfo Find(string name, int genericArguments, Type sourceDefinition, bool? collection)
    {
        var candidates = typeof(EntityFrameworkQueryableExtensions)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == name && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == genericArguments &&
                m.GetParameters() is [{ ParameterType: var source }, { ParameterType: var selector }] &&
                source.IsGenericType && source.GetGenericTypeDefinition() == sourceDefinition &&
                (collection is not { } isCollection || (source.GetGenericArguments()[1].IsGenericType == isCollection &&
                    (!isCollection || source.GetGenericArguments()[1].GetGenericTypeDefinition() == typeof(IEnumerable<>)))) &&
                selector.IsGenericType && selector.GetGenericTypeDefinition() == typeof(Expression<>))
            .ToList();

        return candidates.Count == 1
            ? candidates[0]
            : throw new InvalidOperationException(
                $"Expected exactly one EntityFrameworkQueryableExtensions.{name} overload for includes but found {candidates.Count}; " +
                "this version of EF Core is not supported by this library version.");
    }
}
