using System.Linq.Expressions;
using System.Reflection;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Paging;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Extension methods for IQueryable to provide common query operations
/// </summary>
public static class QueryableExtensions
{
    /// <summary>
    /// Applies a specification predicate to the query
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply the predicate to</param>
    /// <param name="predicate">The predicate to apply</param>
    /// <returns>The query with the predicate applied</returns>
    public static IQueryable<T> ApplySpecification<T>(this IQueryable<T> query, Expression<Func<T, bool>>? predicate)
    {
        if (predicate != null)
            query = query.Where(predicate);

        return query;
    }

    /// <summary>
    /// Applies an include string to the query for loading related data
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply the include to</param>
    /// <param name="includeString">The include string (e.g., "Orders.OrderItems")</param>
    /// <returns>The query with the include applied</returns>
    public static IQueryable<T> ApplyInclude<T>(this IQueryable<T> query, string? includeString) where T : class
    {
        if (!string.IsNullOrWhiteSpace(includeString))
            query = query.Include(includeString);

        return query;
    }

    /// <summary>
    /// Applies include expressions to the query for loading related data
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply the includes to</param>
    /// <param name="includes">The list of include expressions</param>
    /// <returns>The query with the includes applied</returns>
    public static IQueryable<T> ApplyInclude<T>(this IQueryable<T> query, List<Expression<Func<T, object>>>? includes) where T : class
    {
        if (includes != null)
            query = includes.Aggregate(query, (current, include) => current.Include(include));

        return query;
    }

    /// <summary>
    /// Applies ordering to the query
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply ordering to</param>
    /// <param name="orderBy">The ordering function</param>
    /// <returns>The query with ordering applied</returns>
    public static IQueryable<T> ApplyOrder<T>(this IQueryable<T> query,
        Func<IQueryable<T>, IOrderedQueryable<T>>? orderBy)
    {
        if (orderBy != null)
            query = orderBy(query);

        return query;
    }

