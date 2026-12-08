using FS.EntityFramework.Library.Infrastructure;
using System.Diagnostics.CodeAnalysis;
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
    /// added again. If <typeparamref name="TInterceptor"/> is already registered (by the application, for example with
    /// a factory, or by an earlier call), that registration is kept and only attached, with its own lifetime
    /// (<paramref name="serviceLifetime"/> is then ignored). Before 11.0 this method only registered the service and
    /// the interceptor never ran.
    /// </para>
    /// <para>
    /// Ordering across lifetimes: the bridge (library interceptors, then scoped and transient ones in registration
    /// order) always runs first, then the singleton ones in registration order, whatever order the
    /// <c>WithInterceptor</c> calls were made in. An interceptor registered for a base context type also runs for
    /// contexts derived from it, whatever its lifetime.
    /// </para>
    /// <para>
    /// The library's own interceptors are not registered with this method: they are enabled with
    /// <c>WithAudit()</c>, <c>WithSoftDelete()</c>, <c>WithDomainEvents()</c> and <c>WithIdGeneration()</c>, which also
    /// register what they depend on. Passing one of them (or any other type of the library) throws
    /// <see cref="ArgumentException"/> naming the method to use.
    /// </para>
    /// </remarks>
    /// <typeparam name="TInterceptor">The interceptor type, registered as itself.</typeparam>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="serviceLifetime">The service lifetime for the interceptor</param>
    /// <returns>The builder for method chaining</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="serviceLifetime"/> is scoped or transient and <typeparamref name="TInterceptor"/> is not only a
    /// save changes interceptor; or <typeparamref name="TInterceptor"/> is one of the library's interceptors.
    /// </exception>
    public static IFSEntityFrameworkBuilder WithInterceptor<[DynamicallyAccessedMembers(TrimAnnotations.Interceptor)] TInterceptor>(
        this IFSEntityFrameworkBuilder builder,
        ServiceLifetime serviceLifetime = ServiceLifetime.Scoped)
        where TInterceptor : class, IInterceptor
    {
        ArgumentNullException.ThrowIfNull(builder);
        var type = typeof(TInterceptor);
        if (type.Assembly == typeof(AuditInterceptor).Assembly)
        {
            // Registering a library interceptor as a plain type replaced the factory registration of WithAudit()
            // (which supplies the user provider) and broke every save
            var method = type == typeof(AuditInterceptor) ? "WithAudit()"
                : type == typeof(SoftDeleteInterceptor) ? "WithSoftDelete()"
                : type == typeof(DomainEventInterceptor) ? "WithDomainEvents()"
                : type == typeof(IdGenerationInterceptor) ? "WithIdGeneration()"
                : null;
            throw new ArgumentException(
                method != null
                    ? $"{type.Name} is one of the library's interceptors: enable it with {method} instead of WithInterceptor<{type.Name}>()."
                    : $"{type.Name} is part of the library and is configured by it: it cannot be registered with WithInterceptor<{type.Name}>().",
                nameof(TInterceptor));
        }

        // A registration of the type that already exists (the application's own, for example a factory that passes
        // constructor arguments, or an earlier WithInterceptor<T>() call) is kept as it is and only attached: the
        // container resolves it, so its lifetime is the one that counts
        var registered = builder.Services.LastOrDefault(d => d.ServiceType == type && !d.IsKeyedService);
        if (registered != null)
            serviceLifetime = registered.Lifetime;

        if (serviceLifetime != ServiceLifetime.Singleton)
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

        if (registered == null)
            builder.Services.Add(new ServiceDescriptor(type, type, serviceLifetime));

        // One attachment per context type and interceptor type
        var existing = builder.Services.Where(d => d.ServiceType == typeof(FSInterceptorRegistration) &&
                                                   d.ImplementationInstance is FSInterceptorRegistration r &&
                                                   r.ContextType == builder.DbContextType && r.InterceptorType == type)
            .ToList();
        foreach (var descriptor in existing)
            builder.Services.Remove(descriptor);
        builder.Services.AddSingleton(new FSInterceptorRegistration(builder.DbContextType, type, serviceLifetime));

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