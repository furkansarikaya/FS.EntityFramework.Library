using System.Linq.Expressions;

namespace FS.EntityFramework.Library.Domain;

/// <summary>
/// Base implementation of the specification pattern for domain logic
/// Provides composition methods for building complex specifications
/// </summary>
/// <remarks>
/// A specification is not thread-safe while it is being built. Evaluating a finished specification from several threads
/// is safe (in-memory checks of <c>And</c>/<c>Or</c>/<c>Not</c> compile the operands' <c>AdditionalCriteria</c> once and
/// reuse them); do not change its criteria while another thread evaluates it.
/// </remarks>
/// <typeparam name="T">The type this specification applies to</typeparam>
public abstract class DomainSpecification<T> : ISpecification<T>
{
    private readonly List<Expression<Func<T, object>>> _includes = [];
    private readonly List<IncludeExpressionInfo> _includeExpressions = [];
    private readonly List<string> _includeStrings = [];
    private readonly List<Expression<Func<T, bool>>> _additionalCriteria = [];
    private readonly List<(Expression<Func<T, object>> KeySelector, bool Ascending)> _orderExpressions = [];
    // Compiled AdditionalCriteria for in-memory evaluation; reset whenever the criteria change.
    private Func<T, bool>[]? _compiledAdditionalCriteria;

    /// <summary>
    /// Gets the selector expression for projecting entities to a different type.
    /// </summary>
    public LambdaExpression? Selector { get; private set; }

    /// <summary>
    /// Gets the result type when a selector is applied.
    /// </summary>
    public Type? SelectorResultType { get; private set; }

    /// <summary>
    /// Gets the collection of include expressions for eager loading related entities.
    /// </summary>
    public IReadOnlyList<Expression<Func<T, object>>> Includes => _includes.AsReadOnly();

    /// <summary>
    /// Gets the collection of include expression information for advanced eager loading.
    /// </summary>
    public IReadOnlyList<IncludeExpressionInfo> IncludeExpressions => _includeExpressions.AsReadOnly();

    /// <summary>
    /// Gets the collection of include strings for eager loading related entities using string-based navigation.
    /// </summary>
    public IReadOnlyList<string> IncludeStrings => _includeStrings.AsReadOnly();

    /// <summary>
    /// Gets the collection of ordering expressions with their direction.
    /// </summary>
    public IReadOnlyList<(Expression<Func<T, object>> KeySelector, bool Ascending)> OrderExpressions => _orderExpressions.AsReadOnly();

    /// <summary>
    /// Gets additional filter criteria expressions applied to the query.
    /// These are combined with the main ToExpression() predicate using AND logic.
    /// </summary>
    public IReadOnlyList<Expression<Func<T, bool>>> AdditionalCriteria => _additionalCriteria.AsReadOnly();

    /// <summary>
    /// Gets a value indicating whether change tracking should be disabled for this specification.
    /// Disabling tracking improves performance for read-only queries.
    /// </summary>
    public bool DisableTracking { get; private set; } = true;

    /// <summary>
    /// Gets a value indicating whether to use identity resolution with no tracking.
    /// </summary>
    public bool UseIdentityResolution { get; private set; }

    /// <summary>
    /// Gets a value indicating whether pagination is enabled for this specification.
    /// </summary>
    public bool IsPagingEnabled { get; private set; }

    /// <summary>
    /// Gets the number of items to skip when pagination is enabled.
    /// Used in conjunction with Take for implementing pagination.
    /// </summary>
    public int Skip { get; private set; }

    /// <summary>
    /// Gets the number of items to take when pagination is enabled.
    /// Represents the page size in pagination scenarios.
    /// </summary>
    public int Take { get; private set; }

