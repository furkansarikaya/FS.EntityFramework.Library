using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace FS.EntityFramework.Library.Infrastructure;

/// <summary>
/// Turns an <see cref="ISpecification{T}"/> (usually a <see cref="DomainSpecification{T}"/>) into a query: query
/// filter settings, tag, split query, criteria, additional criteria, search, includes (also filtered and
/// <c>ThenInclude</c> chains), distinct, grouping and ordering, paging or limit. Shared by <c>DomainRepository</c> and
/// <c>BaseRepository</c>, so a specification means the same in both.
/// </summary>
/// <typeparam name="T">The entity type.</typeparam>
internal static class SpecificationQuery<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] T> where T : class
{
    private static readonly MethodInfo StringContainsMethod = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;
    private static readonly MethodInfo StringToLowerMethod = typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!;
    private static readonly ConditionalWeakTable<Type, ToStringMethodCache> ToStringMethods = new();

    private sealed class ToStringMethodCache(MethodInfo? method)
    {
        public MethodInfo? Method { get; } = method;
    }

    /// <summary>The complete query: everything the specification configures.</summary>
    /// <param name="source">The entity set.</param>
    /// <param name="specification">The specification.</param>
    /// <param name="ordering">Apply grouping and ordering.</param>
    /// <param name="paging">Apply paging or the limit.</param>
    internal static IQueryable<T> Build(IQueryable<T> source, ISpecification<T> specification, bool ordering = true, bool paging = true)
    {
        ArgumentNullException.ThrowIfNull(specification);
        var query = source;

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
            query = query.TagWith(specification.QueryTag);

        // 3. Apply split query setting (must be before includes); reflection keeps non-relational providers working
        if (specification.AsSplitQuery)
            query = ApplySplitQueryIfAvailable(query);

        // 4. Criteria, additional criteria and search
        query = ApplyCriteria(query, specification);

        // 5. Expression-based includes, advanced includes with ThenInclude support, string-based includes
        foreach (var include in specification.Includes)
            query = query.Include(include);
        query = ApplyAdvancedIncludes(query, specification);
        foreach (var includeString in specification.IncludeStrings)
            query = query.Include(includeString);

        // 6. Distinct
        if (specification.IsDistinct)
            query = query.Distinct();

        // 7. Grouping (as the primary sort key: EF Core cannot translate GroupBy(...).SelectMany(g => g)) and ordering
        if (ordering)
            query = ApplyOrdering(query, specification);

        // 8. Paging, or the limit without paging
        if (paging)
        {
            if (specification.IsPagingEnabled)
                query = query.Skip(specification.Skip).Take(specification.Take);
            else if (specification.Limit.HasValue)
                query = query.Take(specification.Limit.Value);
        }

        return query;
    }

    /// <summary>
    /// Only what selects rows, for <c>Any</c>/<c>Count</c> and the total of a paged query: query filter settings,
    /// criteria, additional criteria, search and (with <paramref name="distinct"/>) distinct.
    /// </summary>
    internal static IQueryable<T> Filter(IQueryable<T> source, ISpecification<T> specification, bool distinct = false)
    {
        ArgumentNullException.ThrowIfNull(specification);
        var query = ApplyCriteria(ApplyQueryFilterSettings(source, specification), specification);
        return distinct && specification.IsDistinct ? query.Distinct() : query;
    }

    /// <summary>Whether the specification orders, groups, pages or limits the query (keyset paging defines those itself).</summary>
    internal static bool OrdersOrPages(ISpecification<T> specification) =>
        specification.OrderExpressions.Count > 0 || specification.GroupBy != null || specification.IsPagingEnabled ||
        specification.Limit.HasValue;

    private static IQueryable<T> ApplyCriteria(IQueryable<T> query, ISpecification<T> specification)
    {
        query = query.Where(specification.ToExpression());

        foreach (var criteria in specification.AdditionalCriteria)
            query = query.Where(criteria);

        if (!string.IsNullOrWhiteSpace(specification.SearchTerm) &&
            specification.SearchProperties != null &&
            specification.SearchProperties.Any())
        {
            query = ApplySearch(query, specification);
        }

        return query;
    }

