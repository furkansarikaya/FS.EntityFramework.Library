using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.ValueGeneration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Options configuration that <c>Build()</c> registers (once, as a singleton) for the configured context type.
/// EF Core applies it whenever it builds the context options, for <c>AddDbContext</c>, <c>AddDbContextPool</c> and
/// <c>AddDbContextFactory</c> alike, after the application's own options action and before <c>OnConfiguring</c>.
/// </summary>
/// <typeparam name="TContext">The context type.</typeparam>
/// <param name="generatedKeyTypes">Key types with a registered <c>IIdGenerator&lt;TKey&gt;</c>.</param>
/// <param name="deferCascades">
/// Whether deletes are converted into soft deletes (<c>WithSoftDelete()</c> or <c>WithAudit()</c>), so cascade and
/// orphan deletion are deferred to <c>SaveChanges</c> (see <see cref="FSChangeTrackerFactory"/>).
/// </param>
/// <param name="loggingLifetime">
/// Lifetime of the registered <see cref="IDbContextLoggingConfiguration"/> (<c>WithDetailedLogging()</c>), or
/// <see langword="null"/> when none is registered.
/// </param>
/// <param name="concurrencyOptions">
/// The <c>WithOptimisticConcurrency()</c> options, or <see langword="null"/> when the feature is off; captured once.
/// </param>
/// <remarks>
/// Everything it adds is stateless and safe to share across scopes (options may be singletons). It only adds to the
/// options and never rebuilds the interceptor list, so the application's interceptors stay exactly as configured.
/// </remarks>
internal sealed class FSDbContextOptionsConfiguration<TContext>(IReadOnlySet<Type> generatedKeyTypes, ServiceLifetime? loggingLifetime, bool deferCascades, ConcurrencyOptions? concurrencyOptions)
    : IDbContextOptionsConfiguration<TContext>
    where TContext : DbContext
{
    private static readonly ScopedSaveChangesInterceptor SaveChangesInterceptor = new();

    /// <summary>
    /// Gets the key types with a registered generator.
    /// </summary>
    internal IReadOnlySet<Type> GeneratedKeyTypes { get; } = generatedKeyTypes;

    private readonly OptimisticConcurrencyOptionsExtension? _concurrency =
        concurrencyOptions == null ? null : new OptimisticConcurrencyOptionsExtension(concurrencyOptions);

    /// <inheritdoc />
    public void Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
    {
        var infrastructure = (IDbContextOptionsBuilderInfrastructure)optionsBuilder;

        // The library's save interceptor bridge, exactly once (AddInterceptors appends)
        var interceptors = optionsBuilder.Options.FindExtension<CoreOptionsExtension>()?.Interceptors;
        if (interceptors == null || !interceptors.Any(i => i is ScopedSaveChangesInterceptor))
            optionsBuilder.AddInterceptors(SaveChangesInterceptor);

        // Singleton WithInterceptor<T>() interceptors, right after the bridge, unless the application added one of
        // the same type itself (scoped and transient ones are run by the bridge)
        foreach (var registration in serviceProvider.GetServices<FSInterceptorRegistration>())
        {
            // Same matching as the bridge for scoped ones: a registration for a base context type applies to derived ones
            if (registration.Lifetime != ServiceLifetime.Singleton || !registration.ContextType.IsAssignableFrom(typeof(TContext)))
                continue;

            var current = optionsBuilder.Options.FindExtension<CoreOptionsExtension>()?.Interceptors;
            if (current == null || !current.Any(i => i.GetType() == registration.InterceptorType))
                optionsBuilder.AddInterceptors((IInterceptor)serviceProvider.GetRequiredService(registration.InterceptorType));
        }

        // WithOptimisticConcurrency() translation, after the bridge and the singleton interceptors so that any of them
        // can still suppress the conflict
        if (_concurrency is { TranslateConcurrencyExceptions: true })
            optionsBuilder.AddInterceptors(ConcurrencyTranslationInterceptor.Instance);

        // Per-context state reset for pooled contexts
        // (and, with soft delete conversion, cascade/orphan deletion deferred to SaveChanges)
        if (optionsBuilder.Options.FindExtension<FSContextOptionsExtension>() == null)
            infrastructure.AddOrUpdateExtension(new FSContextOptionsExtension(deferCascades));

        // Keys generated on Add() by the registered IIdGenerator<TKey> (provider-agnostic model convention)
        if (GeneratedKeyTypes.Count > 0)
            infrastructure.AddOrUpdateExtension(new IdGenerationOptionsExtension(GeneratedKeyTypes));

        if (_concurrency != null)
            infrastructure.AddOrUpdateExtension(_concurrency);

        // WithMultiTenancy(): tenant filter and tenant concurrency token by convention, and the model check before the
        // first query (a model without the filter must not return every tenant's rows)
        if (serviceProvider.GetService<TenantOptions>() != null)
        {
            infrastructure.AddOrUpdateExtension(MultiTenancyOptionsExtension.Instance);
            var current = optionsBuilder.Options.FindExtension<CoreOptionsExtension>()?.Interceptors;
            if (current == null || !current.Contains(TenantModelValidationInterceptor.Instance))
                optionsBuilder.AddInterceptors(TenantModelValidationInterceptor.Instance);
        }

        // WithDetailedLogging(): resolved directly unless a scoped/transient implementation was registered, which
        // then gets a short-lived scope (valid for singleton options under scope validation)
        switch (loggingLifetime)
        {
            case null:
                break;
            case ServiceLifetime.Singleton:
                serviceProvider.GetService<IDbContextLoggingConfiguration>()?.Configure(optionsBuilder);
                break;
            default:
                using (var scope = serviceProvider.CreateScope())
                    scope.ServiceProvider.GetService<IDbContextLoggingConfiguration>()?.Configure(optionsBuilder);
                break;
        }
    }
}
