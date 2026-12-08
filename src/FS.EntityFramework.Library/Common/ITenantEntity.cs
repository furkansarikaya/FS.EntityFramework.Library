namespace FS.EntityFramework.Library.Common;

/// <summary>Marks an entity as belonging to a tenant.</summary>
public interface ITenantEntity
{
    /// <summary>Gets or sets the tenant identifier.</summary>
    string TenantId { get; set; }
}
