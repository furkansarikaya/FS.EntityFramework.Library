using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using FS.EntityFramework.Library.Models;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Enhanced filter expression builder with culture-safe parsing
/// Handles international number and date formats properly
/// </summary>
public static partial class FilterExpressionBuilder
{

    /// <summary>
    /// Maps operator aliases and full names to their canonical lowercase form.
    /// Both short aliases (eq, gte) and full names (equals, greaterthanorequal) resolve to the same canonical string.
    /// </summary>
    private static readonly Dictionary<string, string> OperatorAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // Canonical names (map to themselves)
        ["equals"] = "equals",
        ["notequals"] = "notequals",
        ["contains"] = "contains",
        ["startswith"] = "startswith",
        ["endswith"] = "endswith",
        ["greaterthan"] = "greaterthan",
        ["greaterthanorequal"] = "greaterthanorequal",
        ["lessthan"] = "lessthan",
        ["lessthanorequal"] = "lessthanorequal",
        ["isnull"] = "isnull",
        ["isnotnull"] = "isnotnull",
        ["isempty"] = "isempty",
        ["isnotempty"] = "isnotempty",
        ["in"] = "in",
        ["notin"] = "notin",

        // Short aliases
        ["eq"] = "equals",
        ["neq"] = "notequals",
        ["gt"] = "greaterthan",
        ["gte"] = "greaterthanorequal",
        ["lt"] = "lessthan",
        ["lte"] = "lessthanorequal",
        ["sw"] = "startswith",
        ["ew"] = "endswith"
    };

    /// <summary>
    /// Set of operators that do not require a value parameter.
    /// </summary>
    private static readonly HashSet<string> ValuelessOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "isnull", "isnotnull", "isempty", "isnotempty"
    };

    /// <summary>
    /// Set of operators that work with comma-separated value lists.
    /// </summary>
    private static readonly HashSet<string> SetOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "in", "notin"
    };

    /// <summary>
    /// Builds a LINQ expression predicate from a filter model for dynamic querying
    /// </summary>
    /// <typeparam name="T">The entity type to build the filter for</typeparam>
    /// <param name="filter">The filter model containing search terms and filter criteria</param>
    /// <returns>A compiled expression that can be used in LINQ queries</returns>
    /// <remarks>
    /// Uses <see cref="FilterOptions.Default"/>: only top-level properties of <typeparamref name="T"/> can be filtered.
    /// A field that is invalid or unknown makes its condition <see langword="false"/>.
    /// </remarks>
    public static Expression<Func<T, bool>> BuildFilterExpression<T>(FilterModel filter) =>
        BuildFilterExpression<T>(filter, null, null);

    /// <summary>
    /// Builds a LINQ expression predicate from a filter model under a field-path policy.
    /// </summary>
    /// <typeparam name="T">The entity type to build the filter for</typeparam>
    /// <param name="filter">The filter model containing search terms and filter criteria</param>
    /// <param name="options">
    /// The field-path policy; <see langword="null"/> means <see cref="FilterOptions.Default"/> (top-level properties only).
    /// </param>
    /// <param name="model">
    /// The EF Core model of <typeparamref name="T"/>. Required for nested paths (each segment is checked against it)
    /// and, when given, top-level fields must be mapped scalar properties too. Without a model, top-level fields are
    /// matched against the public properties of <typeparamref name="T"/> and nested paths are rejected.
    /// </param>
    /// <returns>A compiled expression that can be used in LINQ queries</returns>
    /// <remarks>
    /// A field that is invalid, not allowed by <paramref name="options"/> or unknown never throws: its condition is
    /// <see langword="false"/>. An invalid operator throws <see cref="ArgumentException"/>.
    /// <para>
    /// This overload does not see the query, so the rule for queries that contain a projection (a query touching a
    /// property excluded with <c>ExcludeFromFiltering()</c> cannot be filtered) is applied only by
    /// <c>ApplyFilter</c>/<c>ApplySort</c>. When <paramref name="model"/> has excluded properties and
    /// <typeparamref name="T"/> is not mapped in it (a projection type), every condition is <see langword="false"/>.
    /// </para>
    /// </remarks>
    public static Expression<Func<T, bool>> BuildFilterExpression<T>(FilterModel filter, FilterOptions? options, IModel? model) =>
        BuildFilterExpression<T>(filter, options, model, projectionMembers: null);

    /// <summary>
    /// <see cref="BuildFilterExpression{T}(FilterModel, FilterOptions?, IModel?)"/> with the members a projection
    /// assigns (from the query, see <c>FilterPathResolver.FindProjectionMembers</c>).
    /// </summary>
    internal static Expression<Func<T, bool>> BuildFilterExpression<T>(FilterModel filter, FilterOptions? options, IModel? model,
        IReadOnlySet<string>? projectionMembers)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var paths = new PathContext(options ?? FilterOptions.Default, model, projectionMembers);
        var filterItemCount = filter.Filters.Count + filter.FilterGroups.Sum(group => group.Filters.Count);
        if (paths.Options.MaxFilterItems is int maxFilterItems && filterItemCount > maxFilterItems)
            throw new ArgumentException("The filter contains more items than the configured limit.", nameof(filter));

        // Parametre ifadesi oluştur (x => ...)
        var parameter = Expression.Parameter(typeof(T), "x");

        // An unmapped element type with no known projection in a model that excludes properties: the source of its
        // fields is unknown, so nothing may be filtered (fail-closed)
        if (projectionMembers == null && model != null && model.FindEntityType(typeof(T)) == null &&
            FilterPathResolver.HasExclusions(model) &&
            (!string.IsNullOrEmpty(filter.SearchTerm) || filter.Filters.Count > 0 || filter.FilterGroups.Count > 0))
            return Expression.Lambda<Func<T, bool>>(Expression.Constant(false), parameter);

        // Başlangıç olarak "true" ifadesini kullan
        Expression body = Expression.Constant(true);
        var hasFilter = false;

        // SearchTerm kontrolü
        if (!string.IsNullOrEmpty(filter.SearchTerm))
        {
            var searchExpression = BuildSearchTermExpression<T>(parameter, filter.SearchTerm, paths);
            body = searchExpression;
            hasFilter = true;
        }

        // Özel filtreler (AND logic)
        foreach (var filterExpression in filter.Filters.Select(filterItem => BuildFilterItemExpression(parameter, filterItem, paths)))
        {
            if (hasFilter)
            {
                body = Expression.AndAlso(body, filterExpression);
            }
            else
            {
                body = filterExpression;
                hasFilter = true;
            }
        }

        // Filter groups (OR/AND groups combined with AND between them)
        foreach (var group in filter.FilterGroups)
        {
            if (group.Filters.Count == 0) continue;

            var groupExpression = BuildFilterGroupExpression(parameter, group, paths);

            if (hasFilter)
            {
                body = Expression.AndAlso(body, groupExpression);
            }
            else
            {
                body = groupExpression;
                hasFilter = true;
            }
        }

        // Lambda ifadesi oluştur
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    /// <summary>
    /// Builds a search expression: <c>p1.Contains(term) || p2.Contains(term) || ...</c> over the searchable string
    /// properties (see <see cref="FilterOptions.SearchableProperties"/>). With an EF Core model only mapped properties
    /// are searched ([NotMapped], shadow and navigation members never are); every candidate goes through the same
    /// resolver as filter fields, so nothing here throws for untrusted input.
    /// </summary>
    /// <typeparam name="T">The entity type</typeparam>
    /// <param name="parameter">The parameter expression for the entity</param>
    /// <param name="searchTerm">The search term to look for</param>
    /// <param name="paths">The field-path policy and model</param>
    /// <returns>An expression that performs a contains search across string properties</returns>
    private static Expression BuildSearchTermExpression<T>(ParameterExpression parameter, string searchTerm, PathContext paths)
    {
        var candidates = paths.Options.SearchableProperties
                         ?? typeof(T).GetProperties().Where(p => p.PropertyType == typeof(string)).Select(p => p.Name).ToList();
        var stringProperties = candidates
            .Select(name => FilterPathResolver.Resolve(parameter, name, paths.Options, paths.Model, paths.ProjectionMembers, enforceAllowList: false))
            .Where(access => access != null && access.Type == typeof(string))
            .DistinctBy(access => access!.ToString())
            .ToList();

        // Nothing searchable. With an allow-list (SearchableProperties) the search fails closed and matches nothing: a
        // container-wide list that names none of this entity's properties must not turn a search into "everything".
        // Without one (an entity with no string property) the term does not filter, as before.
        // Candidates that exist but were all dropped because they are excluded from filtering also fail closed.
        if (stringProperties.Count == 0)
            return Expression.Constant(paths.Options.SearchableProperties == null &&
                                       !candidates.Any(name => FilterPathResolver.IsExcludedProperty(paths.Model, typeof(T), name)));

        // One parameter for the term, shared by every property
        var searchValue = AsParameter(searchTerm, typeof(string));
        var containsMethod = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;
        Expression? combinedExpression = null;

        foreach (var property in stringProperties)
        {
            // null kontrolü ekle (prop != null && prop.Contains(searchTerm))
            var nullCheck = Expression.NotEqual(property!, Expression.Constant(null, typeof(string)));
            var containsExpression = Expression.Call(property!, containsMethod, searchValue);
            var safeContainsExpression = Expression.AndAlso(nullCheck, containsExpression);

            combinedExpression = combinedExpression == null
                ? safeContainsExpression
                : Expression.OrElse(combinedExpression, safeContainsExpression);
        }

        return combinedExpression ?? Expression.Constant(true);
    }

    /// <summary>
    /// Builds a combined expression for a <see cref="FilterGroup"/> by combining its filters
    /// using the group's <see cref="FilterLogic"/> (AND or OR).
    /// </summary>
    /// <param name="parameter">The parameter expression for the entity</param>
    /// <param name="group">The filter group containing filters and logic operator</param>
    /// <returns>A combined expression for the group</returns>
    /// <param name="paths">The field-path policy and model</param>
    private static Expression BuildFilterGroupExpression(ParameterExpression parameter, FilterGroup group, PathContext paths)
    {
        Expression? combined = null;

        foreach (var filterItem in group.Filters)
        {
            var itemExpression = BuildFilterItemExpression(parameter, filterItem, paths);

            if (combined == null)
            {
                combined = itemExpression;
            }
            else
            {
                combined = group.Logic == FilterLogic.Or
                    ? Expression.OrElse(combined, itemExpression)
                    : Expression.AndAlso(combined, itemExpression);
            }
        }

        return combined ?? Expression.Constant(true);
    }

    /// <summary>
    /// Builds a filter expression for a specific field and value using the specified operator.
    /// Supports operator aliases, value-less operators, and set operators (in/notin).
    /// </summary>
    /// <param name="parameter">The parameter expression for the entity</param>
    /// <param name="filterItem">The filter item containing field, operator, and value</param>
    /// <returns>An expression that applies the specified filter</returns>
    /// <param name="paths">The field-path policy and model</param>
    private static Expression BuildFilterItemExpression(ParameterExpression parameter, FilterItem filterItem, PathContext paths)
    {
        // Resolve operator alias to canonical form
        if (string.IsNullOrWhiteSpace(filterItem.Operator) ||
            !OperatorAliases.TryGetValue(filterItem.Operator, out var canonicalOperator))
        {
            throw new ArgumentException(
                $"Invalid filter operator: '{filterItem.Operator}'. Valid operators: {string.Join(", ", OperatorAliases.Keys)}");
        }

        if (SetOperators.Contains(canonicalOperator) && paths.Options.MaxInValues is int maximumValues &&
            (filterItem.Value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > maximumValues)
            throw new ArgumentException("The set filter contains more values than the configured limit.", nameof(filterItem));

        // Find the property: validated and resolved under the field-path policy (FilterOptions); never throws
        var propertyExpression = FilterPathResolver.Resolve(parameter, filterItem.Field, paths.Options, paths.Model, paths.ProjectionMembers);

        if (propertyExpression == null)
            return Expression.Constant(false); // Unknown property returns false (safe default)

        var propertyType = propertyExpression.Type;

        // Value-less operators (isnull, isnotnull, isempty, isnotempty)
        if (ValuelessOperators.Contains(canonicalOperator))
            return BuildValuelessExpression(propertyExpression, propertyType, canonicalOperator);

        // Set operators (in, notin)
        if (SetOperators.Contains(canonicalOperator))
            return BuildInExpression(propertyExpression, propertyType, filterItem.Value, canonicalOperator, paths.Options);

        // Standard operators require value conversion
        var convertedValue = ConvertValueSafely(filterItem.Value ?? string.Empty, propertyType, paths.Options);
        var valueExpression = AsParameter(convertedValue, propertyType);

        // Build expression based on canonical operator. A comparison the type does not support (ordering a string,
        // bool, a struct without operators; equality of a struct without ==) is false, like an unknown field: untrusted input never gets
        // an exception with type names.
        return canonicalOperator switch
        {
            "equals" => SafeBinary(Expression.Equal, propertyExpression, valueExpression, ordering: false),
            "notequals" => SafeBinary(Expression.NotEqual, propertyExpression, valueExpression, ordering: false),
            "contains" => BuildStringMethodExpression(propertyExpression, valueExpression, "Contains"),
            "startswith" => BuildStringMethodExpression(propertyExpression, valueExpression, "StartsWith"),
            "endswith" => BuildStringMethodExpression(propertyExpression, valueExpression, "EndsWith"),
            "greaterthan" => SafeBinary(Expression.GreaterThan, propertyExpression, valueExpression, ordering: true),
            "greaterthanorequal" => SafeBinary(Expression.GreaterThanOrEqual, propertyExpression, valueExpression, ordering: true),
            "lessthan" => SafeBinary(Expression.LessThan, propertyExpression, valueExpression, ordering: true),
            "lessthanorequal" => SafeBinary(Expression.LessThanOrEqual, propertyExpression, valueExpression, ordering: true),
            _ => throw new ArgumentException($"Invalid filter operator: '{filterItem.Operator}'.")
        };
    }

    /// <summary>
    /// Builds a comparison, or <see langword="false"/> when the property type does not support it. Enums are ordered
    /// by their underlying value; strings, booleans and other types without ordering operators are not ordered (GUIDs
    /// are: <see cref="Guid"/> declares them, and providers translate them).
    /// </summary>
    private static Expression SafeBinary(Func<Expression, Expression, BinaryExpression> build, Expression left, Expression right, bool ordering)
    {
        var type = Nullable.GetUnderlyingType(left.Type) ?? left.Type;
        if (ordering && type.IsEnum)
        {
            var underlying = Enum.GetUnderlyingType(type);
            var target = left.Type == type ? underlying : typeof(Nullable<>).MakeGenericType(underlying);
            left = Expression.Convert(left, target);
            right = Expression.Convert(right, target);
        }
        else if (ordering && !IsOrdered(type))
        {
            return Expression.Constant(false);
        }

        try
        {
            return build(left, right);
        }
        catch (InvalidOperationException)
        {
            return Expression.Constant(false); // no such operator for this type
        }
    }

    /// <summary>Whether the type has ordering operators EF Core translates (numbers, dates and times, user operators).</summary>
    private static bool IsOrdered(Type type) =>
        type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly) ||
        type == typeof(TimeSpan) || type == typeof(decimal) ||
        (type.IsPrimitive && type != typeof(bool) && type != typeof(char) && type != typeof(IntPtr) && type != typeof(UIntPtr)) ||
        type.GetMethod("op_GreaterThan", BindingFlags.Public | BindingFlags.Static, [type, type]) != null;

    private readonly record struct PathContext(FilterOptions Options, IModel? Model, IReadOnlySet<string>? ProjectionMembers);

    /// <summary>
    /// A filter value as a captured variable (a field of a closure-like object) instead of a constant, so that EF Core
    /// sends it as a query parameter: one cached query and one server plan for every value, and no value in the SQL
    /// text. Sets (in/notin) become a collection parameter.
    /// </summary>
    private static Expression AsParameter(object? value, Type type) => QueryParameter.Bind(value, type);

    /// <summary>
    /// Builds a string method call expression (Contains, StartsWith, EndsWith).
    /// Returns constant false for non-string properties.
    /// </summary>
    private static Expression BuildStringMethodExpression(
        MemberExpression propertyExpression,
        Expression valueExpression,
        string methodName)
    {
        if (propertyExpression.Type != typeof(string))
            return Expression.Constant(false);

        var method = typeof(string).GetMethod(methodName, [typeof(string)]);
        return Expression.Call(propertyExpression, method!, valueExpression);
    }

    /// <summary>
    /// Builds an expression for value-less operators: isnull, isnotnull, isempty, isnotempty.
    /// Handles nullable types, reference types, and non-nullable value types correctly.
    /// </summary>
    /// <param name="propertyExpression">The property access expression.</param>
    /// <param name="propertyType">The CLR type of the property.</param>
    /// <param name="canonicalOperator">The canonical operator string (lowercase).</param>
    /// <returns>The boolean expression for the value-less check.</returns>
    private static Expression BuildValuelessExpression(
        MemberExpression propertyExpression,
        Type propertyType,
        string canonicalOperator)
    {
        var isNullableOrReference = !propertyType.IsValueType || Nullable.GetUnderlyingType(propertyType) != null;

        switch (canonicalOperator)
        {
            case "isnull":
                return isNullableOrReference
                    ? Expression.Equal(propertyExpression, Expression.Constant(null, propertyType))
                    : Expression.Constant(false);

            case "isnotnull":
                return isNullableOrReference
                    ? Expression.NotEqual(propertyExpression, Expression.Constant(null, propertyType))
                    : Expression.Constant(true);

            case "isempty":
                if (propertyType != typeof(string))
                    return Expression.Constant(false);
                // x.Prop == null || x.Prop == ""
                var isNullExpr = Expression.Equal(propertyExpression, Expression.Constant(null, typeof(string)));
                var isEmptyExpr = Expression.Equal(propertyExpression, Expression.Constant(string.Empty));
                return Expression.OrElse(isNullExpr, isEmptyExpr);

            case "isnotempty":
                if (propertyType != typeof(string))
                    return Expression.Constant(false);
                // x.Prop != null && x.Prop != ""
                var notNullExpr = Expression.NotEqual(propertyExpression, Expression.Constant(null, typeof(string)));
                var notEmptyExpr = Expression.NotEqual(propertyExpression, Expression.Constant(string.Empty));
                return Expression.AndAlso(notNullExpr, notEmptyExpr);

            default:
                return Expression.Constant(false);
        }
    }

    /// <summary>
    /// Builds an IN or NOT IN expression from a comma-separated value string.
    /// Parses values, converts each to the target property type, and generates a
    /// <c>list.Contains(x.Prop)</c> expression that EF Core translates to <c>WHERE Prop IN (...)</c>.
    /// </summary>
    /// <param name="propertyExpression">The property access expression.</param>
    /// <param name="propertyType">The CLR type of the property.</param>
    /// <param name="value">Comma-separated values (e.g., "1,2,3").</param>
    /// <param name="canonicalOperator">"in" or "notin".</param>
    /// <param name="options">The filter options (DateTime kind).</param>
    /// <returns>The boolean expression for the set membership check.</returns>
    private static Expression BuildInExpression(
        MemberExpression propertyExpression,
        Type propertyType,
        string? value,
        string canonicalOperator,
        FilterOptions options)
    {
        // Parse comma-separated values
        var rawValues = (value ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        // Empty set semantics: IN () -> false, NOT IN () -> true
        if (rawValues.Length == 0)
            return Expression.Constant(canonicalOperator == "notin");

        // Build a typed list and convert each value
        var listType = typeof(List<>).MakeGenericType(propertyType);
        var list = Activator.CreateInstance(listType)!;
        var addMethod = listType.GetMethod("Add")!;

        foreach (var rawValue in rawValues)
        {
            var converted = ConvertValueSafely(rawValue, propertyType, options);
            addMethod.Invoke(list, [converted]);
        }

        // list.Contains(x.Prop)
        var listExpression = AsParameter(list, listType);
        var containsMethod = listType.GetMethod("Contains", [propertyType])!;
        var containsCall = Expression.Call(listExpression, containsMethod, propertyExpression);

        // NOT IN -> negate
        return canonicalOperator == "notin"
            ? Expression.Not(containsCall)
            : containsCall;
    }

    /// <summary>
    /// FIXED: Culture-safe value conversion that handles international formats
    /// Converts a string value to the target type using invariant culture for consistency
    /// </summary>
    /// <param name="value">The string value to convert</param>
    /// <param name="options">The filter options (DateTime kind).</param>
    /// <param name="targetType">The target type to convert to</param>
    /// <returns>The converted value or default value if conversion fails</returns>
    private static object? ConvertValueSafely(string value, Type targetType, FilterOptions options)
    {
        if (string.IsNullOrEmpty(value))
            return GetDefaultValue(targetType);

        var underlyingType = Nullable.GetUnderlyingType(targetType) ?? targetType;

        try
        {
            // CRITICAL FIX: Use InvariantCulture for consistent parsing across different locales
            // This prevents issues where "1,5" is parsed differently in TR vs EN cultures

            if (underlyingType == typeof(bool))
            {
                // Handle various boolean representations
                var lowerValue = value.ToLowerInvariant();
                return lowerValue is "true" or "1" or "yes" or "on" or "enabled";
            }

            if (underlyingType == typeof(int))
                return int.Parse(value, CultureInfo.InvariantCulture);

            if (underlyingType == typeof(long))
                return long.Parse(value, CultureInfo.InvariantCulture);

            if (underlyingType == typeof(decimal))
                return decimal.Parse(value, CultureInfo.InvariantCulture);

            if (underlyingType == typeof(double))
                return double.Parse(value, CultureInfo.InvariantCulture);

            if (underlyingType == typeof(float))
                return float.Parse(value, CultureInfo.InvariantCulture);

            if (underlyingType == typeof(DateTime))
            {
                // Invariant (ISO 8601) parsing to a UTC DateTime, as for DateTimeOffset: a value with "Z" or an offset is
                // converted to UTC, a value without one is taken as UTC. Before (DateTimeStyles.None), "...Z" became a
                // Local DateTime in the machine's time zone and a value without designator Unspecified: PostgreSQL
                // timestamptz rejected both, and SQL Server results shifted by the machine's offset.
                // FilterOptions.DateTimeKind only sets the kind (Unspecified for timestamp without time zone columns).
                var utc = DateTime.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dateTimeResult)
                    ? dateTimeResult
                    : DateTime.MinValue;
                return DateTime.SpecifyKind(utc, options.DateTimeKind);
            }

            if (underlyingType == typeof(DateTimeOffset))
            {
                // ISO 8601 and other invariant formats; a value without an offset is taken as UTC. Before, the value went
                // to Convert.ChangeType, which cannot produce a DateTimeOffset, so every filter compared with MinValue.
                // The value is a query parameter: it is normalized to offset 0 (same instant), because Npgsql only
                // writes UTC DateTimeOffset values to timestamptz and throws for any other offset.
                return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var offsetResult)
                    ? offsetResult.ToUniversalTime()
                    : DateTimeOffset.MinValue;
            }

            if (underlyingType == typeof(DateOnly))
            {
                return DateOnly.TryParse(value, CultureInfo.InvariantCulture, out var dateOnlyResult) ? dateOnlyResult : DateOnly.MinValue;
            }

            if (underlyingType == typeof(TimeOnly))
            {
                // Convert.ChangeType cannot produce a TimeOnly (not IConvertible), so it always fell back to the default
                return TimeOnly.TryParse(value, CultureInfo.InvariantCulture, out var timeOnlyResult) ? timeOnlyResult : TimeOnly.MinValue;
            }

            if (underlyingType.IsEnum)
            {
                // Try case-insensitive enum parsing
                return Enum.TryParse(underlyingType, value, true, out var enumResult) ? enumResult : Enum.GetValues(underlyingType).GetValue(0); // Return first enum value as default
            }

            if (underlyingType == typeof(Guid))
            {
                return Guid.TryParse(value, out var guidResult) ? guidResult : Guid.Empty;
            }

            // String ve diğer tipler için - use InvariantCulture
            return Convert.ChangeType(value, underlyingType, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            // If all parsing attempts fail, return default value
            // Log the error in production scenarios for debugging
            return GetDefaultValue(targetType);
        }
    }

    /// <summary>
    /// Gets the default value for the specified type
    /// </summary>
    /// <param name="t">The type to get the default value for</param>
    /// <returns>The default value for the type</returns>
    private static object? GetDefaultValue(Type t)
    {
        return t.IsValueType ? Activator.CreateInstance(t) : null;
    }
}
