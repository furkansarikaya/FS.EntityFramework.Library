using FS.EntityFramework.Library.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Interceptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Extension methods for configuring domain events
/// </summary>
public static class DomainEventExtensions
{
    /// <summary>
    /// Adds domain event support to the service collection
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddDomainEvents(this IServiceCollection services)
    {
        services.TryAddSystemTimeProvider();
        services.AddScoped<IDomainEventDispatcher, DomainEventDispatcher>();
        services.AddScoped<DomainEventInterceptor>();
        return services;
    }

    /// <summary>
    /// Adds domain event support with custom dispatcher
    /// </summary>
    /// <typeparam name="TDispatcher">Custom dispatcher implementation</typeparam>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddDomainEvents<[DynamicallyAccessedMembers(TrimAnnotations.Service)] TDispatcher>(this IServiceCollection services)
        where TDispatcher : class, IDomainEventDispatcher
    {
        services.TryAddSystemTimeProvider();
        services.AddScoped<IDomainEventDispatcher, TDispatcher>();
        services.AddScoped<DomainEventInterceptor>();
        return services;
    }

    /// <summary>
    /// Adds a single domain event handler to the service collection
    /// </summary>
    /// <typeparam name="TEvent">The domain event type</typeparam>
    /// <typeparam name="THandler">The handler implementation</typeparam>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddDomainEventHandler<TEvent, [DynamicallyAccessedMembers(TrimAnnotations.Service)] THandler>(this IServiceCollection services)
        where TEvent : class, IDomainEvent
        where THandler : class, IDomainEventHandler<TEvent>
    {
        TryAddHandler(services, ServiceDescriptor.Scoped<IDomainEventHandler<TEvent>, THandler>());
        return services;
    }

    /// <summary>
    /// Adds a post-save domain event handler (<see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>, scoped)
    /// </summary>
    /// <typeparam name="TEvent">The domain event type</typeparam>
    /// <typeparam name="THandler">The handler implementation</typeparam>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddDomainEventPostSaveHandler<TEvent, [DynamicallyAccessedMembers(TrimAnnotations.Service)] THandler>(this IServiceCollection services)
        where TEvent : class, IDomainEvent
        where THandler : class, IDomainEventPostSaveHandler<TEvent>
    {
        TryAddHandler(services, ServiceDescriptor.Scoped<IDomainEventPostSaveHandler<TEvent>, THandler>());
        return services;
    }

    /// <summary>Whether <paramref name="type"/> is <see cref="IDomainEventHandler{TDomainEvent}"/>.</summary>
    private static bool IsPreSaveHandlerInterface(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>);

