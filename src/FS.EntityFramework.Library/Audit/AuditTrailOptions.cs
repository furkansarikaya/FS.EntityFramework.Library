using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Audit;

/// <summary>Controls which entity changes are included in the audit trail.</summary>
public sealed class AuditTrailOptions
{
    /// <summary>Gets or sets a predicate that includes entity types; all types are included by default.</summary>
    public Func<IEntityType, bool>? Include { get; set; }
    /// <summary>Gets or sets a predicate that excludes entity types.</summary>
    public Func<IEntityType, bool>? Exclude { get; set; }
    /// <summary>Gets or sets whether audit stamp properties are included in change JSON.</summary>
    public bool IncludeAuditFieldsInChanges { get; set; }
    /// <summary>Gets the predicate identifying values to mask in JSON.</summary>
    public Func<IProperty, bool>? MaskPredicate { get; private set; }
    /// <summary>Configures properties whose values are replaced with <c>***</c>.</summary>
    /// <param name="predicate">Returns true for properties to mask.</param>
    /// <returns>This options instance.</returns>
    public AuditTrailOptions Mask(Func<IProperty, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        MaskPredicate = predicate;
        return this;
    }
}
