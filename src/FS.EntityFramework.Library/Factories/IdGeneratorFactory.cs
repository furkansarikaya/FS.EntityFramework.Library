using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Factories;

/// <summary>
/// Factory implementation that ensures type safety and constraint validation.
/// </summary>
public class IdGeneratorFactory : IIdGeneratorFactory
{
    private readonly IServiceProvider _serviceProvider;

    /// <summary>Creates the factory.</summary>
    /// <param name="serviceProvider">The provider the generators are resolved from on each call.</param>
    public IdGeneratorFactory(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// Resolves the registered <see cref="IIdGenerator{TKey}"/> from the service provider.
    /// </summary>
    /// <typeparam name="TKey">The key type.</typeparam>
    /// <returns>The registered generator, or <see langword="null"/> when none is registered for <typeparamref name="TKey"/>.</returns>
    public IIdGenerator<TKey>? GetGenerator<TKey>() where TKey : IEquatable<TKey>
    {
        // This is straightforward - constraints are enforced at compile time
        return _serviceProvider.GetService<IIdGenerator<TKey>>();
    }

    /// <summary>
    /// Resolves the generator for a key type known only at runtime.
    /// </summary>
    /// <param name="keyType">The key type; it must implement <c>IEquatable&lt;keyType&gt;</c>.</param>
    /// <returns>
    /// The registered generator, or <see langword="null"/> when none is registered or <paramref name="keyType"/>
    /// does not implement <c>IEquatable</c> of itself.
    /// </returns>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Key types are the entity key types EF Core maps (Guid, string, numeric, Ulid), whose IIdGenerator<TKey> and IEquatable<TKey> instantiations are rooted by the registered generator and by the key type itself.")]
    public IIdGenerator? GetGeneratorForType(Type keyType)
    {
        // First, validate that the type satisfies our constraints
        if (!IsValidKeyType(keyType))
        {
            // If the type doesn't satisfy IEquatable<T>, we return null
            // This prevents constraint violations at runtime
            return null;
        }

        // Build the generic interface type: IIdGenerator<keyType>
        var generatorInterfaceType = typeof(IIdGenerator<>).MakeGenericType(keyType);
        
        // Resolve the generator from DI container
        var generator = _serviceProvider.GetService(generatorInterfaceType);
        
        // Cast to base interface for non-generic usage
        return generator as IIdGenerator;
    }

    /// <summary>
    /// Validates that a type satisfies the IEquatable constraint.
    /// This is crucial for maintaining type safety at runtime.
    /// </summary>
    /// <param name="keyType">The type to validate</param>
    /// <returns>True if the type implements IEquatable&lt;T&gt; of itself</returns>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "IEquatable<T> over the key type is rooted by the key type itself, which implements it.")]
    private static bool IsValidKeyType(Type keyType)
    {
        // Check if the type implements IEquatable<keyType>
        var equatableInterface = typeof(IEquatable<>).MakeGenericType(keyType);
        return equatableInterface.IsAssignableFrom(keyType);
    }
}