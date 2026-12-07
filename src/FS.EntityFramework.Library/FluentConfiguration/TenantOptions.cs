namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Multi-tenancy settings (<c>WithMultiTenancy()</c>). Registered as a container-wide singleton; every setting
/// defaults to the safe behavior.
/// </summary>
public sealed class TenantOptions
{
    /// <summary>
    /// Whether a query on a tenant entity throws <see cref="InvalidOperationException"/> when there is no current
    /// tenant. Defaults to <see langword="true"/>. When <see langword="false"/>, such a query returns no rows
    /// (fail-closed); it never returns the rows of every tenant.
    /// </summary>
    public bool RequireTenant { get; set; } = true;

    /// <summary>
    /// Whether an added tenant entity with an empty <c>TenantId</c> gets the current tenant on save. Defaults to
    /// <see langword="true"/>. Without a current tenant the save throws.
    /// </summary>
    public bool StampOnAdd { get; set; } = true;

    /// <summary>
    /// Whether a save throws when an added, modified or deleted tenant entity does not belong to the current tenant,
    /// or its <c>TenantId</c> was changed. Defaults to <see langword="true"/>. Can be lifted for one context with
    /// <c>context.BypassTenantChecks()</c>.
    /// </summary>
    public bool BlockCrossTenantWrites { get; set; } = true;

    /// <summary>
    /// Optional normalization of the tenant identifier the provider returns (for example
    /// <c>id =&gt; id.ToLowerInvariant()</c>), applied before validation, to the value the query filter compares with and
    /// to the value stamped on added entities. Use it when tenant identifiers can arrive in several spellings and the
    /// database collation is case-insensitive (SQL Server's default), so one spelling is stored and compared. On SQL
    /// Server it (or a binary collation on <c>TenantId</c>) is required: otherwise a case-variant tenant reads and,
    /// through a disconnected update, writes another tenant's rows, and a warning is logged. A <c>TenantId</c> set
    /// explicitly on an entity is not normalized; the write checks compare it ordinally.
    /// </summary>
    public Func<string, string>? NormalizeTenantId { get; set; }

    /// <summary>
    /// Optional validation of the (normalized) tenant identifier; <see langword="false"/> makes it invalid. Identifiers
    /// with leading or trailing white space, control, format, line or paragraph separator characters are always
    /// invalid. An invalid current identifier is no tenant: with <see cref="RequireTenant"/> a query or save throws,
    /// otherwise queries match no rows. A written <c>TenantId</c> must pass the same rules, also under
    /// <c>BypassTenantChecks()</c>.
    /// </summary>
    public Func<string, bool>? ValidateTenantId { get; set; }
}
