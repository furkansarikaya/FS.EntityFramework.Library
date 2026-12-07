using System.Collections.Concurrent;
using System.Diagnostics;
using FS.EntityFramework.Library.Diagnostics;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>
/// Collects the library's activities of ONE test. <see cref="Start"/> starts a root activity (not from the library's
/// source) as <see cref="Activity.Current"/> of the calling test; the listener samples only activities of that trace, so
/// tests running in parallel neither see nor create each other's activities.
/// </summary>
public sealed class ActivityCollector : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _stopped = new();

    private ActivityCollector()
    {
        Root = new Activity("fs-efcore-test-root").Start();
        var traceId = Root.TraceId;
        _listener = new ActivityListener
        {
            // By name (a const): reading FSEntityFrameworkTracing.ActivitySource here would run its static initializer
            // inside the source's own constructor notification, see the null field and never listen
            ShouldListenTo = source => source.Name == FSEntityFrameworkTracing.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.TraceId == traceId ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == traceId)
                    _stopped.Enqueue(activity);
            }
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>Starts collecting; call it from the test method (it sets <see cref="Activity.Current"/> for the test).</summary>
    public static ActivityCollector Start() => new();

    /// <summary>The test's root activity.</summary>
    public Activity Root { get; }

    /// <summary>The library's stopped activities of this test, in stop order.</summary>
    public IReadOnlyList<Activity> Stopped => _stopped.ToArray();

    public IReadOnlyList<Activity> Named(string name) => Stopped.Where(a => a.OperationName == name).ToArray();

    public void Dispose()
    {
        _listener.Dispose();
        Root.Stop();
    }
}
