using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>Model configuration extensions for dynamic filtering.</summary>
public static class FilterModelBuilderExtensions
{
    internal const string FilterableAnnotation = "FS:Filterable";

    /// <summary>Excludes this mapped property from dynamic filtering, sorting, and search.</summary>
    /// <param name="propertyBuilder">The property builder.</param>
    /// <returns>The same property builder for further configuration.</returns>
    public static PropertyBuilder ExcludeFromFiltering(this PropertyBuilder propertyBuilder)
    {
        ArgumentNullException.ThrowIfNull(propertyBuilder);
        propertyBuilder.Metadata.SetAnnotation(FilterableAnnotation, false);
        ExclusionTracker.Record();
        return propertyBuilder;
    }

    /// <summary>Excludes this mapped property from dynamic filtering, sorting, and search.</summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="propertyBuilder">The property builder.</param>
    /// <returns>The same property builder for further configuration.</returns>
    public static PropertyBuilder<TProperty> ExcludeFromFiltering<TProperty>(this PropertyBuilder<TProperty> propertyBuilder)
    {
        ArgumentNullException.ThrowIfNull(propertyBuilder);
        propertyBuilder.Metadata.SetAnnotation(FilterableAnnotation, false);
        ExclusionTracker.Record();
        return propertyBuilder;
    }

    /// <summary>Excludes this property of a complex type from dynamic filtering, sorting, and search.</summary>
    /// <param name="propertyBuilder">The complex type property builder.</param>
    /// <returns>The same property builder for further configuration.</returns>
    public static ComplexTypePropertyBuilder ExcludeFromFiltering(this ComplexTypePropertyBuilder propertyBuilder)
    {
        ArgumentNullException.ThrowIfNull(propertyBuilder);
        propertyBuilder.Metadata.SetAnnotation(FilterableAnnotation, false);
        ExclusionTracker.Record();
        return propertyBuilder;
    }

    /// <summary>Excludes this property of a complex type from dynamic filtering, sorting, and search.</summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="propertyBuilder">The complex type property builder.</param>
    /// <returns>The same property builder for further configuration.</returns>
    public static ComplexTypePropertyBuilder<TProperty> ExcludeFromFiltering<TProperty>(this ComplexTypePropertyBuilder<TProperty> propertyBuilder)
    {
        ArgumentNullException.ThrowIfNull(propertyBuilder);
        propertyBuilder.Metadata.SetAnnotation(FilterableAnnotation, false);
        ExclusionTracker.Record();
        return propertyBuilder;
    }
}
