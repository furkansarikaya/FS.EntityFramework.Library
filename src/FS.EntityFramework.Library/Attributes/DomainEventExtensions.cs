using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using FS.EntityFramework.Library.Events;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Attributes;

// Extensions with Attribute Support
/// <summary>
/// Extension methods for configuring domain events
/// </summary>
public static partial class DomainEventExtensions
{
    /// <summary>
    /// Scans and registers domain event handlers marked with DomainEventHandlerAttribute
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="assembly">The assembly to scan</param>
    /// <returns>The service collection for chaining</returns>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    public static IServiceCollection AddAttributedDomainEventHandlers(
        this IServiceCollection services,
        Assembly assembly)
    {
        var handlerTypes = assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false })
            .Where(type => type.GetCustomAttribute<DomainEventHandlerAttribute>() != null)
            .Where(type => !Extensions.DomainEventExtensions.IsHandlerDecorator(type))
            .Where(type => type.GetInterfaces()
                .Any(IsAttributedHandlerInterface))
            .ToList();

        foreach (var handlerType in handlerTypes)
        {
            var attribute = handlerType.GetCustomAttribute<DomainEventHandlerAttribute>()!;
            
            if (!attribute.IsEnabled)
                continue;

            var interfaceTypes = handlerType.GetInterfaces()
                .Where(IsAttributedHandlerInterface);

            foreach (var interfaceType in interfaceTypes)
                Extensions.DomainEventExtensions.RegisterHandler(services, interfaceType, handlerType, attribute.ServiceLifetime);
        }

        return services;
    }

    /// <summary>
    /// Whether <paramref name="type"/> is <see cref="IDomainEventHandler{TDomainEvent}"/> or
    /// <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>.
    /// </summary>
    private static bool IsAttributedHandlerInterface(Type type) => type.IsGenericType &&
        (type.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>) ||
         type.GetGenericTypeDefinition() == typeof(IDomainEventPostSaveHandler<>));
}
