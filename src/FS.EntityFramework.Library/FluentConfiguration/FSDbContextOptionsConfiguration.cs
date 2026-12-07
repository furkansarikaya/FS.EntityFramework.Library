using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.ValueGeneration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Options configuration that <c>Build()</c> registers (as a singleton) for the configured context type. EF Core
/// applies it whenever it builds the context options, for <c>AddDbContext</c>, <c>AddDbContextPool</c> and
/// <c>AddDbContextFactory</c> alike, after the application's own options action.
/// </summary>
/// <typeparam name="TContext">The context type.</typeparam>
/// <param name="generatedKeyTypes">Key types with a registered <c>IIdGenerator&lt;TKey&gt;</c>.</param>
/// <remarks>
/// Everything it adds is stateless and safe to share across scopes (options may be singletons): the interceptors and
/// the value generator look up the scope of each context at call time (<see cref="Infrastructure.DbContextServiceScopes"/>).
/// </remarks>
internal sealed class FSDbContextOptionsConfiguration<TContext>(IReadOnlySet<Type> generatedKeyTypes)
    : IDbContextOptionsConfiguration<TContext>
    where TContext : DbContext
{
    private static readonly ScopedSyncDomainEventGuard SyncDomainEventGuard = new();
    private static readonly ScopedSaveChangesInterceptor SaveChangesInterceptor = new();

    /// <inheritdoc />
    public void Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
    {
        var infrastructure = (IDbContextOptionsBuilderInfrastructure)optionsBuilder;

        // Synchronous domain event guard first, the library's save interceptors after the application's own
        var core = optionsBuilder.Options.FindExtension<CoreOptionsExtension>() ?? new CoreOptionsExtension();
        IEnumerable<IInterceptor> existing = core.Interceptors ?? [];
        infrastructure.AddOrUpdateExtension(core.WithInterceptors(
            [SyncDomainEventGuard, .. existing.Where(i => i is not ScopedSyncDomainEventGuard and not ScopedSaveChangesInterceptor), SaveChangesInterceptor]));

        // Keys generated on Add() by the registered IIdGenerator<TKey> (provider-agnostic model convention)
        if (generatedKeyTypes.Count > 0)
            infrastructure.AddOrUpdateExtension(new IdGenerationOptionsExtension(generatedKeyTypes));

        // WithDetailedLogging(): the configuration object is stateless, a short-lived scope keeps this valid for
        // singleton options (pool, factory) under scope validation
        using var scope = serviceProvider.CreateScope();
        scope.ServiceProvider.GetService<IDbContextLoggingConfiguration>()?.Configure(optionsBuilder);
    }
}
