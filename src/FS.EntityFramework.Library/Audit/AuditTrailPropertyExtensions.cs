using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FS.EntityFramework.Library.Audit;

/// <summary>Configuration extensions for audit trail properties.</summary>
public static class AuditTrailPropertyExtensions
{
    internal const string IgnoreAnnotation = "FS:AuditTrail:Ignore";

    /// <summary>Excludes this property from <see cref="AuditTrailEntry.Changes"/> (the change is still recorded when other properties changed).</summary>
    /// <param name="builder">The property builder.</param>
    /// <returns>The property builder.</returns>
    public static PropertyBuilder ExcludeFromAuditTrail(this PropertyBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(IgnoreAnnotation, true);
        return builder;
    }

    /// <summary>Excludes this property from <see cref="AuditTrailEntry.Changes"/> (the change is still recorded when other properties changed).</summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="builder">The property builder.</param>
    /// <returns>The property builder.</returns>
    public static PropertyBuilder<TProperty> ExcludeFromAuditTrail<TProperty>(this PropertyBuilder<TProperty> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(IgnoreAnnotation, true);
        return builder;
    }
}
