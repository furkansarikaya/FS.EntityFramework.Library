using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Configuration;

/// <summary>
/// The helpers that resolve the fluent configuration from a scope of their own dispose that scope, after they are
/// done with what they resolved (regression: the scopes were never disposed).
/// </summary>
public sealed class TemporaryScopeTests
{
    /// <summary>A provider whose scopes record their disposal and resolve the given services.</summary>
    private sealed class RecordingProvider(Func<RecordingScope, Type, object?> resolve) : IServiceProvider, IServiceScopeFactory
    {
        public List<RecordingScope> Scopes { get; } = [];

        public object? GetService(Type serviceType) => serviceType == typeof(IServiceScopeFactory) ? this : null;

        public IServiceScope CreateScope()
        {
            var scope = new RecordingScope(resolve);
            Scopes.Add(scope);
            return scope;
        }
    }

    private sealed class RecordingScope(Func<RecordingScope, Type, object?> resolve) : IServiceScope, IServiceProvider
    {
        public bool Disposed { get; private set; }
        public IServiceProvider ServiceProvider => this;
        public object? GetService(Type serviceType) => resolve(this, serviceType);
        public void Dispose() => Disposed = true;
    }

    /// <summary>Records whether its scope was still alive when it was used.</summary>
    private sealed class Logging(RecordingScope scope, List<string> log) : IDbContextLoggingConfiguration
    {
        public void Configure(DbContextOptionsBuilder optionsBuilder) => log.Add("logging, scope disposed: " + scope.Disposed);
    }

    private sealed class SoftDeleteSetup(RecordingScope scope, List<string> log) : ISoftDeleteSetup
    {
        public void ApplyConfiguration(ModelBuilder modelBuilder) => log.Add("soft delete, scope disposed: " + scope.Disposed);
    }

    [Fact]
    public void ApplyFSEntityFrameworkLogging_disposes_its_scope()
    {
        var log = new List<string>();
        var provider = new RecordingProvider((scope, type) => type == typeof(IDbContextLoggingConfiguration) ? new Logging(scope, log) : null);

        new DbContextOptionsBuilder().ApplyFSEntityFrameworkLogging(provider);

        Assert.Equal(["logging, scope disposed: False"], log);
        Assert.True(Assert.Single(provider.Scopes).Disposed);
    }

    [Fact]
    public void ApplyConfigurations_disposes_both_scopes()
    {
        var log = new List<string>();
        var provider = new RecordingProvider((scope, type) =>
            type == typeof(IDbContextLoggingConfiguration) ? new Logging(scope, log) :
            type == typeof(ISoftDeleteSetup) ? new SoftDeleteSetup(scope, log) : null);

        new FluentConfigurationApplier(provider).ApplyConfigurations(new ModelBuilder(), new DbContextOptionsBuilder());

        Assert.Equal(["soft delete, scope disposed: False", "logging, scope disposed: False"], log);
        Assert.Equal(2, provider.Scopes.Count);
        Assert.All(provider.Scopes, scope => Assert.True(scope.Disposed));
    }

    [Fact]
    public void ApplyFSEntityFrameworkConfigurations_disposes_its_scope_after_applying()
    {
        var log = new List<string>();
        RecordingProvider? inner = null;
        var provider = new RecordingProvider((scope, type) =>
        {
            if (type != typeof(IFluentConfigurationApplier)) return null;
            inner = new RecordingProvider((s, t) => t == typeof(ISoftDeleteSetup) ? new SoftDeleteSetup(scope, log) : null);
            return new FluentConfigurationApplier(inner); // the applier sees the outer scope through the setup
        });

        new ModelBuilder().ApplyFSEntityFrameworkConfigurations(provider);

        Assert.Equal(["soft delete, scope disposed: False"], log);
        Assert.True(Assert.Single(provider.Scopes).Disposed);
        Assert.All(inner!.Scopes, scope => Assert.True(scope.Disposed));

        // Nothing registered: the scope is disposed too
        var empty = new RecordingProvider((_, _) => null);
        new ModelBuilder().ApplyFSEntityFrameworkConfigurations(empty);
        Assert.True(Assert.Single(empty.Scopes).Disposed);
    }
}
