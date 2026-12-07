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
/// Enable nested paths for all repositories with <c>AddFSEntityFramework&lt;TContext&gt;().WithNestedFilterPaths()</c>, or pass
/// an instance to the <c>ApplyFilter</c>/<c>ApplySort</c> overloads.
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
        get => _maxNavigationDepth;
        init => _maxNavigationDepth = value >= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(MaxNavigationDepth), value, "MaxNavigationDepth must be at least 1.");
    }

    private readonly int _maxNavigationDepth = 2;
}