    /// <summary>
    /// <c>RelationalQueryableExtensions.AsSplitQuery&lt;T&gt;</c>, or <see langword="null"/> when
    /// Microsoft.EntityFrameworkCore.Relational is not loaded (non-relational provider). Resolved by reflection so
    /// the core package does not depend on the relational package.
    /// </summary>
    private static readonly MethodInfo? AsSplitQueryMethod = FindAsSplitQueryMethod();

    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "AsSplitQuery is instantiated over the entity type, which is already referenced by the repository.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The entity is a reference type, whose generic instantiations share canonical code and need no extra native code.")]
    private static MethodInfo? FindAsSplitQueryMethod()
    {
        var relationalExtensionsType = Type.GetType(
            "Microsoft.EntityFrameworkCore.RelationalQueryableExtensions, Microsoft.EntityFrameworkCore.Relational",
            throwOnError: false);

        return relationalExtensionsType?
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m is { Name: "AsSplitQuery", IsGenericMethodDefinition: true } && m.GetParameters().Length == 1)?
            .MakeGenericMethod(typeof(T));
    }

    /// <summary>
    /// Applies advanced includes with ThenInclude support using reflection.
    /// </summary>
    private static IQueryable<T> ApplyAdvancedIncludes(
        IQueryable<T> query,
        ISpecification<T> specification)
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
    private static IQueryable<T> ApplyIncludeChain(
        IQueryable<T> query,
        IncludeExpressionInfo rootInclude,
        List<IncludeExpressionInfo> allIncludes)
    {
        // Apply the root include
        // Use expression's ReturnType instead of PropertyType:
        // For reference includes: ReturnType = PropertyType (e.g., Customer)
        // For collection includes: ReturnType = IEnumerable<PropertyType> (e.g., IEnumerable<OrderItem>)
        // This ensures the generic type matches the expression's delegate signature
        var genericIncludeMethod = EfIncludeMethods.Include.Value.MakeGenericMethod(typeof(T), rootInclude.Expression.ReturnType);

        var includableQuery = genericIncludeMethod.Invoke(null, [query, rootInclude.Expression]);

        // Find and apply ThenIncludes
        var childIncludes = allIncludes
            .Where(e => e.PreviousInclude == rootInclude)
            .ToList();

        foreach (var childInclude in childIncludes)
        {
            includableQuery = ApplyThenIncludeChain(includableQuery!, rootInclude, childInclude, allIncludes);
        }

        return (IQueryable<T>)includableQuery!;
    }

    /// <summary>
    /// Applies ThenInclude recursively.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "Include/ThenInclude are instantiated over the aggregate and the navigation types named by the caller's own include expressions, which are therefore already referenced.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Navigation types are reference types (or IEnumerable of them), whose generic instantiations share canonical code and need no extra native code.")]
    private static object ApplyThenIncludeChain(
        object includableQuery,
        IncludeExpressionInfo parentInclude,
        IncludeExpressionInfo currentInclude,
        List<IncludeExpressionInfo> allIncludes)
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
            typeof(T),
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
    private static IQueryable<T> ApplyQueryFilterSettings(IQueryable<T> query, ISpecification<T> specification)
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
    private static IQueryable<T> ApplySplitQueryIfAvailable(IQueryable<T> query)
    {
        if (AsSplitQueryMethod == null)
            return query;

        return (IQueryable<T>)AsSplitQueryMethod.Invoke(
            null, BindingFlags.DoNotWrapExceptions, binder: null, [query], culture: null)!;
    }

    /// <summary>
    /// Applies all ordering expressions from the specification to the query.
    /// Handles multiple order expressions correctly (OrderBy → ThenBy chain).
    /// </summary>
    /// <param name="query">The query to apply ordering to</param>
    /// <param name="specification">The specification containing ordering expressions</param>
    /// <returns>The query with ordering applied</returns>
    private static IQueryable<T> ApplyOrdering(
        IQueryable<T> query,
        ISpecification<T> specification)
    {
        IOrderedQueryable<T>? orderedQuery = null;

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
    private static IQueryable<T> ApplySearch(
        IQueryable<T> query,
        ISpecification<T> specification)
    {
        if (string.IsNullOrWhiteSpace(specification.SearchTerm) ||
            specification.SearchProperties == null ||
            !specification.SearchProperties.Any())
        {
            return query;
        }

        // Build a combined OR expression for all search properties
        var parameter = Expression.Parameter(typeof(T), "x");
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
            var searchLambda = Expression.Lambda<Func<T, bool>>(searchExpression, parameter);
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
