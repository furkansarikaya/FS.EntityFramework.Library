using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using FS.EntityFramework.Library.Diagnostics;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

public sealed record RecordedMeasurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

/// <summary>
/// Listens to the instruments of ONE <see cref="FSEntityFrameworkMetrics"/> instance. Every instance creates its own
/// Meter with the same name, so tests running in parallel would see each other's measurements if the listener
/// filtered by meter name; it filters by the Meter object instead.
/// </summary>
public sealed class MetricsCollector : IDisposable
{
    private static readonly FieldInfo MeterField =
        typeof(FSEntityFrameworkMetrics).GetField("_meter", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<RecordedMeasurement> _measurements = new();
    private readonly ConcurrentDictionary<string, Instrument> _instruments = new();

    public MetricsCollector(FSEntityFrameworkMetrics metrics)
    {
        Meter = (Meter)MeterField.GetValue(metrics)!;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, Meter))
            {
                _instruments[instrument.Name] = instrument;
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.Start();
    }

    public Meter Meter { get; }

    public IReadOnlyList<RecordedMeasurement> All => _measurements.ToArray();

    public Instrument? InstrumentOf(string name) => _instruments.TryGetValue(name, out var instrument) ? instrument : null;

    public string? UnitOf(string name) => InstrumentOf(name)?.Unit;

    public IReadOnlyList<RecordedMeasurement> Get(string instrument, params (string Key, object? Value)[] tags) =>
        All.Where(m => m.Instrument == instrument &&
                       tags.All(t => m.Tags.TryGetValue(t.Key, out var v) && Equals(v, t.Value)))
            .ToArray();

    public double Sum(string instrument, params (string Key, object? Value)[] tags) =>
        Get(instrument, tags).Sum(m => m.Value);

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dictionary = new Dictionary<string, object?>();
        foreach (var tag in tags)
            dictionary[tag.Key] = tag.Value;
        _measurements.Enqueue(new RecordedMeasurement(instrument.Name, value, dictionary));
    }

    public void Dispose() => _listener.Dispose();
}
