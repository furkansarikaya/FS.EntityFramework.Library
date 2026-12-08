using System.Linq.Expressions;

namespace FS.EntityFramework.Library.Specifications;

/// <summary>
/// Base class for simple specifications that describe a query for <see cref="Interfaces.IRepository{TEntity, TKey}"/>:
/// one criteria expression, includes, a single sort key, an optional grouping key and skip/take paging.
/// </summary>
/// <typeparam name="T">The entity type the specification queries.</typeparam>
/// <remarks>
/// Derive from it and call the protected <c>Add*</c>/<c>Apply*</c> methods in the constructor. For multiple criteria,
/// multi-column ordering, projections, split queries and the soft delete bypass, use
/// <see cref="Domain.DomainSpecification{T}"/> with <see cref="Domain.IDomainRepository{TAggregate, TKey}"/> instead.
/// <see cref="ApplyPaging"/> takes a row offset (<c>skip</c>), not a page number.
/// </remarks>
/// <seealso cref="Domain.DomainSpecification{T}"/>
public class BaseSpecification<T>
{
    /// <summary>The filter set by <see cref="AddCriteria"/>, or <see langword="null"/> for no filter.</summary>
    public Expression<Func<T, bool>>? Criteria { get; private set; }
    /// <summary>The navigation includes added by <see cref="AddInclude(Expression{Func{T, object}})"/>, applied in order.</summary>
    public List<Expression<Func<T, object>>> Includes { get; } = [];
    /// <summary>The string includes added by <see cref="AddInclude(string)"/> (for example <c>"Orders.Items"</c>), applied in order.</summary>
    public List<string> IncludeStrings { get; } = [];
    /// <summary>The ascending sort key set by <see cref="ApplyOrderBy"/>; <see langword="null"/> when none or when a descending key is set.</summary>
    public Expression<Func<T, object>>? OrderBy { get; private set; }
    /// <summary>The descending sort key set by <see cref="ApplyOrderByDescending"/>; <see langword="null"/> when none or when an ascending key is set.</summary>
    public Expression<Func<T, object>>? OrderByDescending { get; private set; }
    /// <summary>
    /// The grouping key set by <see cref="ApplyGroupBy"/>. The repository returns a flat list ordered by this key
    /// (EF Core cannot translate a flattening <c>GroupBy</c>), so it clusters rows rather than aggregating them.
    /// </summary>
    public Expression<Func<T, object>>? GroupBy { get; private set; }

    /// <summary>The maximum number of rows to return; used only when <see cref="IsPagingEnabled"/> is <see langword="true"/>.</summary>
    public int Take { get; private set; }
    /// <summary>The number of rows to skip before the first result; used only when <see cref="IsPagingEnabled"/> is <see langword="true"/>.</summary>
    public int Skip { get; private set; }
    /// <summary><see langword="true"/> after <see cref="ApplyPaging"/> was called; the repository then applies <see cref="Skip"/> and <see cref="Take"/>.</summary>
    public bool IsPagingEnabled { get; private set; } = false;

    /// <summary>
    /// Sets the filter of the specification. A second call replaces the first; combine conditions with <c>&amp;&amp;</c>
    /// in one expression.
    /// </summary>
    /// <param name="criteria">The criteria expression to add</param>
    protected void AddCriteria(Expression<Func<T, bool>> criteria)
    {
        Criteria = criteria;
    }

    /// <summary>
    /// Adds an include expression for loading related data
    /// </summary>
    /// <param name="includeExpression">The include expression to add</param>
    protected void AddInclude(Expression<Func<T, object>> includeExpression)
    {
        Includes.Add(includeExpression);
    }

    /// <summary>
    /// Adds an include string for loading related data
    /// </summary>
    /// <param name="includeString">The include string to add</param>
    protected void AddInclude(string includeString)
    {
        IncludeStrings.Add(includeString);
    }

    /// <summary>
    /// Applies pagination to the specification
    /// </summary>
    /// <param name="skip">The number of items to skip</param>
    /// <param name="take">The number of items to take</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="skip"/> is negative or <paramref name="take"/> is not positive.</exception>
    protected void ApplyPaging(int skip, int take)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
        Skip = skip;
        Take = take;
        IsPagingEnabled = true;
    }

    /// <summary>
    /// Applies ascending ordering to the specification
    /// </summary>
    /// <param name="orderByExpression">The ordering expression</param>
    /// <remarks>
    /// A specification has a single sort key: this replaces a key set by <see cref="ApplyOrderByDescending"/> (the last
    /// call wins). Use <c>DomainSpecification&lt;T&gt;</c> for multi-column ordering.
    /// </remarks>
    protected void ApplyOrderBy(Expression<Func<T, object>> orderByExpression)
    {
        // A specification has a single sort key: the last call wins and the descending key is cleared (both used to be
        // kept, and the query silently sorted by the descending one)
        OrderBy = orderByExpression;
        OrderByDescending = null;
    }

    /// <summary>
    /// Applies descending ordering to the specification
    /// </summary>
    /// <param name="orderByDescendingExpression">The ordering expression</param>
    /// <remarks>
    /// A specification has a single sort key: this replaces a key set by <see cref="ApplyOrderBy"/> (the last call
    /// wins). Use <c>DomainSpecification&lt;T&gt;</c> for multi-column ordering.
    /// </remarks>
    protected void ApplyOrderByDescending(Expression<Func<T, object>> orderByDescendingExpression)
    {
        OrderByDescending = orderByDescendingExpression;
        OrderBy = null;
    }

    /// <summary>
    /// Applies grouping to the specification
    /// </summary>
    /// <param name="groupByExpression">The grouping expression</param>
    protected void ApplyGroupBy(Expression<Func<T, object>> groupByExpression)
    {
        GroupBy = groupByExpression;
    }
}