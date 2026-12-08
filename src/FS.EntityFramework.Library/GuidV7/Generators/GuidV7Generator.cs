using FS.EntityFramework.Library.Abstractions;

namespace FS.EntityFramework.Library.GuidV7.Generators;

/// <summary>Generates GUID version 7 identifiers using a <see cref="TimeProvider"/>.</summary>
/// <remarks>
/// Monotonic mode orders ids per generator instance (the DI container registers one singleton), not across processes
/// or containers. The 12-bit <c>rand_a</c> counter is seeded randomly below 0x800 in every new millisecond, so at least
/// 2048 ids per millisecond stay strictly increasing; beyond that the generator moves its timestamp forward by one
/// millisecond without waiting, so the embedded time can run ahead of the clock under sustained bursts.
/// </remarks>
public class GuidV7Generator : IIdGenerator<Guid>
{
    private readonly TimeProvider _timeProvider;
    private readonly bool _monotonic;
    private readonly Lock _gate = new();
    private long _lastTimestamp = -1;
    private int _randA;

    /// <summary>Initializes a generator using the system clock and default random ordering.</summary>
    public GuidV7Generator() : this(TimeProvider.System) { }

    /// <summary>Initializes a generator using the supplied clock and default random ordering.</summary>
    /// <param name="timeProvider">Clock used to determine the UUID timestamp.</param>
    /// <exception cref="ArgumentNullException">The clock is null.</exception>
    public GuidV7Generator(TimeProvider timeProvider) : this(timeProvider, false) { }

    /// <summary>Initializes a generator using the supplied clock and options.</summary>
    /// <param name="timeProvider">Clock used to determine the UUID timestamp.</param>
    /// <param name="monotonic">Whether generated IDs must strictly increase within this process.</param>
    /// <exception cref="ArgumentNullException">The clock is null.</exception>
    public GuidV7Generator(TimeProvider timeProvider, bool monotonic)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _monotonic = monotonic;
    }

    /// <inheritdoc />
    public Type KeyType => typeof(Guid);

    /// <summary>Generates a GUID version 7.</summary>
    /// <returns>A new GUID version 7.</returns>
    public Guid Generate()
    {
        var now = _timeProvider.GetUtcNow();
        if (!_monotonic)
            return Guid.CreateVersion7(now);

        lock (_gate)
        {
            var timestamp = now.ToUnixTimeMilliseconds();
            if (timestamp > _lastTimestamp)
            {
                _lastTimestamp = timestamp;
                _randA = SeedCounter();
            }
            else if (_randA < 0xFFF)
            {
                timestamp = _lastTimestamp;
                _randA++;
            }
            else
            {
                // Counter exhaustion advances a logical millisecond without waiting for the clock.
                timestamp = ++_lastTimestamp;
                _randA = SeedCounter();
            }

            Span<byte> bytes = stackalloc byte[16];
            Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(timestamp)).TryWriteBytes(bytes, bigEndian: true, out _);
            bytes[6] = (byte)(0x70 | (_randA >> 8));
            bytes[7] = (byte)_randA;
            return new Guid(bytes, bigEndian: true);
        }
    }

    // RFC 9562 section 6.2 method 1: the counter is seeded randomly at every new millisecond with its leftmost bit 0
    // (0..0x7FF), which guarantees at least 2048 strictly increasing ids per millisecond before the logical clock advances.
    private static int SeedCounter() => Random.Shared.Next(0, 0x800);

    object IIdGenerator.Generate() => Generate();
}
