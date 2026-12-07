using System.Diagnostics.Metrics;
using System.Reflection;

namespace FS.EntityFramework.Library.Diagnostics;

/// <summary>
/// OpenTelemetry-compatible metrics for FS.EntityFramework.Library using System.Diagnostics.Metrics.
/// Metrics are opt-in and must be enabled via .WithMetrics() in the fluent configuration.
/// </summary>
/// <remarks>
/// Instrument names use the <c>fs.efcore.</c> prefix, durations are in seconds (<c>s</c>) and failures carry the
/// OpenTelemetry <c>error.type</c> attribute. When an <see cref="IMeterFactory"/> is registered (for example by
/// <c>services.AddMetrics()</c> or the ASP.NET Core host) the meter is created by that factory, which owns it; otherwise
/// this instance creates and disposes its own meter.
/// </remarks>
public sealed class FSEntityFrameworkMetrics : IDisposable
{
    /// <summary>
    /// The meter name used for all FS.EntityFramework.Library metrics
    /// </summary>
    public const string MeterName = "FS.EntityFramework.Library";

    /// <summary>
    /// The meter version: the library's informational version without the source revision suffix
    /// (for example <c>11.0.0</c>), or the assembly version when no informational version is present.
    /// </summary>
    internal static readonly string MeterVersion = GetLibraryVersion();

    /// <summary>
    /// Histogram bucket boundaries (seconds) advised for durations, the OpenTelemetry database client
    /// recommendation (<c>db.client.operation.duration</c>).
    /// </summary>
    internal static readonly IReadOnlyList<double> DurationBucketBoundaries =
        [0.001, 0.005, 0.01, 0.05, 0.1, 0.5, 1, 5, 10];

    // Attribute names shared by metrics and activities
    internal const string OperationTag = "fs.efcore.operation";
    internal const string StatusTag = "fs.efcore.status";
    internal const string TransactionOperationTag = "fs.efcore.transaction.operation";
    internal const string EntityStateTag = "fs.efcore.entity.state";
    internal const string KeyTypeTag = "fs.efcore.key.type";
    internal const string EventTypeTag = "fs.efcore.event.type";
    internal const string HandlerTypeTag = "fs.efcore.handler.type";
    internal const string ErrorTypeTag = "error.type";
    internal const string OutboxOutcomeTag = "fs.efcore.outbox.outcome";
    internal const string OutboxMessageTypeTag = "fs.efcore.outbox.message.type";
    internal const string OutboxMessageIdTag = "fs.efcore.outbox.message.id";

    private readonly Meter _meter;
    private readonly bool _ownsMeter;

    // Repository metrics
    private readonly Counter<long> _repositoryOperations;
    private readonly Counter<long> _repositoryOperationErrors;
    private readonly Histogram<double> _repositoryOperationDuration;

    // UnitOfWork metrics
    private readonly Counter<long> _saveChanges;
    private readonly Counter<long> _transactions;
    private readonly Counter<long> _cacheHits;
    private readonly Counter<long> _cacheMisses;

    // Interceptor metrics
    private readonly Counter<long> _auditEntities;
    private readonly Counter<long> _idGeneration;

    // Domain Event metrics
    private readonly Counter<long> _eventsDispatched;
    private readonly Counter<long> _eventHandlerErrors;
    private readonly Histogram<double> _eventDispatchDuration;
    private readonly Counter<long> _outboxMessages;
    private readonly Histogram<double> _outboxPublishDuration;

    /// <summary>
    /// Initializes a new instance of the FSEntityFrameworkMetrics class
    /// </summary>
    /// <param name="meterFactory">
    /// Optional factory that creates (and owns) the meter. When <see langword="null"/>, the instance creates its own
    /// meter and disposes it in <see cref="Dispose"/>.
    /// </param>
    public FSEntityFrameworkMetrics(IMeterFactory? meterFactory = null)
    {
        if (meterFactory != null)
        {
            _meter = meterFactory.Create(new MeterOptions(MeterName) { Version = MeterVersion });
        }
        else
        {
            _meter = new Meter(MeterName, MeterVersion);
            _ownsMeter = true;
        }

        var durationAdvice = new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBucketBoundaries };

        _repositoryOperations = _meter.CreateCounter<long>(
            "fs.efcore.repository.operations",
            unit: "{operation}",
            description: "Number of repository operations");

        _repositoryOperationErrors = _meter.CreateCounter<long>(
            "fs.efcore.repository.operation.errors",
            unit: "{error}",
            description: "Number of repository operations that failed");

        _repositoryOperationDuration = _meter.CreateHistogram<double>(
            "fs.efcore.repository.operation.duration",
            unit: "s",
            description: "Duration of repository operations",
            tags: null,
            advice: durationAdvice);

