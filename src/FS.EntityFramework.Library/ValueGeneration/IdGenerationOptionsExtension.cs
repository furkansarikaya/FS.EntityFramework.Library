using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.ValueGeneration;

/// <summary>
/// Provider-agnostic DbContext options extension that registers <see cref="IdGenerationConventionSetPlugin"/>, so
/// <c>BaseEntity&lt;TKey&gt;.Id</c> keys get their value from the registered <c>IIdGenerator&lt;TKey&gt;</c> when the
/// entity is added. Added by <c>AddFSEntityFramework&lt;TContext&gt;()...Build()</c> when ID generators are registered.
/// </summary>
/// <param name="keyTypes">The key types that have a registered generator.</param>
internal sealed class IdGenerationOptionsExtension(IReadOnlySet<Type> keyTypes) : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    /// <summary>
    /// Gets the key types that have a registered generator.
    /// </summary>
    public IReadOnlySet<Type> KeyTypes { get; } = keyTypes;

    /// <inheritdoc />
    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public void ApplyServices(IServiceCollection services) =>
        new EntityFrameworkServicesBuilder(services)
            .TryAdd<IConventionSetPlugin, IdGenerationConventionSetPlugin>();

    /// <inheritdoc />
    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IdGenerationOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        private new IdGenerationOptionsExtension Extension => (IdGenerationOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider => false;

        public override string LogFragment =>
            $"FSIdGeneration={string.Join(",", Extension.KeyTypes.Select(t => t.Name).Order(StringComparer.Ordinal))} ";

        public override int GetServiceProviderHashCode()
        {
            var hash = 0;
            foreach (var type in Extension.KeyTypes)
                hash ^= type.GetHashCode();
            return hash;
        }

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo otherInfo && Extension.KeyTypes.SetEquals(otherInfo.Extension.KeyTypes);

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) =>
            debugInfo["FS:IdGeneration:KeyTypes"] = string.Join(",", Extension.KeyTypes.Select(t => t.FullName));
    }
}
