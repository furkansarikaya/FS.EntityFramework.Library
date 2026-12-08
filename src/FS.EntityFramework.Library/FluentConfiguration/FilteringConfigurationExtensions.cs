using FS.EntityFramework.Library.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Configuration of the string-based filter and sort APIs (<see cref="FilterModel"/>).
/// </summary>
public static class FilteringConfigurationExtensions
{
    /// <summary>
    /// Allows dotted field paths such as <c>"Customer.Name"</c> in <see cref="FilterModel"/> filters and sorts handled by
    /// the repositories (<c>GetPagedWithFilterAsync</c>). Off by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <see cref="FilterModel"/> often comes from untrusted input. With nested paths enabled, a caller can filter and
    /// sort by any mapped scalar column reachable through reference navigations within <paramref name="maxDepth"/>
    /// hops, so it can probe the values of related entities (for example a user's e-mail) even when the API never
    /// returns them. Enable it only when every reachable column may be exposed this way, or validate the fields first.
    /// </para>
    /// <para>
    /// Every segment must be mapped in the EF Core model: reference navigations and complex properties only (no
    /// collection navigations, indexers, methods, unmapped or shadow members), and the last segment a mapped scalar
    /// property. A rejected field matches nothing in a filter and is skipped in a sort; it never throws.
    /// </para>
    /// <para>
    /// This registers a singleton <see cref="FilterOptions"/> (keeping the other settings of one registered by
    /// <see cref="WithFilterOptions"/>). It is container-wide: every repository of every context resolved from the
    /// container uses it, not only those of this builder's context type. Queries built directly with
    /// <c>ApplyFilter</c>/<c>ApplySort</c> take the policy as an argument instead.
    /// </para>
    /// </remarks>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="maxDepth">The most navigation hops a path may take (default 2, at least 1).</param>
    /// <returns>The builder for method chaining</returns>
    public static IFSEntityFrameworkBuilder WithNestedFilterPaths(this IFSEntityFrameworkBuilder builder, int maxDepth = 2)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var current = builder.Services.LastOrDefault(d => d.ServiceType == typeof(FilterOptions))?.ImplementationInstance as FilterOptions;
        var options = (current ?? FilterOptions.Default).WithNestedPaths(maxDepth);
        builder.Services.RemoveAll<FilterOptions>();
        builder.Services.AddSingleton(options);
        return builder;
    }

    /// <summary>
    /// Sets the <see cref="FilterOptions"/> the repositories use for <see cref="FilterModel"/> filters, sorts and
    /// searches (<c>GetPagedWithFilterAsync</c>): nested paths, searchable properties, the kind of DateTime values.
    /// </summary>
    /// <remarks>
    /// Registers <paramref name="options"/> as a container-wide singleton, replacing an earlier one (including one from
    /// <see cref="WithNestedFilterPaths"/>): it applies to every repository of every context resolved from the
    /// container, not only to this builder's context type.
    /// </remarks>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="options">The options.</param>
    /// <returns>The builder for method chaining</returns>
    public static IFSEntityFrameworkBuilder WithFilterOptions(this IFSEntityFrameworkBuilder builder, FilterOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.Services.RemoveAll<FilterOptions>();
        builder.Services.AddSingleton(options);
        return builder;
    }
}
