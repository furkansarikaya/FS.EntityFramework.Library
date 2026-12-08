namespace FS.EntityFramework.Library.Common;

/// <summary>
/// Identifies the named global query filter that hides soft-deleted (<see cref="ISoftDelete.IsDeleted"/>) rows.
/// </summary>
/// <remarks>
/// <para>
/// The filter is registered with EF Core's named query filters
/// (<c>HasQueryFilter(SoftDeleteQueryFilter.Name, ...)</c>) on the root entity type of every hierarchy that
/// implements <see cref="ISoftDelete"/>. Because it is named, it coexists with the application's own
/// <b>named</b> filters (for example a tenant filter), and the library bypasses only this filter
/// (<c>IgnoreQueryFilters([SoftDeleteQueryFilter.Name])</c>) when it needs soft-deleted rows.
/// </para>
/// <para>
/// EF Core does not allow an anonymous filter (<c>HasQueryFilter(e =&gt; ...)</c>) and named filters on the same
/// entity type. Give your own filters on soft-deletable entities a name, for example
/// <c>builder.HasQueryFilter("Tenant", e =&gt; e.TenantId == tenantId)</c>.
/// </para>
/// </remarks>
public static class SoftDeleteQueryFilter
{
    /// <summary>
    /// The name of the soft delete query filter: <c>"FS.SoftDelete"</c>.
    /// Pass it to <c>IgnoreQueryFilters([SoftDeleteQueryFilter.Name])</c> to include soft-deleted rows while
    /// keeping every other filter active.
    /// </summary>
    public const string Name = "FS.SoftDelete";
}
