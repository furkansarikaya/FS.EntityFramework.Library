using FS.EntityFramework.Library.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace FS.EntityFramework.Library.ValueGeneration;

/// <summary>
/// Adds <see cref="IdGenerationConvention"/> to the model building conventions of contexts configured with
/// <see cref="IdGenerationOptionsExtension"/>.
/// </summary>
/// <param name="options">The context options, which carry the key types that have a registered generator.</param>
internal sealed class IdGenerationConventionSetPlugin(IDbContextOptions options) : IConventionSetPlugin
{
    /// <inheritdoc />
    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        var extension = options.FindExtension<IdGenerationOptionsExtension>();
        if (extension is { KeyTypes.Count: > 0 })
            conventionSet.Add(new IdGenerationConvention(extension.KeyTypes));

        return conventionSet;
    }
}

/// <summary>
/// Model finalizing convention: for every root entity type deriving from <c>BaseEntity&lt;TKey&gt;</c> whose
/// <c>TKey</c> has a registered <c>IIdGenerator&lt;TKey&gt;</c>, marks the <c>Id</c> key as generated on add and uses
/// <see cref="IdGeneratorValueGeneratorFactory"/> for it.
/// </summary>
/// <remarks>
/// Everything is set with convention priority, so explicit configuration wins: a key configured with
/// <c>ValueGeneratedNever()</c> (for example by <c>ConfigureAsGuidV7</c>) or with its own <c>HasValueGenerator</c>
/// is left alone. Integer keys are skipped because their values come from the database (identity/sequence).
/// </remarks>
/// <param name="keyTypes">The key types that have a registered generator.</param>
internal sealed class IdGenerationConvention(IReadOnlySet<Type> keyTypes) : IModelFinalizingConvention
{
    /// <inheritdoc />
    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
        {
            if (entityType.BaseType != null || entityType.IsOwned())
                continue;

            var keyType = IdGenerationInterceptor.GetBaseEntityType(entityType.ClrType)?.GetGenericArguments()[0];
            if (keyType == null || !keyTypes.Contains(keyType) || IsStoreGeneratedKeyType(keyType))
                continue;

            var primaryKey = entityType.FindPrimaryKey();
            if (primaryKey is not { Properties.Count: 1 })
                continue;

            var property = primaryKey.Properties[0];
            if (property.Name != "Id" || property.ClrType != keyType || property.IsForeignKey())
                continue;

            if (IsExplicit(property.GetValueGeneratedConfigurationSource()) && property.ValueGenerated != ValueGenerated.OnAdd)
                continue;

            if (IsExplicit(property.GetValueGeneratorFactoryConfigurationSource()))
                continue;

            if (property.Builder.ValueGenerated(ValueGenerated.OnAdd) == null)
                continue;

            property.Builder.HasValueGeneratorFactory(typeof(IdGeneratorValueGeneratorFactory));
        }
    }

    private static bool IsExplicit(ConfigurationSource? source) =>
        source is ConfigurationSource.Explicit or ConfigurationSource.DataAnnotation;

    private static bool IsStoreGeneratedKeyType(Type keyType) =>
        keyType == typeof(int) || keyType == typeof(long) || keyType == typeof(short) || keyType == typeof(byte)
        || keyType == typeof(uint) || keyType == typeof(ulong) || keyType == typeof(ushort) || keyType == typeof(sbyte)
        || keyType == typeof(decimal);
}
