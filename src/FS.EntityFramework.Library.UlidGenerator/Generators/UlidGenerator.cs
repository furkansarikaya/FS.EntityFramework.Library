using FS.EntityFramework.Library.Abstractions;

namespace FS.EntityFramework.Library.UlidGenerator.Generators;

/// <summary>
/// ULID generator that implements both generic and non-generic interfaces.
/// This design allows for both compile-time type safety and runtime flexibility.
/// The timestamp part of each ULID comes from a <see cref="TimeProvider"/>.
/// </summary>
public class UlidGenerator : IIdGenerator<Ulid>
{
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance that uses <see cref="TimeProvider.System"/>.
    /// </summary>
    public UlidGenerator()
        : this(TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance that takes the ULID timestamp from <paramref name="timeProvider"/>.
    /// This is the constructor the dependency injection container uses when a <see cref="TimeProvider"/> is registered.
    /// </summary>
    /// <param name="timeProvider">The clock for the ULID timestamp.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public UlidGenerator(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Gets the type of key this generator produces (for runtime inspection)
    /// </summary>
    public Type KeyType => typeof(Ulid);

    /// <summary>
    /// Generates a new ULID with compile-time type safety
    /// </summary>
    /// <returns>A new ULID instance</returns>
    public Ulid Generate()
    {
        return Ulid.NewUlid(_timeProvider.GetUtcNow());
    }

    /// <summary>
    /// Generates a new ULID and returns it as an object (for runtime usage)
    /// This method is called by the base interface when type is unknown at compile time
    /// </summary>
    /// <returns>A new ULID instance as an object</returns>
    object IIdGenerator.Generate()
    {
        // Simply call the typed version and return as object
        return Generate();
    }
}