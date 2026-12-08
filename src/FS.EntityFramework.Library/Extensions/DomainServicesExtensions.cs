using FS.EntityFramework.Library.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Extension methods for configuring Domain-Driven Design services
/// Enhanced with robust inheritance detection and DbContext support
/// </summary>
public static class DomainServicesExtensions
{
    /// <summary>
    /// Adds Domain-Driven Design services to the service collection
    /// Registers domain repositories, unit of work, and related services
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for method chaining</returns>
    public static IServiceCollection AddDomainServices(this IServiceCollection services)
    {
        // Register domain unit of work
        services.AddScoped<Domain.IDomainUnitOfWork, Infrastructure.DomainUnitOfWork>();

        return services;
    }

    /// <summary>
    /// Registers a domain repository for a specific aggregate root
    /// </summary>
    /// <typeparam name="TAggregate">The aggregate root type</typeparam>
    /// <typeparam name="TKey">The aggregate identifier type</typeparam>
    /// <param name="services">The service collection</param>
    /// <param name="serviceLifetime">The service lifetime (default: Scoped)</param>
    /// <returns>The service collection for method chaining</returns>
    public static IServiceCollection AddDomainRepository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TAggregate, TKey>(
        this IServiceCollection services,
        ServiceLifetime serviceLifetime = ServiceLifetime.Scoped)
        where TAggregate : AggregateRoot<TKey>
        where TKey : IEquatable<TKey>
    {
        services.Add(new ServiceDescriptor(
            typeof(Domain.IDomainRepository<TAggregate, TKey>),
            serviceProvider =>
            {
                var unitOfWork = serviceProvider.GetRequiredService<UnitOfWorks.IUnitOfWork>();
                return new Infrastructure.DomainRepository<TAggregate, TKey>(unitOfWork, ContextOf(unitOfWork, serviceProvider));
            },
            serviceLifetime));

        return services;
    }

    /// <summary>
    /// The context of <paramref name="unitOfWork"/> (the library's <see cref="UnitOfWorks.UnitOfWork"/>), so a domain
    /// repository always works on the context of its unit of work; the registered <see cref="DbContext"/> only for a
    /// custom <see cref="UnitOfWorks.IUnitOfWork"/>.
    /// </summary>
    private static DbContext ContextOf(UnitOfWorks.IUnitOfWork unitOfWork, IServiceProvider serviceProvider) =>
        unitOfWork is UnitOfWorks.UnitOfWork own ? own.Context : serviceProvider.GetRequiredService<DbContext>();

    /// <summary>
    /// Registers a custom domain repository implementation
    /// </summary>
    /// <typeparam name="TAggregate">The aggregate root type</typeparam>
    /// <typeparam name="TKey">The aggregate identifier type</typeparam>
    /// <typeparam name="TRepository">The custom repository implementation</typeparam>
    /// <param name="services">The service collection</param>
    /// <param name="serviceLifetime">The service lifetime (default: Scoped)</param>
    /// <returns>The service collection for method chaining</returns>
    public static IServiceCollection AddCustomDomainRepository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TAggregate, TKey, [DynamicallyAccessedMembers(TrimAnnotations.Service)] TRepository>(
        this IServiceCollection services,
        ServiceLifetime serviceLifetime = ServiceLifetime.Scoped)
        where TAggregate : AggregateRoot<TKey>
        where TKey : IEquatable<TKey>
        where TRepository : class, Domain.IDomainRepository<TAggregate, TKey>
    {
        services.Add(new ServiceDescriptor(
            typeof(Domain.IDomainRepository<TAggregate, TKey>),
            typeof(TRepository),
            serviceLifetime));

        return services;
    }

    /// <summary>
    /// ENHANCED: Automatically registers domain repositories for all aggregate roots in the specified assembly
    /// Now with robust inheritance detection that handles complex inheritance hierarchies
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="assembly">The assembly to scan for aggregate roots</param>
    /// <param name="serviceLifetime">The service lifetime (default: Scoped)</param>
    /// <returns>The service collection for method chaining</returns>
    [RequiresUnreferencedCode("Discovering domain repositories by scanning assemblies requires aggregate types to be preserved.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public static IServiceCollection AddDomainRepositoriesFromAssembly(
        this IServiceCollection services,
        System.Reflection.Assembly assembly,
        ServiceLifetime serviceLifetime = ServiceLifetime.Scoped)
    {
        var aggregateTypes = assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract)
            .Where(type => IsAggregateRootEnhanced(type))
            .ToList();

        foreach (var aggregateType in aggregateTypes)
        {
            var keyType = GetAggregateKeyTypeEnhanced(aggregateType);
            if (keyType == null) continue;

            var repositoryInterfaceType = typeof(Domain.IDomainRepository<,>).MakeGenericType(aggregateType, keyType);
            var repositoryImplementationType = typeof(Infrastructure.DomainRepository<,>).MakeGenericType(aggregateType, keyType);

            services.Add(new ServiceDescriptor(
                repositoryInterfaceType,
                serviceProvider =>
                {
                    var unitOfWork = serviceProvider.GetRequiredService<UnitOfWorks.IUnitOfWork>();
                    return Activator.CreateInstance(repositoryImplementationType, unitOfWork, ContextOf(unitOfWork, serviceProvider))!;
                },
                serviceLifetime));
        }

        return services;
    }