        _saveChanges = _meter.CreateCounter<long>(
            "fs.efcore.unit_of_work.save_changes",
            unit: "{call}",
            description: "Number of unit of work SaveChanges calls");

        _transactions = _meter.CreateCounter<long>(
            "fs.efcore.unit_of_work.transactions",
            unit: "{operation}",
            description: "Number of unit of work transaction operations");

        _cacheHits = _meter.CreateCounter<long>(
            "fs.efcore.unit_of_work.repository_cache.hits",
            unit: "{hit}",
            description: "Number of unit of work repository cache hits");

        _cacheMisses = _meter.CreateCounter<long>(
            "fs.efcore.unit_of_work.repository_cache.misses",
            unit: "{miss}",
            description: "Number of unit of work repository cache misses");

        _auditEntities = _meter.CreateCounter<long>(
            "fs.efcore.audit.entities",
            unit: "{entity}",
            description: "Number of entities stamped by the audit interceptor");

        _idGeneration = _meter.CreateCounter<long>(
            "fs.efcore.id_generation.generated",
            unit: "{id}",
            description: "Number of generated keys");

        _eventsDispatched = _meter.CreateCounter<long>(
            "fs.efcore.domain_event.dispatches",
            unit: "{event}",
            description: "Number of dispatched domain events");

        _eventHandlerErrors = _meter.CreateCounter<long>(
            "fs.efcore.domain_event.handler.errors",
            unit: "{error}",
            description: "Number of domain event handler failures");

        _eventDispatchDuration = _meter.CreateHistogram<double>(
            "fs.efcore.domain_event.dispatch.duration",
            unit: "s",
            description: "Duration of domain event dispatch",
            tags: null,
            advice: durationAdvice);

        _outboxMessages = _meter.CreateCounter<long>(
            "fs.efcore.outbox.messages",
            unit: "{message}",
            description: "Outbox publish results: published, failed, dead-lettered or lease lost");

