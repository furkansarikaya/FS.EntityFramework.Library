using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using FS.EntityFramework.Library.UlidGenerator.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FS.EntityFramework.Library.UlidGenerator.EntityFramework;

/// <summary>
/// Simple, database-agnostic Entity Framework configuration for ULID
/// </summary>
public static class UlidEntityConfigurationExtensions
{
    // Same member requirements EF Core places on entity types (DbContext.Set<TEntity>())
    private const DynamicallyAccessedMemberTypes EntityMembers =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors |
        DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields |
        DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties |
        DynamicallyAccessedMemberTypes.Interfaces;

    /// <summary>
    /// Configures ULID property with basic database storage as string
    /// </summary>
    public static PropertyBuilder<Ulid> ConfigureAsUlid<[DynamicallyAccessedMembers(EntityMembers)] TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, Ulid>> propertyExpression) where TEntity : class
    {
        return builder.Property(propertyExpression)
            .HasConversion<string>()                        // ✅ Simple conversion to string
            .HasMaxLength(26);                              // ✅ ULID length
    }

    /// <summary>
    /// Configures nullable ULID property
    /// </summary>
    public static PropertyBuilder<Ulid?> ConfigureAsUlid<[DynamicallyAccessedMembers(EntityMembers)] TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, Ulid?>> propertyExpression) where TEntity : class
    {
        return builder.Property(propertyExpression)
            .HasConversion<string>()
            .HasMaxLength(26);
    }

    /// <summary>
    /// Applies ULID configuration to all entities (database-agnostic). Call it in <c>OnModelCreating</c>.
    /// </summary>
    /// <param name="modelBuilder">The model builder</param>
    /// <remarks>
    /// <para>
    /// EF Core cannot map <see cref="Ulid"/> on its own, so every public <see cref="Ulid"/>/<c>Ulid?</c> property of every
    /// entity type that is not mapped yet (including <c>BaseEntity&lt;Ulid&gt;.Id</c> and foreign keys) is mapped as a
    /// 26-character string through <see cref="UlidConverter"/>. Properties that are ignored or already configured are
    /// left alone.
    /// </para>
    /// <para>
    /// Single-property <see cref="Ulid"/> primary keys are then made required. No extra index is added: the primary key
    /// is already indexed. The stored format (26-character string, <see cref="Ulid.ToString()"/>) is the same as
    /// <see cref="ConfigureAsUlid{TEntity}(EntityTypeBuilder{TEntity}, Expression{Func{TEntity, Ulid}})"/>.
    /// </para>
    /// </remarks>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    public static void ConfigureUlidEntities(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        // Map Ulid members first (base types before derived types, so inherited members are mapped once)
        foreach (var entityType in modelBuilder.Model.GetEntityTypes().OrderBy(GetHierarchyDepth).ToList())
        {
            foreach (var member in entityType.ClrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (member.PropertyType != typeof(Ulid) && member.PropertyType != typeof(Ulid?))
                    continue;
                if (member.GetIndexParameters().Length != 0 || !member.CanRead || !member.CanWrite)
                    continue;
                if (entityType.FindProperty(member.Name) != null || entityType.IsIgnored(member.Name))
                    continue;

                var property = entityType.AddProperty(member);
                property.SetValueConverter(new UlidConverter());
                property.SetMaxLength(26);
            }
        }

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var primaryKey = entityType.FindPrimaryKey();
            if (primaryKey?.Properties.Count != 1) continue;
            var keyProperty = primaryKey.Properties[0];
            if (keyProperty.ClrType != typeof(Ulid) &&
                keyProperty.ClrType != typeof(Ulid?)) continue;
            // Database-agnostic: stored as a 26-character string unless the application chose another converter
            if (keyProperty.GetValueConverter() == null)
                keyProperty.SetValueConverter(new UlidConverter());
            if (keyProperty.GetMaxLength() == null)
                keyProperty.SetMaxLength(26);
            keyProperty.IsNullable = false;
        }
    }

    private static int GetHierarchyDepth(Microsoft.EntityFrameworkCore.Metadata.IMutableEntityType entityType)
    {
        var depth = 0;
        for (var current = entityType.BaseType; current != null; current = current.BaseType)
            depth++;
        return depth;
    }
}