    /// <summary>
    /// Gets the maximum number of items to return (without pagination metadata).
    /// </summary>
    public int? Limit { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the specification should ignore every global query filter
    /// (soft delete, tenant and any other filter).
    /// </summary>
    public bool IgnoreQueryFilters { get; private set; }

    /// <summary>
    /// Gets a value indicating whether soft-deleted entities are included by ignoring only the
    /// <see cref="FS.EntityFramework.Library.Common.SoftDeleteQueryFilter.Name"/> query filter.
    /// Every other query filter (for example a tenant filter) stays active.
    /// </summary>
    public bool IgnoreSoftDeleteFilter { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the query should be split into multiple queries.
    /// Useful for complex includes that might cause cartesian explosion.
    /// </summary>
    /// <remarks>
    /// Since EF Core 11 a split query throws <c>DbQueryConcurrencyException</c> when the data changes between the
    /// individual SQL queries, instead of silently returning incomplete related collections. The library does not
    /// catch it: retry the operation, use a single query, or run it in a serializable/snapshot transaction.
    /// </remarks>
    public bool AsSplitQuery { get; private set; }

    /// <summary>
    /// Gets a value indicating whether distinct results should be returned.
    /// </summary>
    public bool IsDistinct { get; private set; }

    /// <summary>
    /// Gets the grouping expression for aggregating results.
    /// </summary>
    public Expression<Func<T, object>>? GroupBy { get; private set; }

    /// <summary>
    /// Gets the search term for text-based searching across multiple properties.
    /// </summary>
    public string? SearchTerm { get; private set; }

    /// <summary>
    /// Gets the collection of properties to search when SearchTerm is specified.
    /// </summary>
    public IReadOnlyList<Expression<Func<T, object>>>? SearchProperties { get; private set; }

    /// <summary>
    /// Gets the query tag for debugging purposes.
    /// </summary>
    public string? QueryTag { get; private set; }

    /// <summary>
    /// When implemented in a derived class, determines whether the candidate satisfies this specification
    /// </summary>
    /// <param name="candidate">The candidate to evaluate</param>
    /// <returns>True if the candidate satisfies the specification; otherwise false</returns>
    public abstract bool IsSatisfiedBy(T candidate);

    internal bool IsSatisfiedByWithAdditionalCriteria(T candidate)
    {
        if (!IsSatisfiedBy(candidate))
            return false;

        // A race compiles twice and keeps one result; both are equivalent.
        var compiled = Volatile.Read(ref _compiledAdditionalCriteria);
        if (compiled is null)
        {
            compiled = _additionalCriteria.Select(expression => expression.Compile()).ToArray();
            Volatile.Write(ref _compiledAdditionalCriteria, compiled);
        }

        foreach (var predicate in compiled)
        {
            if (!predicate(candidate))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Converts this specification to a predicate function
    /// </summary>
    /// <returns>A predicate function</returns>
    public abstract Expression<Func<T, bool>> ToExpression();

    // ===== INCLUDE METHODS =====

    /// <summary>
    /// Adds an include expression for eager loading a related entity or collection.
    /// This method enables loading of navigation properties to avoid N+1 query problems.
    /// </summary>
    /// <param name="includeExpression">Expression pointing to the navigation property to include</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// // Include single navigation property
    /// AddInclude(order => order.Customer);
    ///
    /// // Include collection navigation property
    /// AddInclude(order => order.OrderItems);
    /// </code>
    /// </example>
    protected DomainSpecification<T> AddInclude(Expression<Func<T, object>> includeExpression)
    {
        ArgumentNullException.ThrowIfNull(includeExpression);

        _includes.Add(includeExpression);
        return this;
    }

    /// <summary>
    /// Adds a type-safe include with support for ThenInclude chaining.
    /// </summary>
    /// <typeparam name="TProperty">The type of the property to include</typeparam>
    /// <param name="includeExpression">Expression pointing to the navigation property to include</param>
    /// <returns>An include builder for chaining ThenInclude calls</returns>
    /// <example>
    /// <code>
    /// // Simple include
    /// Include(order => order.Customer);
    ///
    /// // Include with ThenInclude
    /// Include(order => order.OrderItems)
    ///     .ThenInclude(item => item.Product)
    ///     .ThenInclude(product => product.Category);
    /// </code>
    /// </example>
    protected IIncludeBuilder<T, TProperty> Include<TProperty>(Expression<Func<T, TProperty>> includeExpression)
        where TProperty : class
    {
        ArgumentNullException.ThrowIfNull(includeExpression);

        var info = new IncludeExpressionInfo(
            includeExpression,
            typeof(T),
            typeof(TProperty),
            null,
            false);

        _includeExpressions.Add(info);

        return new IncludeBuilder<T, TProperty>(this, info);
    }

    /// <summary>
    /// Adds a type-safe include for a collection navigation property with ThenInclude support.
    /// </summary>
    /// <typeparam name="TProperty">The type of the items in the collection</typeparam>
    /// <param name="includeExpression">Expression pointing to the collection navigation property to include</param>
    /// <returns>An include builder for chaining ThenInclude calls</returns>
    /// <example>
    /// <code>
    /// // Include collection with ThenInclude
    /// IncludeCollection(order => order.OrderItems)
    ///     .ThenInclude(item => item.Product);
    /// </code>
    /// </example>
    protected IIncludeBuilder<T, TProperty> IncludeCollection<TProperty>(
        Expression<Func<T, IEnumerable<TProperty>>> includeExpression)
        where TProperty : class
    {
        ArgumentNullException.ThrowIfNull(includeExpression);

        var info = new IncludeExpressionInfo(
            includeExpression,
            typeof(T),
            typeof(TProperty),
            null,
            true);

        _includeExpressions.Add(info);

        return new IncludeBuilder<T, TProperty>(this, info);
    }

    /// <summary>
    /// Internal method to add include expression info from builder
    /// </summary>
    internal void AddIncludeExpressionInfo(IncludeExpressionInfo info)
    {
        _includeExpressions.Add(info);
    }

    /// <summary>
    /// Adds a string-based include for eager loading related entities using navigation property path.
    /// This method is useful for including nested properties or when working with dynamic scenarios.
    /// </summary>
    /// <param name="includeString">The navigation property path as a string (e.g., "Customer.Address")</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// // Include single level
    /// AddInclude("Customer");
    ///
    /// // Include nested properties (ThenInclude equivalent)
    /// AddInclude("OrderItems.Product");
    /// AddInclude("OrderItems.Product.Category");
    /// </code>
    /// </example>
    protected DomainSpecification<T> AddInclude(string includeString)
    {
        if (string.IsNullOrWhiteSpace(includeString))
            throw new ArgumentException("Include string cannot be null or whitespace", nameof(includeString));

        _includeStrings.Add(includeString);
        return this;
    }

    /// <summary>
    /// Adds multiple include expressions for eager loading multiple related entities.
    /// This is a convenience method for adding multiple includes in one call.
    /// </summary>
    /// <param name="includeExpressions">Collection of expressions pointing to navigation properties</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// AddIncludes(
    ///     order => order.Customer,
    ///     order => order.OrderItems,
    ///     order => order.ShippingAddress
    /// );
    /// </code>
    /// </example>
    protected DomainSpecification<T> AddIncludes(params ReadOnlySpan<Expression<Func<T, object>>> includeExpressions)
    {
        foreach (var includeExpression in includeExpressions)
        {
            if (includeExpression != null)
                _includes.Add(includeExpression);
        }

        return this;
    }

    /// <inheritdoc cref="AddIncludes(ReadOnlySpan{Expression{Func{T, object}}})"/>
    /// <remarks>Array overload kept for binary and expression-tree compatibility; a call with individual arguments binds to the span overload.</remarks>
    protected DomainSpecification<T> AddIncludes(params Expression<Func<T, object>>[] includeExpressions)
    {
        ArgumentNullException.ThrowIfNull(includeExpressions);
        return AddIncludes((ReadOnlySpan<Expression<Func<T, object>>>)includeExpressions);
    }

    /// <summary>
    /// Adds multiple string-based includes for eager loading multiple related entities.
    /// This is a convenience method for adding multiple string includes in one call.
    /// </summary>
    /// <param name="includeStrings">Collection of navigation property paths as strings</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// AddIncludes(
    ///     "Customer",
    ///     "OrderItems.Product",
    ///     "ShippingAddress.City"
    /// );
    /// </code>
    /// </example>
    protected DomainSpecification<T> AddIncludes(params ReadOnlySpan<string> includeStrings)
    {
        foreach (var includeString in includeStrings)
        {
            if (!string.IsNullOrWhiteSpace(includeString))
                _includeStrings.Add(includeString);
        }

        return this;
    }

    /// <inheritdoc cref="AddIncludes(ReadOnlySpan{string})"/>
    /// <remarks>Array overload kept for binary and expression-tree compatibility; a call with individual arguments binds to the span overload.</remarks>
    protected DomainSpecification<T> AddIncludes(params string[] includeStrings)
    {
        ArgumentNullException.ThrowIfNull(includeStrings);
        return AddIncludes((ReadOnlySpan<string>)includeStrings);
    }

    // ===== ORDERING METHODS =====

    /// <summary>
    /// Adds an ascending order expression to the specification.
    /// Multiple order expressions are applied in the order they are added (ThenBy behavior).
    /// </summary>
    /// <param name="orderExpression">Expression defining the property to order by</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// AddOrderBy(product => product.Category)
    ///     .AddOrderBy(product => product.Price);
    /// // Results in: ORDER BY Category ASC, Price ASC
    /// </code>
    /// </example>
    protected DomainSpecification<T> AddOrderBy(Expression<Func<T, object>> orderExpression)
    {
        ArgumentNullException.ThrowIfNull(orderExpression);

        _orderExpressions.Add((orderExpression, true));
        return this;
    }

    /// <summary>
    /// Adds a descending order expression to the specification.
    /// Multiple order expressions are applied in the order they are added (ThenByDescending behavior).
    /// </summary>
    /// <param name="orderExpression">Expression defining the property to order by</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// AddOrderByDescending(product => product.CreatedAt)
    ///     .AddOrderBy(product => product.Name);
    /// // Results in: ORDER BY CreatedAt DESC, Name ASC
    /// </code>
    /// </example>
    protected DomainSpecification<T> AddOrderByDescending(Expression<Func<T, object>> orderExpression)
    {
        ArgumentNullException.ThrowIfNull(orderExpression);

        _orderExpressions.Add((orderExpression, false));
        return this;
    }

    /// <summary>
    /// Clears all existing order expressions.
    /// Useful when you want to reset ordering in a derived specification.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    protected DomainSpecification<T> ClearOrdering()
    {
        _orderExpressions.Clear();
        return this;
    }

    // ===== PAGINATION METHODS =====

    /// <summary>
    /// Enables pagination for this specification with the specified page index and page size.
    /// Uses 0-based page indexing (first page is 0).
    /// </summary>
    /// <param name="pageIndex">The zero-based page index</param>
    /// <param name="pageSize">The number of items per page</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// ApplyPaging(0, 20); // First page, 20 items
    /// ApplyPaging(2, 10); // Third page, 10 items
    /// </code>
    /// </example>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageIndex"/> is negative, <paramref name="pageSize"/> is not positive, or the offset
    /// (<c>pageIndex * pageSize</c>) does not fit in an <see cref="int"/>.
    /// </exception>
    protected DomainSpecification<T> ApplyPagingByIndex(int pageIndex, int pageSize)
    {
        // Checked: a large index overflowed into a negative Skip
        Skip = Paging.IQueryablePaginateExtensions.Skip(pageIndex, pageSize, 0, nameof(pageIndex), nameof(pageSize));
        Take = pageSize;
        IsPagingEnabled = true;
        return this;
    }

    /// <summary>
    /// Applies custom skip and take values for advanced pagination scenarios.
    /// </summary>
    /// <param name="skip">The number of items to skip</param>
    /// <param name="take">The number of items to take</param>
    /// <returns>The specification instance for method chaining</returns>
    protected DomainSpecification<T> ApplyPagingBySkipAndTake(int skip, int take)
    {
        if (skip < 0)
            throw new ArgumentException("Skip must be non-negative", nameof(skip));

        if (take <= 0)
            throw new ArgumentException("Take must be positive", nameof(take));

        Skip = skip;
        Take = take;
        IsPagingEnabled = true;
        return this;
    }

    /// <summary>
    /// Limits the number of results returned without full pagination.
    /// Use this when you only need to limit results without pagination metadata.
    /// </summary>
    /// <param name="count">The maximum number of items to return</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// // Get top 10 products
    /// ApplyLimit(10);
    /// </code>
    /// </example>
    protected DomainSpecification<T> ApplyLimit(int count)
    {
        if (count <= 0)
            throw new ArgumentException("Limit must be positive", nameof(count));

        Limit = count;
        return this;
    }

    // ===== TRACKING CONTROL =====

    /// <summary>
    /// Enables change tracking for this specification.
    /// Use this when you need to modify the entities after loading them.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    protected DomainSpecification<T> EnableTracking()
    {
        DisableTracking = false;
        UseIdentityResolution = false;
        return this;
    }

    /// <summary>
    /// Enables change tracking for entities loaded by this specification.
    /// This is an alias for EnableTracking() and useful when you need to modify loaded entities.
    /// </summary>
    /// <returns>The specification instance for method chaining.</returns>
    /// <remarks>
    /// Use this method when:
    /// - You need to update entities after loading them
    /// - You want EF Core to track changes automatically
    /// - You're working with a Unit of Work pattern that requires tracking
    ///
    /// Note: Tracking has performance overhead. Use AsNoTracking() for read-only queries.
    /// </remarks>
    protected DomainSpecification<T> AsTracking()
    {
        DisableTracking = false;
        UseIdentityResolution = false;
        return this;
    }

    /// <summary>
    /// Disables change tracking for this specification (default behavior).
    /// Improves performance for read-only queries.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    protected DomainSpecification<T> AsNoTracking()
    {
        DisableTracking = true;
        UseIdentityResolution = false;
        return this;
    }

    /// <summary>
    /// Disables change tracking but enables identity resolution.
    /// Useful when you need to avoid duplicate entity instances without tracking.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    /// <remarks>
    /// Use this when loading entities with complex relationships where the same entity
    /// might be referenced multiple times. This ensures all references point to the same instance.
    /// </remarks>
    protected DomainSpecification<T> AsNoTrackingWithIdentityResolution()
    {
        DisableTracking = true;
        UseIdentityResolution = true;
        return this;
    }

    // ===== PROJECTION/SELECTOR =====

    /// <summary>
    /// Applies a projection selector to transform entities to a different type.
    /// The projection is executed at the database level for optimal performance.
    /// Only the columns needed for the projection are fetched from the database.
    /// </summary>
    /// <typeparam name="TResult">The type to project entities to. Can be a DTO, anonymous type, or any class.</typeparam>
    /// <param name="selector">
    /// An expression that defines how to transform each entity to the result type.
    /// Navigation properties can be accessed in the selector expression.
    /// </param>
    /// <returns>The specification instance for method chaining.</returns>
    /// <example>
    /// <code>
    /// public class ProductListSpecification : DomainSpecification&lt;Product&gt;
    /// {
    ///     public ProductListSpecification()
    ///     {
    ///         ApplySelector&lt;ProductListDto&gt;(p => new ProductListDto
    ///         {
    ///             Id = p.Id,
    ///             Name = p.Name,
    ///             CategoryName = p.Category.Name,
    ///             Price = p.Price
    ///         });
    ///
    ///         AddOrderBy(p => p.Name);
    ///         ApplyPagingByIndex(0, 20);
    ///     }
    /// }
    /// </code>
    /// </example>
    /// <remarks>
    /// When a selector is applied:
    /// - The query returns projected results instead of full entities
    /// - Include expressions are still applied but may be redundant if all needed data is in the selector
    /// - Change tracking is automatically disabled for projected queries
    /// - The projection is translated to SQL SELECT, minimizing data transfer
    /// </remarks>
    protected DomainSpecification<T> ApplySelector<TResult>(Expression<Func<T, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);

        Selector = selector;
        SelectorResultType = typeof(TResult);
        DisableTracking = true; // Projections are always read-only
        return this;
    }

    // ===== QUERY FILTER CONTROL =====

    /// <summary>
    /// Configures this specification to ignore every global query filter: the soft delete filter and all of the
    /// application's own filters (for example tenant filters). Use <see cref="ApplyIgnoreSoftDeleteFilter"/> when you
    /// only need soft-deleted rows and the other filters must stay active.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// // Every row, across tenants, including soft-deleted ones
    /// ApplyIgnoreQueryFilters();
    /// </code>
    /// </example>
    protected DomainSpecification<T> ApplyIgnoreQueryFilters()
    {
        IgnoreQueryFilters = true;
        return this;
    }

    /// <summary>
    /// Configures this specification to include soft-deleted entities by ignoring only the
    /// <see cref="FS.EntityFramework.Library.Common.SoftDeleteQueryFilter.Name"/> query filter. Every other query filter
    /// (for example a tenant filter) stays active.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// // Soft-deleted rows of the current tenant
    /// ApplyIgnoreSoftDeleteFilter();
    /// </code>
    /// </example>
    protected DomainSpecification<T> ApplyIgnoreSoftDeleteFilter()
    {
        IgnoreSoftDeleteFilter = true;
        return this;
    }

    // ===== SPLIT QUERY =====

    /// <summary>
    /// Configures this specification to use split queries for complex includes.
    /// Prevents cartesian explosion when loading multiple collections.
    /// </summary>
    /// <remarks>
    /// Applies to relational providers only; other providers ignore it. Since EF Core 11 a split query throws
    /// <c>DbQueryConcurrencyException</c> when the data changes between its SQL queries (earlier versions silently
    /// returned incomplete related collections). The library does not catch it: retry the operation, use a single
    /// query, or run it in a serializable/snapshot transaction.
    /// </remarks>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// // Use split query when including multiple collections
    /// AddInclude(order => order.OrderItems)
    ///     .AddInclude(order => order.Payments)
    ///     .EnableSplitQuery();
    /// </code>
    /// </example>
    protected DomainSpecification<T> EnableSplitQuery()
    {
        AsSplitQuery = true;
        return this;
    }

    // ===== DISTINCT =====

    /// <summary>
    /// Configures this specification to return only distinct results.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    protected DomainSpecification<T> ApplyDistinct()
    {
        IsDistinct = true;
        return this;
    }

    // ===== GROUPING =====

    /// <summary>
    /// Applies a grouping expression to the specification for aggregation scenarios.
    /// </summary>
    /// <param name="groupExpression">Expression defining the property to group by</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// ApplyGroupBy(product => product.CategoryId);
    /// </code>
    /// </example>
    protected DomainSpecification<T> ApplyGroupBy(Expression<Func<T, object>> groupExpression)
    {
        ArgumentNullException.ThrowIfNull(groupExpression);

        GroupBy = groupExpression;
        return this;
    }

    // ===== SEARCH =====

    /// <summary>
    /// Configures text-based search across specified properties.
    /// The search is case-insensitive and uses Contains logic.
    /// </summary>
    /// <param name="searchTerm">The term to search for</param>
    /// <param name="searchProperties">Properties to search in</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// ApplySearch("laptop",
    ///     p => p.Name,
    ///     p => p.Description,
    ///     p => p.Brand);
    /// </code>
    /// </example>
    protected DomainSpecification<T> ApplySearch(string searchTerm, params Expression<Func<T, object>>[] searchProperties)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
            return this;

        if (searchProperties == null || searchProperties.Length == 0)
            throw new ArgumentException("At least one search property must be specified", nameof(searchProperties));

        SearchTerm = searchTerm;
        SearchProperties = searchProperties.ToList().AsReadOnly();
        return this;
    }

    // ===== DYNAMIC CRITERIA =====

    /// <summary>
    /// Adds an additional filter criteria to the specification.
    /// Multiple criteria are combined with AND logic alongside the main ToExpression() predicate.
    /// </summary>
    /// <param name="criteria">The filter expression to add</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// public class ProductSearchSpecification : DomainSpecification&lt;Product&gt;
    /// {
    ///     public ProductSearchSpecification(string? category, decimal? minPrice, bool? isActive)
    ///     {
    ///         AddCriteriaIf(!string.IsNullOrEmpty(category), p => p.Category.Name == category!);
    ///         AddCriteriaIf(minPrice.HasValue, p => p.Price >= minPrice!.Value);
    ///         AddCriteriaIf(isActive.HasValue, p => p.IsActive == isActive!.Value);
    ///     }
    /// }
    /// </code>
    /// </example>
    protected DomainSpecification<T> AddCriteria(Expression<Func<T, bool>> criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);

        _additionalCriteria.Add(criteria);
        Volatile.Write(ref _compiledAdditionalCriteria, null);
        return this;
    }

    /// <summary>
    /// Adds an additional filter criteria only if the condition is true.
    /// This is ideal for building dynamic queries with optional filters.
    /// </summary>
    /// <param name="condition">Whether to add the criteria</param>
    /// <param name="criteria">The filter expression to add</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// AddCriteriaIf(minPrice > 0, p => p.Price >= minPrice);
    /// AddCriteriaIf(!string.IsNullOrEmpty(searchTerm), p => p.Name.Contains(searchTerm!));
    /// AddCriteriaIf(categoryId.HasValue, p => p.CategoryId == categoryId!.Value);
    /// </code>
    /// </example>
    protected DomainSpecification<T> AddCriteriaIf(bool condition, Expression<Func<T, bool>> criteria)
    {
        if (condition)
        {
            ArgumentNullException.ThrowIfNull(criteria);
            _additionalCriteria.Add(criteria);
            Volatile.Write(ref _compiledAdditionalCriteria, null);
        }

        return this;
    }

    /// <summary>
    /// Clears all additional criteria.
    /// The main ToExpression() predicate is not affected.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    protected DomainSpecification<T> ClearCriteria()
    {
        _additionalCriteria.Clear();
        Volatile.Write(ref _compiledAdditionalCriteria, null);
        return this;
    }

    // ===== CLEAR METHODS =====

    /// <summary>
    /// Clears all include expressions (expression-based, string-based, and advanced).
    /// Useful when overriding includes in a derived specification.
    /// </summary>
    /// <returns>The specification instance for method chaining</returns>
    protected DomainSpecification<T> ClearIncludes()
    {
        _includes.Clear();
        _includeExpressions.Clear();
        _includeStrings.Clear();
        return this;
    }

    // ===== DEBUGGING =====

    /// <summary>
    /// Adds a tag to the query for debugging and logging purposes.
    /// The tag appears in the generated SQL and can help identify queries in logs.
    /// </summary>
    /// <param name="tag">The tag to add to the query</param>
    /// <returns>The specification instance for method chaining</returns>
    /// <example>
    /// <code>
    /// TagWith("GetActiveProductsForHomePage");
    /// </code>
    /// </example>
    protected DomainSpecification<T> TagWith(string tag)
    {
        if (!string.IsNullOrWhiteSpace(tag))
            QueryTag = tag;
        return this;
    }

    /// <summary>
    /// Combines this specification with another using logical AND
    /// </summary>
    /// <param name="other">The other specification</param>
    /// <returns>A new specification representing the AND combination</returns>
    /// <remarks>
    /// Combination rule for <c>And</c>, <c>Or</c> and <c>Not</c>: the result is a filter. Its predicate is each
    /// operand's <c>ToExpression()</c> combined with that operand's <c>AdditionalCriteria</c>. Query settings combine so
    /// that the result can see every row and load every navigation either operand needs:
    /// <c>IgnoreQueryFilters</c>, <c>IgnoreSoftDeleteFilter</c>, <c>AsSplitQuery</c> and <c>UseIdentityResolution</c>
    /// are set when any operand sets them; the result is tracked when any operand is tracked (<c>DisableTracking</c>
    /// only when all operands disable it); includes (expressions, include chains and strings) are the union of the
    /// operands' in operand order. <c>Not</c> keeps its operand's settings. Ordering, paging, limit, selector,
    /// distinct, grouping, search and query tag are not carried over: set them on the specification you query with.
    /// </remarks>
    public ISpecification<T> And(ISpecification<T> other)
    {
        return new AndSpecification<T>(this, other);
    }

    /// <summary>
    /// Combines this specification with another using logical OR
    /// </summary>
    /// <param name="other">The other specification</param>
    /// <returns>A new specification representing the OR combination</returns>
    /// <remarks>
    /// Combination rule for <c>And</c>, <c>Or</c> and <c>Not</c>: the result is a filter. Its predicate is each
    /// operand's <c>ToExpression()</c> combined with that operand's <c>AdditionalCriteria</c>. Query settings combine so
    /// that the result can see every row and load every navigation either operand needs:
    /// <c>IgnoreQueryFilters</c>, <c>IgnoreSoftDeleteFilter</c>, <c>AsSplitQuery</c> and <c>UseIdentityResolution</c>
    /// are set when any operand sets them; the result is tracked when any operand is tracked (<c>DisableTracking</c>
    /// only when all operands disable it); includes (expressions, include chains and strings) are the union of the
    /// operands' in operand order. <c>Not</c> keeps its operand's settings. Ordering, paging, limit, selector,
    /// distinct, grouping, search and query tag are not carried over: set them on the specification you query with.
    /// </remarks>
    public ISpecification<T> Or(ISpecification<T> other)
    {
        return new OrSpecification<T>(this, other);
    }

    /// <summary>
    /// Creates the logical negation of this specification
    /// </summary>
    /// <returns>A new specification representing the NOT of this specification</returns>
    /// <remarks>
    /// Combination rule for <c>And</c>, <c>Or</c> and <c>Not</c>: the result is a filter. Its predicate is each
    /// operand's <c>ToExpression()</c> combined with that operand's <c>AdditionalCriteria</c>. Query settings combine so
    /// that the result can see every row and load every navigation either operand needs:
    /// <c>IgnoreQueryFilters</c>, <c>IgnoreSoftDeleteFilter</c>, <c>AsSplitQuery</c> and <c>UseIdentityResolution</c>
    /// are set when any operand sets them; the result is tracked when any operand is tracked (<c>DisableTracking</c>
    /// only when all operands disable it); includes (expressions, include chains and strings) are the union of the
    /// operands' in operand order. <c>Not</c> keeps its operand's settings. Ordering, paging, limit, selector,
    /// distinct, grouping, search and query tag are not carried over: set them on the specification you query with.
    /// </remarks>
    public ISpecification<T> Not()
    {
        return new NotSpecification<T>(this);
    }

    /// <summary>
    /// Copies the query settings of the operands of a composite specification (see the combination rule on
    /// <see cref="And"/>).
    /// </summary>
    /// <param name="operands">The operands, in order.</param>
    internal void CombineQuerySettings(params ISpecification<T>[] operands)
    {
        IgnoreQueryFilters = operands.Any(o => o.IgnoreQueryFilters);
        IgnoreSoftDeleteFilter = operands.Any(o => o.IgnoreSoftDeleteFilter);
        AsSplitQuery = operands.Any(o => o.AsSplitQuery);
        UseIdentityResolution = operands.Any(o => o.UseIdentityResolution);
        DisableTracking = operands.All(o => o.DisableTracking);

        foreach (var operand in operands)
        {
            _includes.AddRange(operand.Includes);
            _includeExpressions.AddRange(operand.IncludeExpressions);
            foreach (var include in operand.IncludeStrings)
            {
                if (!_includeStrings.Contains(include))
                    _includeStrings.Add(include);
            }
        }
    }

    /// <summary>
    /// Implicitly converts a specification to a predicate function
    /// </summary>
    /// <param name="specification">The specification to convert</param>
    /// <returns>A predicate function</returns>
    public static implicit operator Func<T, bool>(DomainSpecification<T> specification)
    {
        return specification.IsSatisfiedBy;
    }
}

/// <summary>
/// Interface for building include chains with ThenInclude support
/// </summary>
/// <typeparam name="T">The entity type</typeparam>
/// <typeparam name="TProperty">The included property type</typeparam>
public interface IIncludeBuilder<T, TProperty>
    where TProperty : class
{
    /// <summary>
    /// Adds a ThenInclude for a reference navigation property
    /// </summary>
    /// <typeparam name="TNextProperty">The type of the nested property</typeparam>
    /// <param name="navigationExpression">Expression pointing to the nested navigation property</param>
    /// <returns>An include builder for further chaining</returns>
    IIncludeBuilder<T, TNextProperty> ThenInclude<TNextProperty>(
        Expression<Func<TProperty, TNextProperty>> navigationExpression)
        where TNextProperty : class;

    /// <summary>
    /// Adds a ThenInclude for a collection navigation property
    /// </summary>
    /// <typeparam name="TNextProperty">The type of the items in the collection</typeparam>
    /// <param name="navigationExpression">Expression pointing to the collection navigation property</param>
    /// <returns>An include builder for further chaining</returns>
    IIncludeBuilder<T, TNextProperty> ThenIncludeCollection<TNextProperty>(
        Expression<Func<TProperty, IEnumerable<TNextProperty>>> navigationExpression)
        where TNextProperty : class;
}

/// <summary>
/// Implementation of include builder for ThenInclude chaining
/// </summary>
internal class IncludeBuilder<T, TProperty> : IIncludeBuilder<T, TProperty>
    where TProperty : class
{
    private readonly DomainSpecification<T> _specification;
    private readonly IncludeExpressionInfo _currentInclude;

    public IncludeBuilder(DomainSpecification<T> specification, IncludeExpressionInfo currentInclude)
    {
        _specification = specification;
        _currentInclude = currentInclude;
    }

    public IIncludeBuilder<T, TNextProperty> ThenInclude<TNextProperty>(
        Expression<Func<TProperty, TNextProperty>> navigationExpression)
        where TNextProperty : class
    {
        ArgumentNullException.ThrowIfNull(navigationExpression);

        var info = new IncludeExpressionInfo(
            navigationExpression,
            typeof(TProperty),
            typeof(TNextProperty),
            _currentInclude,
            false);

        _specification.AddIncludeExpressionInfo(info);

        return new IncludeBuilder<T, TNextProperty>(_specification, info);
    }

    public IIncludeBuilder<T, TNextProperty> ThenIncludeCollection<TNextProperty>(
        Expression<Func<TProperty, IEnumerable<TNextProperty>>> navigationExpression)
        where TNextProperty : class
    {
        ArgumentNullException.ThrowIfNull(navigationExpression);

        var info = new IncludeExpressionInfo(
            navigationExpression,
            typeof(TProperty),
            typeof(TNextProperty),
            _currentInclude,
            true);

        _specification.AddIncludeExpressionInfo(info);

        return new IncludeBuilder<T, TNextProperty>(_specification, info);
    }
}

/// <summary>
/// Helpers shared by the composite specifications.
/// </summary>
internal static class CompositeSpecification
{
    /// <summary>
    /// Returns the full predicate of <paramref name="specification"/>: <c>ToExpression()</c> and every
    /// <c>AdditionalCriteria</c>, as one lambda.
    /// </summary>
    public static Expression<Func<T, bool>> Predicate<T>(ISpecification<T> specification)
    {
        var expression = specification.ToExpression();
        if (specification.AdditionalCriteria.Count == 0)
            return expression;

        var parameter = expression.Parameters[0];
        var body = expression.Body;
        foreach (var criteria in specification.AdditionalCriteria)
            body = Expression.AndAlso(body, Rebind(criteria, parameter));

        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    /// <summary>
    /// Returns the body of <paramref name="lambda"/> with its parameter replaced by <paramref name="parameter"/>.
    /// </summary>
    public static Expression Rebind<T>(Expression<Func<T, bool>> lambda, ParameterExpression parameter) =>
        new ParameterReplacer(lambda.Parameters[0], parameter).Visit(lambda.Body);

    /// <summary>
    /// Evaluates the full predicate of <paramref name="specification"/> in memory.
    /// </summary>
    public static bool IsSatisfied<T>(ISpecification<T> specification, T candidate) =>
        specification is DomainSpecification<T> domainSpecification
            ? domainSpecification.IsSatisfiedByWithAdditionalCriteria(candidate)
            : specification.IsSatisfiedBy(candidate)
                && specification.AdditionalCriteria.All(criteria => criteria.Compile()(candidate));

    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}

/// <summary>
/// Internal specification implementing logical AND operation
/// </summary>
/// <typeparam name="T">The type this specification applies to</typeparam>
internal class AndSpecification<T> : DomainSpecification<T>
{
    private readonly ISpecification<T> _left;
    private readonly ISpecification<T> _right;

