using FS.EntityFramework.Library.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FS.EntityFramework.Library.GuidV7.EntityFramework;

/// <summary>
/// Database-agnostic Entity Framework configuration for GUID V7
/// </summary>
public static class GuidV7EntityConfigurationExtensions
{
    /// <summary>
    /// Configures GUID V7 property for optimal sequential performance
    /// </summary>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="propertyExpression">The GUID property to configure.</param>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <returns>The configured property builder.</returns>
    public static PropertyBuilder<Guid> ConfigureAsGuidV7<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, Guid>> propertyExpression) where TEntity : class
    {
        return builder.Property(propertyExpression)
            .ValueGeneratedNever();                         // ✅ Application generates, not database
    }

    /// <summary>
    /// Configures nullable GUID V7 property
    /// </summary>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="propertyExpression">The nullable GUID property to configure.</param>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <returns>The configured property builder.</returns>
    public static PropertyBuilder<Guid?> ConfigureAsGuidV7<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, Guid?>> propertyExpression) where TEntity : class
    {
        return builder.Property(propertyExpression)
            .ValueGeneratedNever();
    }
}