    /// <summary>
    /// Whether <paramref name="type"/> is a handler interface that assembly scanning registers:
    /// <see cref="IDomainEventHandler{TDomainEvent}"/> or <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>
    /// (the decorator overload wraps <see cref="IDomainEventHandler{TDomainEvent}"/> only).
    /// </summary>
    private static bool IsHandlerInterface(Type type) =>
        type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>) ||
                               type.GetGenericTypeDefinition() == typeof(IDomainEventPostSaveHandler<>));

    /// <summary>
    /// Automatically scans and registers all domain event handlers from the specified assembly
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="assembly">The assembly to scan for handlers</param>
    /// <returns>The service collection for chaining</returns>
    [RequiresUnreferencedCode("Discovering handlers by scanning assemblies requires handler types to be preserved.")]
    public static IServiceCollection AddDomainEventHandlersFromAssembly(
        this IServiceCollection services, 
        Assembly assembly)
    {
        var handlerTypes = assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract)
            .Where(type => !IsHandlerDecorator(type))
            .Where(type => type.GetInterfaces().Any(IsHandlerInterface))
            .ToList();

        foreach (var handlerType in handlerTypes)
        {
            var interfaceTypes = handlerType.GetInterfaces()
                .Where(IsHandlerInterface);

            foreach (var interfaceType in interfaceTypes)
                RegisterHandler(services, interfaceType, handlerType, ServiceLifetime.Scoped);
        }

        return services;
    }

    /// <summary>
    /// Automatically scans and registers all domain event handlers from the calling assembly
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [RequiresUnreferencedCode("Discovering handlers by scanning assemblies requires handler types to be preserved.")]
    public static IServiceCollection AddDomainEventHandlersFromCallingAssembly(this IServiceCollection services)
    {
        var callingAssembly = Assembly.GetCallingAssembly();
        return services.AddDomainEventHandlersFromAssembly(callingAssembly);
    }

    /// <summary>
    /// Automatically scans and registers all domain event handlers from the specified assemblies
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="assemblies">The assemblies to scan for handlers</param>
    /// <returns>The service collection for chaining</returns>
    [RequiresUnreferencedCode("Discovering handlers by scanning assemblies requires handler types to be preserved.")]
    public static IServiceCollection AddDomainEventHandlersFromAssemblies(
        this IServiceCollection services, 
        params Assembly[] assemblies)
    {
        foreach (var assembly in assemblies)
        {
            services.AddDomainEventHandlersFromAssembly(assembly);
        }
        return services;
    }

    /// <summary>
    /// Automatically scans and registers all domain event handlers from assemblies containing the specified types
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    [RequiresUnreferencedCode("Discovering handlers by scanning assemblies requires handler types to be preserved.")]
    public static IServiceCollection AddDomainEventHandlersFromAssemblyContaining<T>(this IServiceCollection services)
    {
        return services.AddDomainEventHandlersFromAssembly(typeof(T).Assembly);
    }

    /// <summary>
    /// Automatically scans and registers all domain event handlers from assemblies containing the specified types
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="types">Types whose assemblies will be scanned</param>
    /// <returns>The service collection for chaining</returns>
    [RequiresUnreferencedCode("Discovering handlers by scanning assemblies requires handler types to be preserved.")]
    public static IServiceCollection AddDomainEventHandlersFromAssemblyContaining(
        this IServiceCollection services, 
        params Type[] types)
    {
        var assemblies = types.Select(t => t.Assembly).Distinct();
        return services.AddDomainEventHandlersFromAssemblies(assemblies.ToArray());
    }

    /// <summary>
    /// Scans and registers domain event handlers with custom filtering
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="assembly">The assembly to scan</param>
    /// <param name="filter">Custom filter for handler types</param>
    /// <param name="serviceLifetime">Service lifetime for registered handlers</param>
    /// <returns>The service collection for chaining</returns>
    [RequiresUnreferencedCode("Discovering domain event handlers by scanning assemblies requires handler types to be preserved.")]
    public static IServiceCollection AddDomainEventHandlers(
        this IServiceCollection services,
        Assembly assembly,
        Func<Type, bool>? filter = null,
        ServiceLifetime serviceLifetime = ServiceLifetime.Scoped)
    {
        var handlerTypes = assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract)
            .Where(type => !IsHandlerDecorator(type))
            .Where(type => type.GetInterfaces()
                .Any(IsHandlerInterface))
            .Where(filter ?? (_ => true))
            .ToList();

        foreach (var handlerType in handlerTypes)
        {
            var interfaceTypes = handlerType.GetInterfaces()
                .Where(IsHandlerInterface);

            foreach (var interfaceType in interfaceTypes)
                RegisterHandler(services, interfaceType, handlerType, serviceLifetime);
        }

        return services;
    }

    /// <summary>
    /// Registers the <see cref="IDomainEventHandler{TDomainEvent}"/>s of an assembly, each wrapped in a decorator.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="assembly">The assembly to scan</param>
    /// <param name="decoratorType">
    /// Decorator wrapping each handler, or <see langword="null"/> to register the handlers undecorated. An open
    /// generic decorator (<c>LoggingDecorator&lt;T&gt; : IDomainEventHandler&lt;T&gt;</c>) is closed for each event
    /// type; events its constraints exclude keep their handlers undecorated. A closed decorator wraps only the handlers
    /// of the <see cref="IDomainEventHandler{TDomainEvent}"/> interfaces it implements; the other handlers are
    /// registered undecorated. The decorator is created with <see cref="ActivatorUtilities"/>: one public constructor
    /// parameter is the inner handler, the others are resolved from the container.
    /// </param>
    /// <returns>The service collection for chaining</returns>
    /// <remarks>
    /// Handlers are scoped. Open generic handlers are registered undecorated (a factory cannot be open generic).
    /// Post-save handlers are not included. Types that take the handler interface they implement in their constructor
    /// (decorators) are not registered as handlers. Calling it again with the same decorator changes nothing; another
    /// decorator wraps the decorated handler.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="decoratorType"/> is abstract, does not implement <see cref="IDomainEventHandler{TDomainEvent}"/>
    /// (an open generic one: for its own type parameter), or has no public constructor taking the handler interface it
    /// implements.
    /// </exception>
    [RequiresUnreferencedCode("Discovering domain event handlers by scanning assemblies requires handler types to be preserved.")]
    [RequiresDynamicCode("Closes an open generic decorator for each event type at run time.")]
    public static IServiceCollection AddDomainEventHandlersWithDecorator(
        this IServiceCollection services,
        Assembly assembly,
        Type? decoratorType = null)
    {
        if (decoratorType != null)
            ValidateDecorator(decoratorType);

        var handlerTypes = assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract)
            .Where(type => !IsHandlerDecorator(type))
            .Where(type => type.GetInterfaces()
                .Any(IsPreSaveHandlerInterface))
            .ToList();

        foreach (var handlerType in handlerTypes)
        {
            var interfaceTypes = handlerType.GetInterfaces()
                .Where(IsPreSaveHandlerInterface);

            foreach (var interfaceType in interfaceTypes)
            {
                var closedDecorator = decoratorType == null || handlerType.ContainsGenericParameters
                    ? null
                    : CloseDecorator(decoratorType, interfaceType);
                if (closedDecorator == null)
                    RegisterHandler(services, interfaceType, handlerType, ServiceLifetime.Scoped);
                else
                    RegisterDecoratedHandler(services, interfaceType, handlerType, closedDecorator);
            }
        }

        return services;
    }

    /// <summary>
    /// Registers <paramref name="handlerType"/> for <paramref name="interfaceType"/> unless it is already registered
    /// for it (also decorated). An open generic handler is registered as an open generic when its type parameter is
    /// the event type (<c>Handler&lt;T&gt; : IDomainEventHandler&lt;T&gt;</c>); other open generic shapes are skipped.
    /// </summary>
    [RequiresUnreferencedCode("Registers handler types discovered by reflection.")]
    internal static void RegisterHandler(IServiceCollection services, Type interfaceType, Type handlerType, ServiceLifetime lifetime)
    {
        if (!handlerType.ContainsGenericParameters)
        {
            TryAddHandler(services, new ServiceDescriptor(interfaceType, handlerType, lifetime));
            return;
        }

        if (IsOpenHandlerMapping(handlerType, interfaceType))
            services.TryAddEnumerable(new ServiceDescriptor(interfaceType.GetGenericTypeDefinition(), handlerType, lifetime));
    }

    /// <summary>
    /// Whether the generic type definition <paramref name="implementation"/> implements the open handler interface
    /// <paramref name="contract"/> with its only type parameter as the event type, the one shape the container can
    /// close (<c>Handler&lt;T&gt; : IDomainEventHandler&lt;T&gt;</c>).
    /// </summary>
    private static bool IsOpenHandlerMapping(Type implementation, Type contract) =>
        implementation.IsGenericTypeDefinition
        && implementation.GetGenericArguments().Length == 1
        && contract.GetGenericArguments() is [{ IsGenericParameter: true } argument]
        && argument == implementation.GetGenericArguments()[0];

    /// <summary>
    /// Whether <paramref name="type"/> is a decorator: it implements a handler interface and a public constructor takes
    /// that same interface. Registering it as a handler would make it depend on itself.
    /// </summary>
    [RequiresUnreferencedCode("Reads the constructors of handler types discovered by reflection.")]
    internal static bool IsHandlerDecorator(Type type)
    {
        var handlerInterfaces = type.GetInterfaces().Where(IsHandlerInterface).ToList();
        return handlerInterfaces.Count != 0 && type.GetConstructors().Any(constructor =>
            constructor.GetParameters().Any(parameter => handlerInterfaces.Contains(parameter.ParameterType)));
    }

    /// <summary>
    /// Adds an implementation-type <paramref name="descriptor"/> unless the same implementation is already registered
    /// for the service type, plainly or decorated. Like <c>TryAddEnumerable</c>, which cannot see through the factory
    /// of a decorated registration.
    /// </summary>
    private static void TryAddHandler(IServiceCollection services, ServiceDescriptor descriptor)
    {
        if (services.Any(existing => !existing.IsKeyedService && existing.ServiceType == descriptor.ServiceType &&
                                     (existing.ImplementationType == descriptor.ImplementationType ||
                                      existing.ImplementationFactory?.Target is DecoratedHandler decorated &&
                                      decorated.HandlerType == descriptor.ImplementationType)))
            return;
        services.Add(descriptor);
    }

    /// <summary>
    /// Replaces the registrations of <paramref name="handlerType"/> for <paramref name="interfaceType"/> by one that
    /// wraps it in <paramref name="decoratorType"/>; a handler already decorated is wrapped again unless this decorator
    /// is already in its chain.
    /// </summary>
    [RequiresUnreferencedCode("Registers handler and decorator types discovered by reflection.")]
    private static void RegisterDecoratedHandler(IServiceCollection services, Type interfaceType, Type handlerType, Type decoratorType)
    {
        DecoratedHandler? existingChain = null;
        for (var index = services.Count - 1; index >= 0; index--)
        {
            var existing = services[index];
            if (existing.IsKeyedService || existing.ServiceType != interfaceType)
                continue;
            if (existing.ImplementationType == handlerType)
                services.RemoveAt(index);
            else if (existing.ImplementationFactory?.Target is DecoratedHandler chain && chain.HandlerType == handlerType)
            {
                if (chain.Contains(decoratorType))
                    return;
                existingChain = chain;
                services.RemoveAt(index);
            }
        }

        services.TryAdd(ServiceDescriptor.Scoped(handlerType, handlerType));
        var decorated = new DecoratedHandler(handlerType, decoratorType, existingChain);
        services.Add(ServiceDescriptor.Scoped(interfaceType, decorated.Create));
    }

    /// <summary>
    /// The decorator for <paramref name="interfaceType"/>: an open generic decorator closed over its event type
    /// (<see langword="null"/> when the decorator's constraints exclude it), a closed decorator when it implements
    /// <paramref name="interfaceType"/>, else <see langword="null"/>.
    /// </summary>
    [RequiresUnreferencedCode("Closes an open generic decorator discovered by reflection.")]
    [RequiresDynamicCode("Closes an open generic decorator for each event type at run time.")]
    private static Type? CloseDecorator(Type decoratorType, Type interfaceType)
    {
        if (!decoratorType.IsGenericTypeDefinition)
            return interfaceType.IsAssignableFrom(decoratorType) ? decoratorType : null;

        try
        {
            return decoratorType.MakeGenericType(interfaceType.GetGenericArguments()[0]);
        }
        catch (ArgumentException)
        {
            // The event type violates a constraint of the decorator: this handler stays undecorated
            return null;
        }
    }

    /// <summary>Throws when <paramref name="decoratorType"/> cannot decorate a handler.</summary>
    [RequiresUnreferencedCode("Reads the constructors of the decorator type.")]
    private static void ValidateDecorator(Type decoratorType)
    {
        string? problem = null;
        var handlerInterfaces = decoratorType.GetInterfaces().Where(IsPreSaveHandlerInterface).ToList();
        if (!decoratorType.IsClass || decoratorType.IsAbstract)
            problem = "is not a concrete class";
        else if (decoratorType.ContainsGenericParameters && !decoratorType.IsGenericTypeDefinition)
            problem = "is a partially closed generic type";
        else if (decoratorType.IsGenericTypeDefinition &&
                 !handlerInterfaces.Any(contract => IsOpenHandlerMapping(decoratorType, contract)))
            problem = "does not implement IDomainEventHandler<T> for its only type parameter T";
        else if (handlerInterfaces.Count == 0)
            problem = "does not implement IDomainEventHandler<TEvent>";
        else if (handlerInterfaces.FirstOrDefault(contract => !decoratorType.GetConstructors().Any(constructor =>
                     constructor.GetParameters().Any(parameter => parameter.ParameterType == contract))) is { } missing)
            problem = $"has no public constructor taking the inner handler ('{missing}')";

        if (problem != null)
            throw new ArgumentException(
                $"The decorator type '{decoratorType}' {problem}. A decorator implements IDomainEventHandler<TEvent> " +
                "(an open generic one for its type parameter: Decorator<T> : IDomainEventHandler<T>) and has a public " +
                "constructor taking the IDomainEventHandler<TEvent> it wraps.", nameof(decoratorType));
    }

    /// <summary>
    /// Factory state of a decorated handler registration: creates <see cref="HandlerType"/> (or the inner decorated
    /// chain) and wraps it in the decorator. The descriptor's factory target, so registration can recognize it.
    /// </summary>
    private sealed class DecoratedHandler(
        Type handlerType,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type decoratorType,
        DecoratedHandler? inner)
    {
        /// <summary>The decorated handler type.</summary>
        public Type HandlerType { get; } = handlerType;

        /// <summary>Whether <paramref name="type"/> is this decorator or one of the inner chain.</summary>
        public bool Contains(Type type) => decoratorType == type || inner?.Contains(type) == true;

        /// <summary>Creates the decorated handler.</summary>
        public object Create(IServiceProvider provider)
        {
            var decorator = ActivatorUtilities.CreateInstance(provider, decoratorType,
                inner?.Create(provider) ?? provider.GetRequiredService(HandlerType));
            // The dispatcher reads [DomainEventHandler(Order)] and the type-name order from the decorated handler
            DecoratedHandlerTypes.Bind(decorator, HandlerType);
            return decorator;
        }
    }
}
