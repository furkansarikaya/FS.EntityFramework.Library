using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.ValueGeneration;

/// <summary>
/// Provider-agnostic DbContext options extension for <c>WithOptimisticConcurrency()</c>: registers
/// <see cref="OptimisticConcurrencyConventionSetPlugin"/> and carries a snapshot of the <see cref="ConcurrencyOptions"/>
/// taken at <c>Build()</c>, which the save bridge reads per call. Stateless, so pooled and singleton options can share it.
/// </summary>
internal sealed class OptimisticConcurrencyOptionsExtension(ConcurrencyOptions options) : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    /// <summary>Gets whether the save bridge sets <c>Version</c> to its original value plus one on every write.</summary>
    public bool IncrementVersionOnModify { get; } = options.IncrementVersionOnModify;

    /// <summary>Gets whether concurrency failures of aggregate roots become <c>ConcurrencyConflictException</c>.</summary>
    public bool TranslateConcurrencyExceptions { get; } = options.TranslateConcurrencyExceptions;

    /// <inheritdoc />
    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public void ApplyServices(IServiceCollection services) =>
        new EntityFrameworkServicesBuilder(services)
            .TryAdd<IConventionSetPlugin, OptimisticConcurrencyConventionSetPlugin>();

    /// <inheritdoc />
    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(OptimisticConcurrencyOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        private new OptimisticConcurrencyOptionsExtension Extension => (OptimisticConcurrencyOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "FSOptimisticConcurrency ";

        // The options only change run-time behavior, never the internal services or the model
        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["FS:OptimisticConcurrency:IncrementVersionOnModify"] = Extension.IncrementVersionOnModify.ToString();
            debugInfo["FS:OptimisticConcurrency:TranslateConcurrencyExceptions"] = Extension.TranslateConcurrencyExceptions.ToString();
        }
    }
}
