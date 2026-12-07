namespace FS.EntityFramework.Library.Models;

/// <summary>
/// Controls which field paths the string-based filter and sort APIs (<see cref="FilterModel"/>,
/// <c>ApplyFilter</c>, <c>ApplySort</c>, <c>GetPagedWithFilterAsync</c>) accept.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="FilterModel"/> is often deserialized from untrusted input (a query string or a request body). By default
/// (<see cref="Default"/>) only the entity's own properties can be filtered and sorted, as in 10.x: a dotted path such
/// as <c>"Customer.Email"</c> never matches, so a caller cannot probe the columns of related entities.
/// </para>
/// <para>
/// With <see cref="AllowNestedPaths"/> a dotted path walks reference navigations (and complex properties) of the EF Core
/// model, up to <see cref="MaxNavigationDepth"/> hops. Every segment must be mapped in the model: collection
/// navigations, indexers, methods, <c>[NotMapped]</c>/unmapped members and shadow members are rejected, and the last
/// segment must be a mapped scalar property. Nested paths need the EF Core model, so they are only resolved for EF Core
/// queries (or when a model is passed to <c>FilterExpressionBuilder.BuildFilterExpression</c>).
/// </para>
/// <para>
/// A field that is rejected or unknown never throws: a filter on it matches nothing (<see langword="false"/>) and a sort
/// on it is skipped. Only an invalid operator throws (<see cref="ArgumentException"/> listing the valid operators).
/// </para>
/// <para>
/// Enable nested paths for all repositories with <c>AddFSEntityFramework&lt;TContext&gt;().WithNestedFilterPaths()</c>
/// (or <c>WithFilterOptions(...)</c>), or pass an instance to the <c>ApplyFilter</c>/<c>ApplySort</c> overloads. The
/// instance registered in DI is a container-wide singleton: it applies to every repository of every context resolved
/// from that container, not only to the context type of the builder that registered it.
/// </para>
/// <para>
/// <see cref="FilterModel.SearchTerm"/> searches the entity's mapped string properties only (for EF Core queries:
/// properties mapped in the model, never <c>[NotMapped]</c>, shadow or navigation members), or exactly the properties
/// listed in <see cref="SearchableProperties"/>.
/// </para>
/// <para>
/// <see cref="FilterableProperties"/> and <see cref="SortableProperties"/> optionally restrict filter and sort paths;
/// null allows all mapped paths and an empty list allows none. Properties configured with
/// <c>ExcludeFromFiltering()</c> are always excluded from filtering, sorting and search when an EF model is available; a query with a projection that touches such a property anywhere cannot be filtered, sorted or searched at all.
/// </para>
/// </remarks>
public sealed class FilterOptions
{
    /// <summary>Top-level properties only (nested paths disabled). This is what the overloads without options use.</summary>
    public static FilterOptions Default { get; } = new();

    /// <summary>
    /// Whether dotted paths through mapped reference navigations are accepted. Default <see langword="false"/>.
    /// </summary>
    public bool AllowNestedPaths { get; init; }

    /// <summary>
    /// The most navigation hops a nested path may take when <see cref="AllowNestedPaths"/> is set
    /// (<c>"Customer.Email"</c> is 1, <c>"Customer.Address.City"</c> is 2). Default 2; must be at least 1.
    /// </summary>
    public int MaxNavigationDepth
    {
        get;
        init => field = value >= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(MaxNavigationDepth), value, "MaxNavigationDepth must be at least 1.");
    } = 2;

    /// <summary>
    /// The properties <see cref="FilterModel.SearchTerm"/> searches, or <see langword="null"/> (default) for every string
    /// property of the entity that is mapped in the EF Core model (all public string properties for in-memory queries
    /// without a model). Each entry is a field path resolved like a filter field (so a dotted entry needs
    /// <see cref="AllowNestedPaths"/>); entries that are rejected, unknown or not strings are ignored. Use it to keep
    /// columns such as password hashes or tokens out of a search that untrusted input can drive.
    /// </summary>
    public IReadOnlyList<string>? SearchableProperties { get; init; }

    /// <summary>Allowed filter field paths, matched against the complete path (including dots); null allows all mapped fields.</summary>
    public IReadOnlyList<string>? FilterableProperties { get; init; }

    /// <summary>Allowed sort field paths, matched against the complete path (including dots); null allows all mapped fields.</summary>
    public IReadOnlyList<string>? SortableProperties { get; init; }

    /// <summary>Maximum number of filter items across top-level filters and groups; null means unlimited.</summary>
    public int? MaxFilterItems
    {
        get;
        init => field = value is null or >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxFilterItems));
    }

    /// <summary>Maximum number of sort items in <see cref="FilterModel.Sorts"/>; null means unlimited.</summary>
    public int? MaxSortItems
    {
        get;
        init => field = value is null or >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxSortItems));
    }

    /// <summary>Maximum number of values in an In or NotIn filter; null means unlimited.</summary>
    public int? MaxInValues
    {
        get;
        init => field = value is null or >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxInValues));
    }

    /// <summary>Maximum accepted page size for <c>GetPagedWithFilterAsync</c>; null means unlimited.</summary>
    /// <remarks>Filter paging throws <see cref="ArgumentOutOfRangeException"/> when <c>pageSize</c> exceeds this value.</remarks>
    public int? MaxPageSize
    {
        get;
        init => field = value is null or >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(MaxPageSize));
    }

    /// <summary>
    /// The <see cref="System.DateTimeKind"/> of <see cref="DateTime"/> filter values. Values are always parsed as UTC
    /// instants (a value without offset is taken as UTC, one with an offset is converted); this only sets the kind of
    /// the resulting <see cref="DateTime"/>:
    /// <list type="bullet">
    /// <item><see cref="DateTimeKind.Utc"/> (default): for PostgreSQL <c>timestamp with time zone</c> (EF Core's default
    /// <see cref="DateTime"/> mapping on Npgsql) and every other provider.</item>
    /// <item><see cref="DateTimeKind.Unspecified"/>: the same UTC wall-clock time with kind Unspecified, for PostgreSQL
    /// <c>timestamp without time zone</c> columns, to which Npgsql refuses to write a UTC <see cref="DateTime"/>.</item>
    /// </list>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is <see cref="DateTimeKind.Local"/> or undefined.</exception>
    public DateTimeKind DateTimeKind
    {
        get;
        init => field = value is DateTimeKind.Utc or DateTimeKind.Unspecified
            ? value
            : throw new ArgumentOutOfRangeException(nameof(DateTimeKind), value, "DateTimeKind must be Utc or Unspecified.");
    } = DateTimeKind.Utc;

    /// <summary>A copy with nested paths enabled up to <paramref name="maxDepth"/> hops.</summary>
    internal FilterOptions WithNestedPaths(int maxDepth) => new()
    {
        AllowNestedPaths = true,
        MaxNavigationDepth = maxDepth,
        SearchableProperties = SearchableProperties,
        FilterableProperties = FilterableProperties,
        SortableProperties = SortableProperties,
        MaxFilterItems = MaxFilterItems,
        MaxInValues = MaxInValues,
        MaxSortItems = MaxSortItems,
        MaxPageSize = MaxPageSize,
        DateTimeKind = DateTimeKind
    };
}
