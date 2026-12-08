namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>
/// Tests that change the process's local time zone. The collection is not run in parallel with anything else
/// (xUnit runs such collections alone, after the parallel ones), so no other test sees the changed zone.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LocalTimeZoneCollection
{
    public const string Name = "Local time zone (serial)";
}

/// <summary>
/// Sets the local time zone for the duration of a test through the TZ variable (read by .NET on Linux and macOS after
/// <see cref="TimeZoneInfo.ClearCachedData"/>), so a test does not depend on the machine's zone. The previous value
/// is restored on dispose.
/// </summary>
public sealed class LocalTimeZone : IDisposable
{
    private readonly string? _previous = Environment.GetEnvironmentVariable("TZ");

    private LocalTimeZone(string zone)
    {
        Environment.SetEnvironmentVariable("TZ", zone);
        TimeZoneInfo.ClearCachedData();
    }

    /// <summary>
    /// Kathmandu (UTC+05:45, no daylight saving time): not UTC and not a whole hour, so a value read as local time
    /// instead of UTC is always visible.
    /// </summary>
    public static LocalTimeZone Kathmandu()
    {
        var zone = new LocalTimeZone("Asia/Kathmandu");
        if (TimeZoneInfo.Local.BaseUtcOffset == new TimeSpan(5, 45, 0))
            return zone;

        zone.Dispose();
        Assert.Skip("The local time zone cannot be changed through TZ on this platform (Windows); the CI runs on Linux.");
        return null!;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TZ", _previous);
        TimeZoneInfo.ClearCachedData();
    }
}
