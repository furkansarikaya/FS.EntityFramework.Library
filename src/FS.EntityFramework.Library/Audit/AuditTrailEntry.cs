namespace FS.EntityFramework.Library.Audit;

/// <summary>A persisted description of one entity change.</summary>
public sealed class AuditTrailEntry
{
    /// <summary>Gets or sets the version 7 identifier.</summary>
    public Guid Id { get; set; }
    /// <summary>Gets or sets the EF entity type name.</summary>
    public string EntityType { get; set; } = string.Empty;
    /// <summary>Gets or sets the serialized entity key.</summary>
    public string EntityKey { get; set; } = string.Empty;
    /// <summary>Gets or sets the operation name.</summary>
    public string Action { get; set; } = string.Empty;
    /// <summary>Gets or sets JSON describing changed values.</summary>
    public string? Changes { get; set; }
    /// <summary>Gets or sets the user identifier.</summary>
    public string? UserId { get; set; }
    /// <summary>Gets or sets the UTC timestamp.</summary>
    public DateTime At { get; set; }
    /// <summary>Gets or sets the activity trace identifier, when present.</summary>
    public Guid? CorrelationId { get; set; }
}
