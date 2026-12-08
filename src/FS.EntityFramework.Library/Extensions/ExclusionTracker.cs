namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Whether any model in the process excludes a property from filtering (<c>ExcludeFromFiltering()</c> was called). A raw SQL
/// <c>SqlQuery</c> root carries no model, so this flag is the only public-API way to know whether exclusions could exist;
/// it only ever turns <see langword="true"/> (thread-safe, no lock needed).
/// </summary>
internal static class ExclusionTracker
{
    private static volatile bool _seen;
    private static readonly AsyncLocal<bool?> Override = new();

    /// <summary>Whether an exclusion was configured in this process (or the current test override).</summary>
    internal static bool Seen => Override.Value ?? _seen;

    /// <summary>Records that a property was excluded from filtering.</summary>
    internal static void Record() => _seen = true;

    /// <summary>Test seam: sets the flag for the current async flow only, so parallel tests do not affect each other.</summary>
    internal static IDisposable OverrideForCurrentFlow(bool seen)
    {
        var previous = Override.Value;
        Override.Value = seen;
        return new Restore(previous);
    }

    private sealed class Restore(bool? previous) : IDisposable
    {
        public void Dispose() => Override.Value = previous;
    }
}
