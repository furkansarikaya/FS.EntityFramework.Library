using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Main entry point for fluent configuration of FS.EntityFramework.Library services
/// </summary>
public static class FluentDependencyInjection
{
    // ===== PUBLIC ENTRY POINTS =====

    /// <summary>
    /// Adds FS.EntityFramework.Library services with fluent configuration support
    /// </summary>
    /// <typeparam name="TContext">The DbContext type</typeparam>
    /// <param name="services">The service collection</param>
    /// <returns>The fluent configuration builder for further configuration</returns>
    /// <remarks>
    /// Registers <see cref="TimeProvider.System"/> as <see cref="TimeProvider"/> unless one is already registered.
    /// Register your own <see cref="TimeProvider"/> (before or after this call, with <c>AddSingleton</c>) to control
    /// every timestamp and duration the library produces.
    /// </remarks>
    public static IFSEntityFrameworkBuilder AddFSEntityFramework<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        // Clock used by audit, repositories, metrics and ID generators; replaceable by the application/tests
        services.TryAddSystemTimeProvider();

        // Register core Unit of Work
        services.AddScoped<IUnitOfWork, UnitOfWork>(provider =>
        {
            var context = provider.GetRequiredService<TContext>();
            return new UnitOfWork(context, provider);
        });

        // Register fluent configuration applier
        services.AddScoped<IFluentConfigurationApplier, FluentConfigurationApplier>();

        return new FSEntityFrameworkBuilder(services, typeof(TContext));
    }

    /// <summary>
    /// Completes the fluent configuration: attaches the library's interceptors and ID generation to the context
    /// registered with <c>AddDbContext</c>, <c>AddDbContextPool</c> or <c>AddDbContextFactory</c>.
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <returns>The service collection for further configuration</returns>
    /// <remarks>
    /// <para>
    /// The library adds an EF Core options configuration (<see cref="IDbContextOptionsConfiguration{TContext}"/>) that
    /// appends stateless interceptors to the options, and wraps the context registration so that every resolved
    /// context remembers the DI scope that resolved it. The interceptors resolve the scoped
    /// <see cref="AuditInterceptor"/>, <see cref="DomainEventInterceptor"/> and <see cref="IdGenerationInterceptor"/>
    /// from that scope on every call, so pooled contexts (<c>AddDbContextPool</c>) stay pooled and singleton options
    /// never capture scoped services.
    /// </para>
    /// <para>
    /// Contexts that are not resolved from the container as the context type (created with
    /// <c>new</c>, or with <c>IDbContextFactory&lt;TContext&gt;.CreateDbContext()</c>) are not intercepted, as in 10.x.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The context type is not registered.</exception>
    public static IServiceCollection Build(this IFSEntityFrameworkBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ConfigureDbContext(builder);
        return builder.Services;
    }

    // ===== MAIN CONFIGURATION METHODS =====

    /// <summary>
    /// Registers the options configuration and wraps the context registration (see <see cref="Build"/>).
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder containing service configuration</param>
    private static void ConfigureDbContext(IFSEntityFrameworkBuilder builder)
    {
        var dbContextType = builder.DbContextType;

        var existingRegistration = builder.Services.LastOrDefault(x => x.ServiceType == dbContextType && !x.IsKeyedService);
        if (existingRegistration == null)
        {
            throw new InvalidOperationException(
                $"DbContext of type {dbContextType.Name} is not registered. " +
                "Register it with AddDbContext<T>() or AddDbContextPool<T>() before calling AddFSEntityFramework<T>().Build().");
        }

        // Options: interceptors + ID generation, applied by EF Core for every way the options are built
        var configurationType = typeof(FSDbContextOptionsConfiguration<>).MakeGenericType(dbContextType);
        var optionsConfigurationType = typeof(IDbContextOptionsConfiguration<>).MakeGenericType(dbContextType);
        builder.Services.AddSingleton(optionsConfigurationType,
            Activator.CreateInstance(configurationType, GetGeneratedKeyTypes(builder.Services))!);

        // Context: same registration (lifetime, pooling, activation), plus the scope that resolved it
        var index = builder.Services.IndexOf(existingRegistration);
        builder.Services[index] = new ServiceDescriptor(
            dbContextType,
            serviceProvider =>
            {
                var context = CreateFromRegistration(existingRegistration, serviceProvider);
                if (context is DbContext dbContext)
                    DbContextServiceScopes.Attach(dbContext, serviceProvider);
                return context;
            },
            existingRegistration.Lifetime);
    }

    /// <summary>
    /// Creates the context exactly as the original registration would: its factory (for example the pool lease of
    /// <c>AddDbContextPool</c>), its instance, or its implementation type activated by the container's rules.
    /// </summary>
    private static object CreateFromRegistration(ServiceDescriptor registration, IServiceProvider serviceProvider)
    {
        if (registration.ImplementationFactory != null)
            return registration.ImplementationFactory(serviceProvider);

        if (registration.ImplementationInstance != null)
            return registration.ImplementationInstance;

        return ActivatorUtilities.CreateInstance(serviceProvider, registration.ImplementationType!);
    }

    /// <summary>
    /// Returns the key types for which an <see cref="IIdGenerator{TKey}"/> is registered, provided the ID generation
    /// interceptor is registered too (<c>WithIdGeneration()</c>, <c>WithGuidV7()</c>, <c>WithUlid()</c>).
    /// </summary>
    private static IReadOnlySet<Type> GetGeneratedKeyTypes(IServiceCollection services)
    {
        if (!services.Any(d => d.ServiceType == typeof(IdGenerationInterceptor)))
            return new HashSet<Type>();

        return services
            .Where(d => d.ServiceType.IsGenericType && d.ServiceType.GetGenericTypeDefinition() == typeof(IIdGenerator<>))
            .Select(d => d.ServiceType.GetGenericArguments()[0])
            .ToHashSet();
    }
}