        _outboxPublishDuration = _meter.CreateHistogram<double>(
            "fs.efcore.outbox.publish.duration",
            unit: "s",
            description: "Duration of outbox publish attempts",
            tags: null,
            advice: durationAdvice);
    }

    /// <summary>
    /// <see langword="true"/> when a listener is subscribed to any repository instrument; repository operations skip
    /// the timing work otherwise.
    /// </summary>
    internal bool RepositoryEnabled =>
        _repositoryOperations.Enabled || _repositoryOperationDuration.Enabled || _repositoryOperationErrors.Enabled;

    /// <summary>The library version without the source revision suffix (meter and activity source version).</summary>
    internal static string GetLibraryVersion()
    {
        var assembly = typeof(FSEntityFrameworkMetrics).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(informational))
        {
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational[..plus] : informational;
        }

        return assembly.GetName().Version?.ToString() ?? "0.0.0";
    }

    /// <summary>
    /// Records a repository operation
    /// </summary>
    /// <param name="operation">The operation name in lower_snake_case (for example <c>add</c>, <c>get_by_id</c>)</param>
    public void RecordRepositoryOperation(string operation)
    {
        _repositoryOperations.Add(1, new KeyValuePair<string, object?>(OperationTag, operation));
    }

    /// <summary>
    /// Records the result of one outbox message in a processor run
    /// </summary>
    /// <param name="outcome"><c>published</c>, <c>failed</c>, <c>dead_lettered</c> or <c>lease_lost</c></param>
    /// <param name="messageType">The stable type key of the message</param>
    public void RecordOutboxMessage(string outcome, string messageType)
    {
        _outboxMessages.Add(1,
            new KeyValuePair<string, object?>(OutboxOutcomeTag, outcome),
            new KeyValuePair<string, object?>(OutboxMessageTypeTag, messageType));
    }

    /// <summary>
    /// Records the duration of one outbox publish attempt
    /// </summary>
    /// <param name="messageType">The stable type key of the message</param>
    /// <param name="durationSeconds">The duration in seconds</param>
    /// <param name="errorType">The full name of the exception type when the publisher failed</param>
    public void RecordOutboxPublishDuration(string messageType, double durationSeconds, string? errorType = null)
    {
        if (errorType == null)
        {
            _outboxPublishDuration.Record(durationSeconds,
                new KeyValuePair<string, object?>(OutboxMessageTypeTag, messageType));
            return;
        }

        _outboxPublishDuration.Record(durationSeconds,
            new KeyValuePair<string, object?>(OutboxMessageTypeTag, messageType),
            new KeyValuePair<string, object?>(ErrorTypeTag, errorType));
    }

    /// <summary>
    /// Records a repository operation error
    /// </summary>
    /// <param name="operation">The operation name</param>
    /// <param name="errorType">The <c>error.type</c> value: the full name of the exception type</param>
    public void RecordRepositoryError(string operation, string errorType)
    {
        _repositoryOperationErrors.Add(1,
            new KeyValuePair<string, object?>(OperationTag, operation),
            new KeyValuePair<string, object?>(ErrorTypeTag, errorType));
    }

    /// <summary>
    /// Records the duration of a repository operation
    /// </summary>
    /// <param name="operation">The operation name</param>
    /// <param name="durationSeconds">The duration in seconds</param>
    /// <param name="errorType">The <c>error.type</c> value when the operation failed; <see langword="null"/> on success</param>
    public void RecordRepositoryDuration(string operation, double durationSeconds, string? errorType = null)
    {
        if (errorType is null)
        {
            _repositoryOperationDuration.Record(durationSeconds,
                new KeyValuePair<string, object?>(OperationTag, operation));
        }
        else
        {
            _repositoryOperationDuration.Record(durationSeconds,
                new KeyValuePair<string, object?>(OperationTag, operation),
                new KeyValuePair<string, object?>(ErrorTypeTag, errorType));
        }
    }

    /// <summary>
    /// Records a SaveChanges call
    /// </summary>
    /// <param name="success">Whether the operation succeeded</param>
    /// <param name="errorType">The <c>error.type</c> value when the save failed</param>
    public void RecordSaveChanges(bool success, string? errorType = null)
    {
        if (success || errorType is null)
        {
            _saveChanges.Add(1, new KeyValuePair<string, object?>(StatusTag, success ? "success" : "failure"));
        }
        else
        {
            _saveChanges.Add(1,
                new KeyValuePair<string, object?>(StatusTag, "failure"),
                new KeyValuePair<string, object?>(ErrorTypeTag, errorType));
        }
    }

    /// <summary>
    /// Records a transaction operation
    /// </summary>
    /// <param name="type">The transaction operation (begin, commit, rollback)</param>
    public void RecordTransaction(string type)
    {
        _transactions.Add(1, new KeyValuePair<string, object?>(TransactionOperationTag, type));
    }

    /// <summary>
    /// Records a repository cache hit
    /// </summary>
    public void RecordCacheHit()
    {
        _cacheHits.Add(1);
    }

    /// <summary>
    /// Records a repository cache miss
    /// </summary>
    public void RecordCacheMiss()
    {
        _cacheMisses.Add(1);
    }

    /// <summary>
    /// Records entities processed by the audit interceptor
    /// </summary>
    /// <param name="state">The entity state (added, modified, deleted)</param>
    /// <param name="count">The number of entities</param>
    public void RecordAuditEntities(string state, int count = 1)
    {
        _auditEntities.Add(count, new KeyValuePair<string, object?>(EntityStateTag, state));
    }

    /// <summary>
    /// Records an ID generation
    /// </summary>
    /// <param name="keyType">The key type name</param>
    public void RecordIdGeneration(string keyType)
    {
        _idGeneration.Add(1, new KeyValuePair<string, object?>(KeyTypeTag, keyType));
    }

    /// <summary>
    /// Records a domain event dispatch
    /// </summary>
    /// <param name="eventType">The event type name</param>
    public void RecordEventDispatched(string eventType)
    {
        _eventsDispatched.Add(1, new KeyValuePair<string, object?>(EventTypeTag, eventType));
    }

    /// <summary>
    /// Records a domain event handler error
    /// </summary>
    /// <param name="eventType">The event type name</param>
    /// <param name="handlerType">The handler type name</param>
    public void RecordEventHandlerError(string eventType, string handlerType)
    {
        _eventHandlerErrors.Add(1,
            new KeyValuePair<string, object?>(EventTypeTag, eventType),
            new KeyValuePair<string, object?>(HandlerTypeTag, handlerType));
    }

    /// <summary>
    /// Records the duration of a domain event dispatch
    /// </summary>
    /// <param name="eventType">The event type name</param>
    /// <param name="durationSeconds">The duration in seconds</param>
    public void RecordEventDispatchDuration(string eventType, double durationSeconds)
    {
        _eventDispatchDuration.Record(durationSeconds,
            new KeyValuePair<string, object?>(EventTypeTag, eventType));
    }

    /// <summary>
    /// Disposes the meter when this instance created it. A meter created by an <see cref="IMeterFactory"/> belongs to
    /// the factory and is left alone.
    /// </summary>
    public void Dispose()
    {
        if (_ownsMeter)
            _meter.Dispose();
    }
}