    /// <summary>
    /// Registers domain repositories for aggregate roots in the calling assembly
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="serviceLifetime">The service lifetime (default: Scoped)</param>
    /// <returns>The service collection for method chaining</returns>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [RequiresUnreferencedCode("Discovering domain repositories by scanning assemblies requires aggregate types to be preserved.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    public static IServiceCollection AddDomainRepositoriesFromCallingAssembly(
        this IServiceCollection services,
        ServiceLifetime serviceLifetime = ServiceLifetime.Scoped)
    {
        var callingAssembly = System.Reflection.Assembly.GetCallingAssembly();
        return services.AddDomainRepositoriesFromAssembly(callingAssembly, serviceLifetime);
    }

    /// <summary>
    /// Enables save-time domain validation, as <c>WithDomainDrivenDesign().WithDomainValidation()</c> does: every save
    /// checks the Added and Modified entities that implement <see cref="Domain.IValidatableEntity"/> or have a registered
    /// <see cref="Domain.IDomainValidator{TEntity}"/>, and throws <see cref="Domain.DomainValidationException"/> before
    /// anything is written. Takes effect for contexts configured through <c>AddFSEntityFramework&lt;TContext&gt;()…Build()</c>
    /// (the step runs in the library's save bridge); it may be called before or after <c>Build()</c>.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for method chaining</returns>
    public static IServiceCollection AddDomainValidation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<Domain.DomainValidationEnabled>();
        return services;
    }

    /// <summary>
    /// Registers every non-abstract, non-generic class of <paramref name="assembly"/> that implements
    /// <see cref="Domain.IDomainValidator{TEntity}"/>, once for each entity type it validates. A validator already
    /// registered for the same service type is not added again.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The assembly to scan.</param>
    /// <param name="serviceLifetime">The lifetime of the validators (default: Scoped, resolved from the context's scope).</param>
    /// <returns>The service collection for method chaining.</returns>
    [RequiresUnreferencedCode("Discovering domain validators by scanning an assembly requires the validator types to be preserved.")]
    public static IServiceCollection AddDomainValidatorsFromAssembly(this IServiceCollection services,
        System.Reflection.Assembly assembly, ServiceLifetime serviceLifetime = ServiceLifetime.Scoped)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var implementation in assembly.GetTypes())
        {
            if (!implementation.IsClass || implementation.IsAbstract || implementation.ContainsGenericParameters)
                continue;
            foreach (var contract in implementation.GetInterfaces())
            {
                if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(Domain.IDomainValidator<>))
                    services.TryAddEnumerable(new ServiceDescriptor(contract, implementation, serviceLifetime));
            }
        }

        return services;
    }

    /// <summary>
    /// ENHANCED: Determines if a type is an aggregate root with robust inheritance detection
    /// </summary>
    private static bool IsAggregateRootEnhanced(Type type)
    {
        var current = type;
        
        while (current != null)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(AggregateRoot<>))
            {
                return true;
            }
            
            if (current == typeof(AggregateRoot))
            {
                return true;
            }
            
            if (InheritsFromAggregateRoot(current))
            {
                return true;
            }
            
            current = current.BaseType;
        }

        return false;
    }
    
    /// <summary>
    /// Helper method to check if a type inherits from any AggregateRoot variant
    /// </summary>
    private static bool InheritsFromAggregateRoot(Type type)
    {
        var allTypes = new List<Type>();
        
        var current = type.BaseType;
        while (current != null)
        {
            allTypes.Add(current);
            current = current.BaseType;
        }
        
        foreach (var checkType in allTypes)
        {
            if (checkType.IsGenericType && checkType.GetGenericTypeDefinition() == typeof(AggregateRoot<>))
            {
                return true;
            }
            
            if (checkType == typeof(AggregateRoot))
            {
                return true;
            }
        }
        
        return false;
    }

    /// <summary>
    /// ENHANCED: Gets the key type of an aggregate root with improved detection
    /// </summary>
    private static Type? GetAggregateKeyTypeEnhanced(Type aggregateType)
    {
        var current = aggregateType;
        
        while (current != null)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(AggregateRoot<>))
            {
                return current.GetGenericArguments()[0];
            }
            
            if (current == typeof(AggregateRoot))
            {
                return typeof(Guid);
            }
            
            var baseType = current.BaseType;
            if (baseType is { IsGenericType: true } && baseType.GetGenericTypeDefinition() == typeof(AggregateRoot<>))
            {
                return baseType.GetGenericArguments()[0];
            }
            
            current = current.BaseType;
        }

        return null;
    }
}
