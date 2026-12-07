using FS.EntityFramework.Library.Interceptors;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Additional configuration extensions for advanced scenarios
/// </summary>
public static class ConfigurationExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TInterceptor"/> and attaches it to every <c>TContext</c> of this builder.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ServiceLifetime.Singleton"/>: any EF Core interceptor kind (save changes, command, connection,
    /// transaction, materialization...). One instance is added to the context options, right after the library's save
    /// interceptor bridge.
    /// </para>
    /// <para>
    /// <see cref="ServiceLifetime.Scoped"/> (default) and <see cref="ServiceLifetime.Transient"/>: save changes
    /// interceptors only (<see cref="ISaveChangesInterceptor"/>), because EF Core options can only hold shared
    /// instances. The library's bridge resolves the interceptor for each call from the scope that resolved the
    /// context and runs it after the library's own interceptors (audit, soft delete, domain events, ID generation),
    /// in registration order. Another interceptor kind with these lifetimes throws <see cref="ArgumentException"/>:
    /// register it as a singleton.
    /// </para>
    /// <para>
    /// An interceptor whose type is already among the context's interceptors (added in <c>AddDbContext</c>) is not
    /// added again. Registering a library interceptor type (<see cref="AuditInterceptor"/>,
    /// <see cref="DomainEventInterceptor"/>, <see cref="IdGenerationInterceptor"/>) only registers the service: the
    /// bridge already runs it. Before 11.0 this method only registered the service and the interceptor never ran.
    /// </para>
    /// </remarks>
    /// <typeparam name="TInterceptor">The interceptor type, registered as itself.</typeparam>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="serviceLifetime">The service lifetime for the interceptor</param>
    /// <returns>The builder for method chaining</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="serviceLifetime"/> is scoped or transient and <typeparamref name="TInterceptor"/> is not only a
    /// save changes interceptor.
    /// </exception>
    public static IFSEntityFrameworkBuilder WithInterceptor<TInterceptor>(
        this IFSEntityFrameworkBuilder builder,
        ServiceLifetime serviceLifetime = ServiceLifetime.Scoped)
        where TInterceptor : class, IInterceptor
    {
        var type = typeof(TInterceptor);
        var libraryInterceptor = type == typeof(AuditInterceptor) || type == typeof(DomainEventInterceptor) ||
                                 type == typeof(IdGenerationInterceptor);

        if (!libraryInterceptor && serviceLifetime != ServiceLifetime.Singleton)
        {
            var kinds = type.GetInterfaces()
                .Where(i => i != typeof(IInterceptor) && typeof(IInterceptor).IsAssignableFrom(i))
                .ToList();
            if (!kinds.Contains(typeof(ISaveChangesInterceptor)) || kinds.Count > 1)
                throw new ArgumentException(
                    $"{type.Name} cannot be registered as {serviceLifetime}: only save changes interceptors " +
                    $"(ISaveChangesInterceptor) can be scoped or transient, because EF Core options hold shared instances. " +
                    $"Register it with WithInterceptor<{type.Name}>(ServiceLifetime.Singleton).",
                    nameof(serviceLifetime));
        }

        builder.Services.RemoveAll(type);
        builder.Services.Add(new ServiceDescriptor(type, type, serviceLifetime));

        if (!libraryInterceptor)
        {
            var existing = builder.Services.Where(d => d.ServiceType == typeof(FSInterceptorRegistration) &&
                                                       d.ImplementationInstance is FSInterceptorRegistration r &&
                                                       r.ContextType == builder.DbContextType && r.InterceptorType == type)
                .ToList();
            foreach (var descriptor in existing)
                builder.Services.Remove(descriptor);
            builder.Services.AddSingleton(new FSInterceptorRegistration(builder.DbContextType, type, serviceLifetime));
        }

        return builder;
    }

    /// <summary>
    /// Adds custom services to the configuration
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="configureServices">Action to configure additional services</param>
    /// <returns>The builder for method chaining</returns>
    public static IFSEntityFrameworkBuilder WithServices(
        this IFSEntityFrameworkBuilder builder,
        Action<IServiceCollection> configureServices)
    {
        configureServices(builder.Services);
        return builder;
    }

    /// <summary>
    /// Conditionally configures the builder based on a predicate
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="condition">The condition to check</param>
    /// <param name="configure">Action to configure if condition is true</param>
    /// <returns>The builder for method chaining</returns>
    public static IFSEntityFrameworkBuilder When(
        this IFSEntityFrameworkBuilder builder,
        bool condition,
        Action<IFSEntityFrameworkBuilder> configure)
    {
        if (condition)
        {
            configure(builder);
        }
        return builder;
    }

    /// <summary>
    /// Conditionally configures the builder based on a predicate function
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="condition">The condition function to check</param>
    /// <param name="configure">Action to configure if condition is true</param>
    /// <returns>The builder for method chaining</returns>
    public static IFSEntityFrameworkBuilder When(
        this IFSEntityFrameworkBuilder builder,
        Func<IFSEntityFrameworkBuilder, bool> condition,
        Action<IFSEntityFrameworkBuilder> configure)
    {
        if (condition(builder))
        {
            configure(builder);
        }
        return builder;
    }
}