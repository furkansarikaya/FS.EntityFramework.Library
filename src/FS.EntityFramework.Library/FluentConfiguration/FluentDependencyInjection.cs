using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
    /// <para>
    /// Registers <see cref="IUnitOfWork{TContext}"/> (scoped). The first call also registers the untyped
    /// <see cref="IUnitOfWork"/> (the same instance as its <see cref="IUnitOfWork{TContext}"/>) and
    /// <see cref="DbContext"/> (resolving <typeparamref name="TContext"/>), with <c>TryAdd</c>: with several contexts the
    /// first configured one is the default, and domain repositories and <c>IDomainUnitOfWork</c> use it.
    /// </para>
    /// </remarks>
    public static IFSEntityFrameworkBuilder AddFSEntityFramework<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        // Clock used by audit, repositories, metrics and ID generators; replaceable by the application/tests
        services.TryAddSystemTimeProvider();

        // A unit of work per context; the first configured context is the default for the untyped IUnitOfWork and
        // DbContext (TryAdd: a second AddFSEntityFramework<TOther>() must not silently rebind them). The untyped
        // IUnitOfWork is the same instance as IUnitOfWork<TContext>, so both see one transaction state per scope.
        services.TryAddScoped<IUnitOfWork<TContext>>(provider =>
            new UnitOfWork<TContext>(provider.GetRequiredService<TContext>(), provider));
        services.TryAddScoped<IUnitOfWork>(provider => provider.GetRequiredService<IUnitOfWork<TContext>>());
        services.TryAddScoped<DbContext>(provider => provider.GetRequiredService<TContext>());

        // Register fluent configuration applier
        services.AddScoped<IFluentConfigurationApplier, FluentConfigurationApplier>();

        return new FSEntityFrameworkBuilder(services, typeof(TContext));
    }

    /// <summary>
    /// Completes the fluent configuration: attaches the library's interceptors and ID generation to the context
    /// registered with <c>AddDbContext</c>, <c>AddDbContextPool</c>, <c>AddDbContextFactory</c> or
    /// <c>AddPooledDbContextFactory</c>.
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <returns>The service collection for further configuration</returns>
    /// <remarks>
    /// <para>
    /// The library registers one EF Core options configuration (<see cref="IDbContextOptionsConfiguration{TContext}"/>)
    /// that adds a single stateless save interceptor to the options (after the interceptors of the
    /// <c>AddDbContext</c> options action, before those of <c>OnConfiguring</c>; the application's interceptors are
    /// left exactly as configured), and wraps the context registration so that every context resolved from the
    /// container remembers the DI scope that resolved it. The interceptor resolves the scoped
    /// <see cref="AuditInterceptor"/>, <see cref="DomainEventInterceptor"/> and <see cref="IdGenerationInterceptor"/>
    /// from that scope on every call, so pooled contexts stay pooled and singleton options never capture scoped
    /// services. Per-context library state (pending hard delete, recorded scope) is cleared when a pooled context
    /// goes back to the pool.
    /// </para>
    /// <para>
    /// Contexts created by <c>IDbContextFactory&lt;TContext&gt;.CreateDbContext()</c>, or with <c>new</c> from options
    /// resolved from the container, and singleton contexts (resolved from the root provider) have no recorded scope: for each save interceptor call and each generated key the
    /// library creates a new scope of the context's application service provider and disposes it right after, so
    /// audit, domain events (handlers run in that short-lived scope) and ID generation work as for resolved contexts,
    /// except that scoped services (for example a scoped current-user service) are fresh instances of that new scope.
    /// A context created with <c>new</c> from options built without the container (no application service provider)
    /// gets none of it: no audit values, no domain event dispatch, no ID generation (EF Core assigns random
    /// <see cref="Guid"/> keys; ULID and string keys must be set by the application).
    /// </para>
    /// <para>
    /// Calling <c>Build()</c> again for the same context type does not add anything twice: it refreshes the options
    /// configuration with the generators registered by then and keeps the single context wrapper.
    /// </para>
    /// <para>
    /// A context registered by implementation type (<c>AddDbContext</c>) stays a container-activated registration, so
    /// <c>ValidateOnBuild</c> still checks its constructor dependencies.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The context type is not registered, or <c>WithMultiTenancy()</c> has no tenant source.
    /// </exception>
    public static IServiceCollection Build(this IFSEntityFrameworkBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ConfigureDbContext(builder);
        return builder.Services;
    }

    // ===== MAIN CONFIGURATION METHODS =====

    /// <summary>
    /// Key of the inner registration that keeps a context registered by implementation type activated by the
    /// container (constructor selection and <c>ValidateOnBuild</c> exactly as registered).
    /// </summary>
    private static readonly object InnerRegistrationKey = new();

    /// <summary>
    /// Registers the options configuration and wraps the context registration (see <see cref="Build"/>). Idempotent.
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder containing service configuration</param>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The context type is the DbContext subclass the application registered; context types are reference types, so generic instantiations over them share canonical code, and its constructors are preserved for the container exactly as for EF Core's own AddDbContext.")]
    private static void ConfigureDbContext(IFSEntityFrameworkBuilder builder)
    {
        var services = builder.Services;
        var dbContextType = builder.DbContextType;

        if (services.Any(d => d.ServiceType == typeof(TenantOptions)) && !services.Any(d => d.ServiceType == typeof(Common.ITenantProvider)))
            throw new InvalidOperationException(
                "WithMultiTenancy() has no tenant source. Choose one: WithMultiTenancy().UsingTenantProvider<T>(), " +
                "UsingTenantResolver(...), or UsingClaim()/UsingHeader() from FS.EntityFramework.Library.AspNetCore.");

        var existingRegistration = services.LastOrDefault(x => x.ServiceType == dbContextType && !x.IsKeyedService);
        if (existingRegistration == null)
        {
            throw new InvalidOperationException(
                $"DbContext of type {dbContextType.Name} is not registered. " +
                "Register it with AddDbContext<T>() or AddDbContextPool<T>() before calling AddFSEntityFramework<T>().Build().");
        }

        // The context type whose options EF Core builds: TContext itself, or the implementation type of
        // AddDbContext<TContext, TImplementation>() / AddDbContextPool<TContext, TImplementation>() (EF Core then builds
        // DbContextOptions<TImplementation> and applies only IDbContextOptionsConfiguration<TImplementation>)
        var optionsContextType = FindOptionsContextType(services, dbContextType);

        // Options: interceptor bridge + state reset + ID generation, applied by EF Core for every way the options are
        // built. A second Build() replaces the library's configuration in place instead of adding another one.
        var configurationType = typeof(FSDbContextOptionsConfiguration<>).MakeGenericType(optionsContextType);
        var optionsConfigurationType = typeof(IDbContextOptionsConfiguration<>).MakeGenericType(optionsContextType);
        var configuration = new ServiceDescriptor(
            optionsConfigurationType,
            Activator.CreateInstance(configurationType, GetGeneratedKeyTypes(services), GetLoggingLifetime(services),
                ConvertsSoftDeletes(services), GetConcurrencyOptions(services))!);
        var existingConfiguration = services.FirstOrDefault(d =>
            d.ServiceType == optionsConfigurationType && !d.IsKeyedService && d.ImplementationInstance?.GetType() == configurationType);
        if (existingConfiguration != null)
            services[services.IndexOf(existingConfiguration)] = configuration;
        else
            services.Add(configuration);

        services.TryAddTransient<DbContextScopeTracker>();

        // Pooled registrations restore EF Core's snapshot of the cascade timing on every lease: the deferral is set
        // again per lease (the registration wrappers below and the pooled IDbContextFactory)
        var deferPerLease = ConvertsSoftDeletes(services) && IsPooled(services, optionsContextType);
        if (deferPerLease)
            DecoratePooledFactory(services, optionsContextType);

        // Context: same registration (lifetime, pooling, activation), plus the scope that resolved it. With a separate
        // implementation type its own registration (EF Core adds one) is wrapped too, so resolving either type works.
        WrapContextRegistration(services, existingRegistration, optionsContextType, deferPerLease);
        if (optionsContextType != dbContextType &&
            services.LastOrDefault(x => x.ServiceType == optionsContextType && !x.IsKeyedService) is { } implementationRegistration)
            WrapContextRegistration(services, implementationRegistration, optionsContextType, deferPerLease);
    }

    /// <summary>
    /// The context type of the <c>DbContextOptions&lt;T&gt;</c> the container builds for <paramref name="contextType"/>:
    /// the type itself when its options are registered, otherwise the one registered subtype (the implementation type
    /// of <c>AddDbContext&lt;TContext, TImplementation&gt;()</c> or <c>AddDbContextPool&lt;TContext, TImplementation&gt;()</c>).
    /// Without registered options (a context created by an application factory) the type itself; resolving it is then
    /// verified (<see cref="EnsureLibraryOptionsApplied"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">Several subtypes have registered options.</exception>
    private static Type FindOptionsContextType(IServiceCollection services, Type contextType)
    {
        bool IsOptionsOf(ServiceDescriptor d, Type t) => !d.IsKeyedService && d.ServiceType.IsGenericType &&
            d.ServiceType.GetGenericTypeDefinition() == typeof(DbContextOptions<>) && d.ServiceType.GenericTypeArguments[0] == t;

        if (services.Any(d => IsOptionsOf(d, contextType)))
            return contextType;

        var candidates = services
            .Where(d => !d.IsKeyedService && d.ServiceType.IsGenericType && d.ServiceType.GetGenericTypeDefinition() == typeof(DbContextOptions<>))
            .Select(d => d.ServiceType.GenericTypeArguments[0])
            .Where(t => t != contextType && contextType.IsAssignableFrom(t))
            .Distinct()
            .ToList();

        return candidates.Count switch
        {
            0 => contextType,
            1 => candidates[0],
            _ => throw new InvalidOperationException(
                $"{contextType.Name} has several registered implementation types ({string.Join(", ", candidates.Select(t => t.Name))}), " +
                $"so FS.EntityFramework.Library cannot tell whose options to configure. Call AddFSEntityFramework<T>() for the " +
                "implementation type you resolve, or register the context with a single type argument.")
        };
    }

    /// <summary>Wraps one context registration with <see cref="ContextRegistrationWrapper"/>. Idempotent.</summary>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The context type is the DbContext subclass the application registered; context types are reference types, so generic instantiations over them share canonical code, and its constructors are preserved for the container exactly as for EF Core's own AddDbContext.")]
    private static void WrapContextRegistration(IServiceCollection services, ServiceDescriptor existingRegistration, Type optionsContextType, bool deferPerLease)
    {
        var contextType = existingRegistration.ServiceType;
        if (existingRegistration.ImplementationFactory?.Target is ContextRegistrationWrapper registered)
        {
            registered.DeferCascades = deferPerLease;
            return;
        }

        var index = services.IndexOf(existingRegistration);
        var optionsType = typeof(DbContextOptions<>).MakeGenericType(optionsContextType);
        ContextRegistrationWrapper wrapper;
        if (existingRegistration.ImplementationType != null)
        {
            // Keep the container's own activation (and ValidateOnBuild) through a keyed inner registration
            services.Add(new ServiceDescriptor(contextType, InnerRegistrationKey, existingRegistration.ImplementationType, existingRegistration.Lifetime));
            wrapper = new ContextRegistrationWrapper(sp => sp.GetRequiredKeyedService(contextType, InnerRegistrationKey), existingRegistration.Lifetime, optionsType,
                verifyOptions: !AlwaysReceivesContainerOptions(existingRegistration.ImplementationType) ||
                               !ContainerOptionsAreBuiltByEfCore(services, optionsContextType));
        }
        else if (existingRegistration.ImplementationFactory != null)
        {
            // EF Core's own factories (pool lease, IDbContextFactory, the implementation type's alias) use the
            // container's options
            var factory = existingRegistration.ImplementationFactory;
            wrapper = new ContextRegistrationWrapper(factory, existingRegistration.Lifetime, optionsType,
                verifyOptions: factory.Method.DeclaringType?.Assembly != typeof(DbContext).Assembly);
        }
        else
        {
            var instance = existingRegistration.ImplementationInstance!;
            wrapper = new ContextRegistrationWrapper(_ => instance, existingRegistration.Lifetime, optionsType, verifyOptions: true);
        }

        wrapper.DeferCascades = deferPerLease;
        services[index] = new ServiceDescriptor(contextType, wrapper.Create, existingRegistration.Lifetime);
    }

    /// <summary>
    /// Whether <paramref name="contextType"/> is registered with a context pool (<c>AddDbContextPool</c>,
    /// <c>AddPooledDbContextFactory</c>): EF Core then registers its pool service for the type. Matched by name, because
    /// the pool type is internal to EF Core.
    /// </summary>
    internal static bool IsPooled(IServiceCollection services, Type contextType) =>
        services.Any(d => !d.IsKeyedService && d.ServiceType.IsGenericType &&
                          d.ServiceType.GetGenericTypeDefinition().FullName == "Microsoft.EntityFrameworkCore.Internal.IDbContextPool`1" &&
                          d.ServiceType.GenericTypeArguments[0] == contextType);

    /// <summary>
    /// Replaces the <c>IDbContextFactory&lt;TContext&gt;</c> registration (if any) with
    /// <see cref="CascadeDeferringDbContextFactory{TContext}"/> around the original one, which stays registered under a
    /// private key. Idempotent.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The context type is the DbContext subclass the application registered; context types are reference types, so generic instantiations over them share canonical code, and its constructors are preserved for the container exactly as for EF Core's own AddDbContext.")]
    [UnconditionalSuppressMessage("Trimming", "IL2071", Justification = "The context type is the DbContext subclass the application registered; context types are reference types, so generic instantiations over them share canonical code, and its constructors are preserved for the container exactly as for EF Core's own AddDbContext.")]
    private static void DecoratePooledFactory(IServiceCollection services, Type contextType)
    {
        var factoryType = typeof(IDbContextFactory<>).MakeGenericType(contextType);
        var registration = services.LastOrDefault(d => d.ServiceType == factoryType && !d.IsKeyedService);
        if (registration == null || registration.ImplementationFactory?.Target is PooledFactoryDecoration)
            return;

        var key = new object();
        services.Add(registration.ImplementationType != null
            ? new ServiceDescriptor(factoryType, key, registration.ImplementationType, registration.Lifetime)
            : registration.ImplementationFactory != null
                ? new ServiceDescriptor(factoryType, key, (sp, _) => registration.ImplementationFactory(sp), registration.Lifetime)
                : new ServiceDescriptor(factoryType, key, registration.ImplementationInstance!));
        var decoration = new PooledFactoryDecoration(factoryType, key,
            typeof(CascadeDeferringDbContextFactory<>).MakeGenericType(contextType));
        services[services.IndexOf(registration)] = new ServiceDescriptor(factoryType, decoration.Create, registration.Lifetime);
    }

    private sealed class PooledFactoryDecoration(Type factoryType, object key,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type decoratorType)
    {
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(CascadeDeferringDbContextFactory<>))]
        public object Create(IServiceProvider serviceProvider) =>
            Activator.CreateInstance(decoratorType, serviceProvider.GetRequiredKeyedService(factoryType, key))!;
    }

    /// <summary>
    /// Factory of the wrapped context registration: creates the context exactly as the original registration would
    /// (its factory, for example the pool lease of <c>AddDbContextPool</c>; its instance; or container activation of
    /// its implementation type) and records the scope that resolved it (not for singleton contexts, which are
    /// resolved from the root provider).
    /// </summary>
    /// <remarks>
    /// Whether the context's options really contain the library's configuration can only be read from its internal
    /// services, which initializes the context (<c>OnConfiguring</c>, EF Core's service scope) even when the request never
    /// uses it. That check (<paramref name="verifyOptions"/>) therefore only runs for registrations that may build
    /// options outside the container: application factories, instances, and types without a
    /// <c>DbContextOptions</c> constructor parameter. Contexts from <c>AddDbContext</c>, <c>AddDbContextPool</c> and
    /// <c>AddDbContextFactory</c> are not initialized by the wrapper; for them the container's
    /// <c>DbContextOptions&lt;TContext&gt;</c> (<paramref name="optionsType"/>) is checked instead, which catches a
    /// library configuration removed after <c>Build()</c> (<c>RemoveDbContext&lt;TContext&gt;(removeConfigurationOnly: true)</c>).
    /// </remarks>
    private sealed class ContextRegistrationWrapper(Func<IServiceProvider, object> create, ServiceLifetime lifetime, Type optionsType, bool verifyOptions)
    {
        /// <summary>Whether every lease gets the deferred cascade timing (pooled registrations that convert deletes).</summary>
        public bool DeferCascades { get; set; }

        public object Create(IServiceProvider serviceProvider)
        {
            var context = create(serviceProvider);
            if (context is DbContext dbContext)
            {
                if (verifyOptions)
                    EnsureLibraryOptionsApplied(dbContext, serviceProvider);
                else if (serviceProvider.GetService(optionsType) is IDbContextOptions containerOptions)
                    EnsureContainerOptionsConfigured(dbContext, containerOptions, serviceProvider);

                // EF Core restored the pool's snapshot (Immediate) for this lease
                if (DeferCascades)
                    CascadeDeferral.Apply(dbContext);

                // A new lease or instance starts without library state (also covers UseInternalServiceProvider, where
                // the pool reset service of the library is not registered)
                Extensions.DbContextSoftDeleteExtensions.ClearState(dbContext);
                Extensions.DbContextTenantExtensions.Clear(dbContext);

                // A singleton context is resolved from the root provider, which has no scope to record: it is served
                // like a factory-created context (a short-lived scope per call)
                if (lifetime == ServiceLifetime.Singleton)
                    return context;

                var tracker = serviceProvider.GetService<DbContextScopeTracker>();
                if (tracker != null)
                    tracker.Track(dbContext, serviceProvider);
                else
                    DbContextServiceScopes.Attach(dbContext, serviceProvider);
            }

            return context;
        }
    }

    /// <summary>
    /// Whether container activation of <paramref name="contextType"/> always passes the container's options: every
    /// public constructor takes a <c>DbContextOptions</c> parameter.
    /// </summary>
    private static bool AlwaysReceivesContainerOptions([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type contextType)
    {
        var constructors = contextType.GetConstructors();
        return constructors.Length > 0 && constructors.All(c =>
            c.GetParameters().Any(p => typeof(DbContextOptions).IsAssignableFrom(p.ParameterType)));
    }

    /// <summary>
    /// Whether the container's <c>DbContextOptions&lt;TContext&gt;</c> is built by EF Core (<c>AddDbContext</c>,
    /// <c>AddDbContextPool</c>, <c>AddDbContextFactory</c>), which applies the library's options configuration; an
    /// options instance or factory registered by the application may not contain it.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The context type is the DbContext subclass the application registered; context types are reference types, so generic instantiations over them share canonical code, and its constructors are preserved for the container exactly as for EF Core's own AddDbContext.")]
    private static bool ContainerOptionsAreBuiltByEfCore(IServiceCollection services, Type contextType)
    {
        var optionsType = typeof(DbContextOptions<>).MakeGenericType(contextType);
        var registration = services.LastOrDefault(d => d.ServiceType == optionsType && !d.IsKeyedService);
        return registration?.ImplementationFactory?.Method.DeclaringType?.Assembly == typeof(DbContext).Assembly;
    }

    /// <summary>
    /// A registration factory that creates the context from options it built itself (not from the container's
    /// <c>DbContextOptions&lt;TContext&gt;</c>) bypasses the options configuration, so audit, soft delete conversion, domain events, ID
    /// generation and optimistic concurrency would silently not run. That fails here, at resolution, when any of them
    /// is configured.
    /// </summary>
    private static void EnsureLibraryOptionsApplied(DbContext context, IServiceProvider serviceProvider)
    {
        if (HasLibraryInterceptor(context.GetService<IDbContextOptions>()) || !LibraryFeatureConfigured(serviceProvider))
            return;

        var contextType = context.GetType().Name;
        throw new InvalidOperationException(
            $"The {contextType} instance was created with options that did not come from the service container, so " +
            "FS.EntityFramework.Library cannot apply audit, soft delete, domain events, the outbox, ID generation, optimistic concurrency " +
            "or the tenant write checks " +
            "to it (they would silently not run). In the registration factory, use the container's options, " +
            "for example " +
            $"sp => new {contextType}(sp.GetRequiredService<DbContextOptions<{contextType}>>()), or register the " +
            "context with AddDbContext, AddDbContextPool or AddDbContextFactory.");
    }

    /// <summary>
    /// The container's options of a context registered with <c>AddDbContext</c>, <c>AddDbContextPool</c> or
    /// <c>AddDbContextFactory</c> lack the library's configuration although a feature is configured: it was removed
    /// after <c>Build()</c>, for example by <c>RemoveDbContext&lt;TContext&gt;(removeConfigurationOnly: true)</c>.
    /// Reads only the options, so the context is not initialized.
    /// </summary>
    private static void EnsureContainerOptionsConfigured(DbContext context, IDbContextOptions options, IServiceProvider serviceProvider)
    {
        if (HasLibraryInterceptor(options) || !LibraryFeatureConfigured(serviceProvider))
            return;

        var contextType = context.GetType().Name;
        throw new InvalidOperationException(
            $"The options of {contextType} in the service container do not contain the FS.EntityFramework.Library " +
            "configuration, so audit, soft delete (deletes would be physical), domain events, domain validation, the outbox, ID generation, optimistic " +
            "concurrency or the tenant write checks would silently not run. " +
            "It was probably removed after Build(), for example by RemoveDbContext<" + contextType +
            ">(removeConfigurationOnly: true). Register the context again and call AddFSEntityFramework<" + contextType +
            ">()...Build() afterwards.");
    }

    private static bool HasLibraryInterceptor(IDbContextOptions options) =>
        options.FindExtension<CoreOptionsExtension>()?.Interceptors?.Any(i => i is ScopedSaveChangesInterceptor) == true;

    private static bool LibraryFeatureConfigured(IServiceProvider serviceProvider)
    {
        var isService = serviceProvider.GetService<IServiceProviderIsService>();
        return isService != null &&
               (isService.IsService(typeof(AuditInterceptor)) ||
                isService.IsService(typeof(SoftDeleteInterceptor)) ||
                isService.IsService(typeof(DomainEventInterceptor)) ||
                isService.IsService(typeof(Domain.DomainValidationEnabled)) ||
                isService.IsService(typeof(IdGenerationInterceptor)) ||
                isService.IsService(typeof(Outbox.OutboxWriter)) ||
                isService.IsService(typeof(ConcurrencyOptions)) ||
                isService.IsService(typeof(TenantOptions)));
    }

    /// <summary>
    /// Whether deletes of <c>ISoftDelete</c> entities are converted on save (<c>WithSoftDelete()</c> or
    /// <c>WithAudit()</c>).
    /// </summary>
    private static bool ConvertsSoftDeletes(IServiceCollection services) =>
        services.Any(d => d.ServiceType == typeof(Interceptors.SoftDeleteInterceptor) ||
                          d.ServiceType == typeof(Interceptors.AuditInterceptor));

    /// <summary>
    /// Returns the lifetime of the registered <see cref="IDbContextLoggingConfiguration"/>, or <see langword="null"/>.
    /// </summary>
    private static ServiceLifetime? GetLoggingLifetime(IServiceCollection services) =>
        services.LastOrDefault(d => d.ServiceType == typeof(IDbContextLoggingConfiguration) && !d.IsKeyedService)?.Lifetime;

    private static ConcurrencyOptions? GetConcurrencyOptions(IServiceCollection services) =>
        services.LastOrDefault(d => d.ServiceType == typeof(ConcurrencyOptions) && !d.IsKeyedService)?.ImplementationInstance as ConcurrencyOptions;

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