    public AndSpecification(ISpecification<T> left, ISpecification<T> right)
    {
        _left = left;
        _right = right;
        CombineQuerySettings(left, right);
    }

    public override bool IsSatisfiedBy(T candidate) =>
        CompositeSpecification.IsSatisfied(_left, candidate) && CompositeSpecification.IsSatisfied(_right, candidate);

    public override Expression<Func<T, bool>> ToExpression()
    {
        var param = Expression.Parameter(typeof(T));
        var body = Expression.AndAlso(
            CompositeSpecification.Rebind(CompositeSpecification.Predicate(_left), param),
            CompositeSpecification.Rebind(CompositeSpecification.Predicate(_right), param));
        return Expression.Lambda<Func<T, bool>>(body, param);
    }
}

/// <summary>
/// Internal specification implementing logical OR operation
/// </summary>
/// <typeparam name="T">The type this specification applies to</typeparam>
internal class OrSpecification<T> : DomainSpecification<T>
{
    private readonly ISpecification<T> _left;
    private readonly ISpecification<T> _right;

    public OrSpecification(ISpecification<T> left, ISpecification<T> right)
    {
        _left = left;
        _right = right;
        CombineQuerySettings(left, right);
    }

    public override bool IsSatisfiedBy(T candidate) =>
        CompositeSpecification.IsSatisfied(_left, candidate) || CompositeSpecification.IsSatisfied(_right, candidate);

    public override Expression<Func<T, bool>> ToExpression()
    {
        var param = Expression.Parameter(typeof(T));
        var body = Expression.OrElse(
            CompositeSpecification.Rebind(CompositeSpecification.Predicate(_left), param),
            CompositeSpecification.Rebind(CompositeSpecification.Predicate(_right), param));
        return Expression.Lambda<Func<T, bool>>(body, param);
    }
}

/// <summary>
/// Internal specification implementing logical NOT operation
/// </summary>
/// <typeparam name="T">The type this specification applies to</typeparam>
internal class NotSpecification<T> : DomainSpecification<T>
{
    private readonly ISpecification<T> _specification;

    public NotSpecification(ISpecification<T> specification)
    {
        _specification = specification;
        CombineQuerySettings(specification);
    }

    public override bool IsSatisfiedBy(T candidate) => !CompositeSpecification.IsSatisfied(_specification, candidate);

    public override Expression<Func<T, bool>> ToExpression()
    {
        var expr = CompositeSpecification.Predicate(_specification);
        return Expression.Lambda<Func<T, bool>>(Expression.Not(expr.Body), expr.Parameters[0]);
    }
}
