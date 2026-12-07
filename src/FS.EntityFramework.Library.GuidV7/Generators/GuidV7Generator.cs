using FS.EntityFramework.Library.Abstractions;

namespace FS.EntityFramework.Library.GuidV7.Generators;

/// <summary>
/// GUID Version 7 generator implementing both interfaces for maximum flexibility.
/// The timestamp part of each GUID comes from a <see cref="TimeProvider"/>.
/// </summary>
public class GuidV7Generator : IIdGenerator<Guid>
{
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance that uses <see cref="TimeProvider.System"/>.
    /// </summary>
    public GuidV7Generator()
        : this(TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance that takes the GUID timestamp from <paramref name="timeProvider"/>.
    /// This is the constructor the dependency injection container uses when a <see cref="TimeProvider"/> is registered.
    /// </summary>
    /// <param name="timeProvider">The clock for the GUID timestamp.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public GuidV7Generator(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Gets the type of key this generator produces
    /// </summary>
    public Type KeyType => typeof(Guid);

    /// <summary>
    /// Generates a new GUID Version 7 with compile-time type safety
    /// </summary>
    /// <returns>A new GUID Version 7 instance</returns>
    public Guid Generate()
    {
        return Guid.CreateVersion7(_timeProvider.GetUtcNow());
    }

    /// <summary>
    /// Non-generic implementation for runtime usage
    /// </summary>
    /// <returns>A new GUID Version 7 as an object</returns>
    object IIdGenerator.Generate()
    {
        return Generate();
    }
}
