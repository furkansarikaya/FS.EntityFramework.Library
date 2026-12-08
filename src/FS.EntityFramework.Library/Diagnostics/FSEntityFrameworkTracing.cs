using System.Diagnostics;

namespace FS.EntityFramework.Library.Diagnostics;

/// <summary>
/// The <see cref="System.Diagnostics.ActivitySource"/> used for FS.EntityFramework.Library tracing. Activities are
/// created only after <c>WithTracing()</c> and only while a listener (for example OpenTelemetry with
/// <c>AddSource(FSEntityFrameworkTracing.ActivitySourceName)</c>) samples this source.
/// </summary>
public static class FSEntityFrameworkTracing
{
    /// <summary>The source name consumers add to their tracing configuration.</summary>
    public const string ActivitySourceName = "FS.EntityFramework.Library";

    /// <summary>
    /// The source version: the library version without the source revision suffix (the same value as the meter version).
    /// </summary>
    public static readonly string ActivitySourceVersion = FSEntityFrameworkMetrics.MeterVersion;

    /// <summary>
    /// The shared activity source for library operations. It lives for the lifetime of the process and is never
    /// disposed by the library.
    /// </summary>
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, ActivitySourceVersion);

    /// <summary>
    /// Forces the creation of <see cref="ActivitySource"/>. An <see cref="ActivityListener"/> whose
    /// <c>ShouldListenTo</c> reads <see cref="ActivitySource"/> while the source does not exist yet runs the static
    /// initializer from inside the source's constructor, sees <see langword="null"/> and never listens; listeners should
    /// match <see cref="ActivitySourceName"/> (a constant) instead. <c>WithTracing()</c> calls this.
    /// </summary>
    internal static void EnsureCreated() => GC.KeepAlive(ActivitySource);

    // Activity attribute names (metrics share the operation, event and error attributes)
    internal const string EntityTypeTag = "fs.efcore.entity.type";
    internal const string HandlerCountTag = "fs.efcore.handler.count";
    internal const string SoftDeleteCountTag = "fs.efcore.soft_delete.count";

    /// <summary>
    /// Starts an activity when tracing is enabled and someone listens; otherwise returns <see langword="null"/> without
    /// allocating.
    /// </summary>
    internal static Activity? StartActivity(bool tracingEnabled, string name) =>
        tracingEnabled && ActivitySource.HasListeners() ? ActivitySource.StartActivity(name) : null;

    /// <summary>Marks the activity as failed with the OpenTelemetry <c>error.type</c> attribute.</summary>
    internal static void SetError(this Activity activity, Exception exception)
    {
        activity.SetStatus(ActivityStatusCode.Error); // no description: exception messages can carry data
        activity.SetTag(FSEntityFrameworkMetrics.ErrorTypeTag, ErrorType(exception));
    }

    /// <summary>The <c>error.type</c> value for an exception: the full name of its type.</summary>
    internal static string ErrorType(Exception exception) => TypeName(exception.GetType());

    /// <summary>The value of every type attribute (<c>error.type</c>, event, handler, key, entity): the full type name.</summary>
    internal static string TypeName(Type type) => type.FullName ?? type.Name;

    /// <summary>
    /// Adds soft delete conversions to the library activity that is current (the save that runs them). Activities of
    /// other sources (an ASP.NET Core request, ...) are never touched.
    /// </summary>
    internal static void AddSoftDeleteCount(int count)
    {
        if (count <= 0)
            return;

        var activity = Activity.Current;
        if (activity is null || !ReferenceEquals(activity.Source, ActivitySource))
            return;

        var current = activity.GetTagItem(SoftDeleteCountTag) is int existing ? existing : 0;
        activity.SetTag(SoftDeleteCountTag, current + count);
    }
}