    /// <summary>
    /// Applies pagination to the query (skip and take).
    /// </summary>
    /// <remarks>
    /// <b>The page index is one-based here</b>: the first page is 1 (0 would give a negative offset). This differs from <c>ToPaginate</c>/<c>ToPaginateAsync</c>, the repositories'
    /// <c>GetPaged*</c> methods and specification paging, which are all zero-based.
    /// </remarks>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply pagination to</param>
    /// <param name="pageIndex">The one-based page index (the first page is 1).</param>
    /// <param name="pageSize">The number of items per page</param>
    /// <returns>The query with pagination applied</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageIndex"/> is less than 1, <paramref name="pageSize"/> is not positive, or the offset of the
    /// page does not fit in an <see cref="int"/>.
    /// </exception>
    public static IQueryable<T> ApplyPaging<T>(this IQueryable<T> query, int pageIndex, int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageIndex, 1);
        return query.Skip(IQueryablePaginateExtensions.Skip(pageIndex - 1, pageSize, 0, nameof(pageIndex), nameof(pageSize)))
            .Take(pageSize);
    }

    /// <summary>
    /// Applies dynamic filtering to the query based on the filter model.
    /// Handles SearchTerm, Filters (AND), and FilterGroups (OR/AND groups).
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply filtering to</param>
    /// <param name="filter">The filter model containing search terms, criteria, and groups</param>
    /// <returns>The query with filtering applied</returns>
    /// <remarks>
    /// Uses <see cref="FilterOptions.Default"/>: only the entity's own properties can be filtered (nested paths match
    /// nothing). Use the overload with <see cref="FilterOptions"/> to allow nested paths.
    /// </remarks>
    public static IQueryable<T> ApplyFilter<T>(this IQueryable<T> query, FilterModel filter) =>
        query.ApplyFilter(filter, null);

    /// <summary>
    /// Applies dynamic filtering to the query under a field-path policy.
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply filtering to</param>
    /// <param name="filter">The filter model containing search terms, criteria, and groups</param>
    /// <param name="options">
    /// The field-path policy (see <see cref="FilterOptions"/>); <see langword="null"/> means <see cref="FilterOptions.Default"/>.
    /// Nested paths are checked against the EF Core model of the query.
    /// </param>
    /// <returns>The query with filtering applied</returns>
    /// <remarks>A rejected or unknown field never throws: its condition matches nothing.</remarks>
    public static IQueryable<T> ApplyFilter<T>(this IQueryable<T> query, FilterModel filter, FilterOptions? options)
    {
        if (filter == null)
            return query;

        // Build a filter when search terms, filters, or filter groups are present.
        if (string.IsNullOrEmpty(filter.SearchTerm) && filter.Filters.Count == 0 && filter.FilterGroups.Count == 0)
            return query;
        var model = FilterPathResolver.FindModel(query);
        if (FilterPathResolver.IsClosed(query, model))
        {
            // validate the request limits as for any other query, then match nothing
            FilterExpressionBuilder.BuildFilterExpression<T>(filter, options, model);
            return query.Where(_ => false);
        }

        var filterExpression = FilterExpressionBuilder.BuildFilterExpression<T>(filter, options, model,
            FilterPathResolver.FindProjectionMembers(query, model));
        query = query.Where(filterExpression);

        return query;
    }

    /// <summary>
    /// Applies dynamic sorting to the query based on <see cref="FilterModel.Sorts"/>.
    /// Sort items are applied in order: the first becomes <c>OrderBy</c>,
    /// subsequent items become <c>ThenBy</c>.
    /// Invalid, disallowed or unknown field names are silently skipped for safety.
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply sorting to</param>
    /// <param name="filter">The filter model containing sort criteria</param>
    /// <returns>The query with sorting applied, or the original query if no valid sorts exist</returns>
    /// <remarks>
    /// Uses <see cref="FilterOptions.Default"/>: only the entity's own properties can be sorted by (nested paths are
    /// skipped). Use the overload with <see cref="FilterOptions"/> to allow nested paths.
    /// </remarks>
    public static IQueryable<T> ApplySort<T>(this IQueryable<T> query, FilterModel? filter) =>
        query.ApplySort(filter, null);

    /// <summary>
    /// Applies dynamic sorting to the query based on <see cref="FilterModel.Sorts"/> under a field-path policy.
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="query">The query to apply sorting to</param>
    /// <param name="filter">The filter model containing sort criteria</param>
    /// <param name="options">
    /// The field-path policy (see <see cref="FilterOptions"/>); <see langword="null"/> means <see cref="FilterOptions.Default"/>.
    /// </param>
    /// <returns>The query with sorting applied, or the original query if no valid sorts exist</returns>
    /// <remarks>A rejected or unknown field never throws: that sort item is skipped.</remarks>
    public static IQueryable<T> ApplySort<T>(this IQueryable<T> query, FilterModel? filter, FilterOptions? options)
    {
        if (filter?.Sorts == null || filter.Sorts.Count == 0)
            return query;

        options ??= FilterOptions.Default;
        if (options.MaxSortItems is int maxSortItems && filter.Sorts.Count > maxSortItems)
            throw new ArgumentException("The filter contains more sort items than the configured limit.", nameof(filter));

        var model = FilterPathResolver.FindModel(query);
        if (FilterPathResolver.IsClosed(query, model))
            return query;

        var projectionMembers = FilterPathResolver.FindProjectionMembers(query, model);

        IOrderedQueryable<T>? orderedQuery = null;

        foreach (var sort in filter.Sorts)
        {
            if (string.IsNullOrWhiteSpace(sort.Field))
                continue;

            // Build: x => x.Property (a dotted path walks mapped reference navigations when FilterOptions allows it)
            var parameter = Expression.Parameter(typeof(T), "x");
            var propertyAccess = FilterPathResolver.Resolve(parameter, sort.Field, options, model, projectionMembers, forSort: true);

            if (propertyAccess == null)
                continue;

            var keySelector = Expression.Lambda(propertyAccess, parameter);

            // Select the appropriate Queryable method
            var methodName = orderedQuery == null
                ? (sort.Direction == SortDirection.Descending ? "OrderByDescending" : "OrderBy")
                : (sort.Direction == SortDirection.Descending ? "ThenByDescending" : "ThenBy");

            var method = typeof(Queryable).GetMethods()
                .First(m => m.Name == methodName && m.GetParameters().Length == 2)
                .MakeGenericMethod(typeof(T), propertyAccess.Type);

            orderedQuery = (IOrderedQueryable<T>)method.Invoke(null, [orderedQuery ?? (object)query, keySelector])!;
        }

        return orderedQuery ?? query;
    }
}
