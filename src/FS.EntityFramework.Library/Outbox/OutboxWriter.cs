using System.Runtime.CompilerServices;
using System.Text.Json;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.GuidV7.Generators;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FS.EntityFramework.Library.Outbox;

/// <summary>
/// Writes the pending integration events of a save into <see cref="OutboxMessage"/> rows of the same context (scoped,
/// registered by <c>WithOutbox()</c>). The save bridge runs it around the domain event interceptor, which clears the
/// events it dispatches and may throw:
/// <list type="bullet">
/// <item>asynchronous save: <see cref="Capture"/> adds the rows of the pending events before the dispatch, so a dispatch
/// that throws cannot lose them (they stay <c>Added</c> for the retried save);</item>
/// <item>synchronous save: <see cref="Prepare"/> only serializes before the events guard, which must find nothing
/// changed when it refuses the save; the rows are added after it;</item>
/// <item><see cref="Write"/>, after the dispatch, adds the prepared rows and those of events handlers raised;</item>
/// <item><see cref="Complete"/>, after a successful save, removes the saved events from their entities.</item>
/// </list>
/// Each written event is remembered per context with its row and the entity that raised it, so no event is written
/// twice (a failed save and its retry, a refused synchronous save and the asynchronous one). An event whose row left
/// the change tracker (cleared, pooled context reset) is written again; an unsaved row whose entity is no longer
/// tracked (the application dropped the aggregate) is detached, so it can never be saved without its business data.
/// </summary>
internal sealed class OutboxWriter(IOutboxTypeResolver typeResolver, OutboxOptions options, TimeProvider timeProvider)
{
    private sealed record WrittenEvent(OutboxMessage Row, IHasDomainEvents Source);

    /// <summary>A serialized, not yet added event.</summary>
    internal readonly record struct PreparedEvent(IIntegrationEvent Event, IHasDomainEvents Source, OutboxMessage Row);

    // Per context (weak: contexts stay collectable): written event -> its row and source. The events are held
    // strongly: after a failed dispatch only this table references them, and losing the entry would leave its unsaved
    // row unpruned. Entries leave on save, prune and pool reset; the rest go with the context.
    private static readonly ConditionalWeakTable<DbContext, Dictionary<IIntegrationEvent, WrittenEvent>> Written = new();

    // Monotonic: the ids of one scope increase also within one millisecond
    private readonly GuidV7Generator _ids = new(timeProvider, monotonic: true);

    /// <summary>
    /// Serializes every pending integration event that has no row yet, changing nothing. A missing type key throws
    /// here, with entities, events and change tracker as they were.
    /// </summary>
    public List<PreparedEvent> Prepare(DbContext context)
    {
        var written = Written.GetValue(context, static _ => new(ReferenceEqualityComparer.Instance));
        var prepared = new List<PreparedEvent>();
        var seen = new HashSet<IIntegrationEvent>(ReferenceEqualityComparer.Instance);
        foreach (var (source, domainEvent) in Pending(context))
        {
            if (seen.Add(domainEvent) && !(written.TryGetValue(domainEvent, out var known) && context.Entry(known.Row).State != EntityState.Detached))
                prepared.Add(new PreparedEvent(domainEvent, source, default!));
        }

        if (prepared.Count == 0)
            return prepared;

        OutboxModel.EnsureMapped(context);
        return prepared.ConvertAll(p => p with { Row = ToMessage(p.Event) });
    }

    /// <summary>Asynchronous save, before the dispatch: adds the rows of the pending events.</summary>
    public void Capture(DbContext? context)
    {
        if (context == null)
            return;

        Add(context, Prepare(context));
    }

    /// <summary>
    /// After the dispatch: detaches orphaned rows, then adds the <paramref name="prepared"/> rows and those of events
    /// raised since.
    /// </summary>
    public void Write(DbContext? context, List<PreparedEvent>? prepared)
    {
        if (context == null)
            return;

        Prune(context);
        if (prepared != null)
            Add(context, prepared);
        Add(context, Prepare(context));
    }

    /// <summary>
    /// After a successful save: removes the events whose rows were saved from their entities and forgets them. Rows
    /// still <c>Added</c> (<c>SaveChanges(acceptAllChangesOnSuccess: false)</c>) are kept until a later save.
    /// </summary>
    public void Complete(DbContext? context)
    {
        if (context == null || !Written.TryGetValue(context, out var written))
            return;

        foreach (var (domainEvent, known) in written.ToList())
        {
            var state = context.Entry(known.Row).State;
            if (state == EntityState.Added)
                continue;
            if (state != EntityState.Detached)
                known.Source.RemoveDomainEvent(domainEvent);
            written.Remove(domainEvent);
        }
    }

    /// <summary>Forgets the written events of <paramref name="context"/> (pooled context returned to the pool).</summary>
    internal static void Reset(DbContext context) => Written.Remove(context);

    /// <summary>
    /// Detaches unsaved rows whose source entity is no longer tracked (a Deleted source keeps its row) and forgets
    /// events whose row left the change tracker (they are written again while still pending).
    /// </summary>
    private static void Prune(DbContext context)
    {
        if (!Written.TryGetValue(context, out var written))
            return;

        foreach (var (domainEvent, known) in written.ToList())
        {
            var row = context.Entry(known.Row);
            if (row.State == EntityState.Detached)
                written.Remove(domainEvent);
            else if (row.State == EntityState.Added && context.Entry(known.Source).State == EntityState.Detached)
            {
                row.State = EntityState.Detached;
                written.Remove(domainEvent);
            }
        }
    }

    private static void Add(DbContext context, List<PreparedEvent> prepared)
    {
        if (prepared.Count == 0)
            return;

        var written = Written.GetValue(context, static _ => new(ReferenceEqualityComparer.Instance));
        var set = context.Set<OutboxMessage>();
        foreach (var (domainEvent, source, row) in prepared)
        {
            set.Add(row);
            written[domainEvent] = new WrittenEvent(row, source);
        }
    }

    private OutboxMessage ToMessage(IIntegrationEvent integrationEvent)
    {
        var type = integrationEvent.GetType();
        var key = typeResolver.GetTypeKey(type);
        if (string.IsNullOrEmpty(key) || key.Length > OutboxMessage.MaxTypeLength)
            throw new InvalidOperationException(
                $"The outbox type key of {type.FullName} must have 1 to {OutboxMessage.MaxTypeLength} characters.");

        return new OutboxMessage
        {
            Id = _ids.Generate(),
            Type = key,
            // Through JsonTypeInfo: trim/AOT-safe with a source-generated resolver in the options, reflection otherwise
            Payload = JsonSerializer.Serialize(integrationEvent, options.JsonSerializerOptions.GetTypeInfo(type)),
            OccurredAt = OutboxClock.Next(timeProvider),
            CorrelationId = integrationEvent.CorrelationId
        };
    }

    private static List<(IHasDomainEvents Entity, IIntegrationEvent Event)> Pending(DbContext context) =>
        context.ChangeTracker.Entries<IHasDomainEvents>()
            .Select(entry => entry.Entity)
            .Where(entity => entity.DomainEvents.Count > 0)
            .ToList()
            .SelectMany(entity => entity.DomainEvents.OfType<IIntegrationEvent>().Select(e => (entity, e)))
            .ToList();
}

/// <summary>The outbox steps of one bridge call (they share the events prepared by a synchronous save).</summary>
internal sealed class OutboxSaveSteps(OutboxWriter writer, bool synchronousSaving)
{
    private readonly OutboxWriter _writer = writer;
    private List<OutboxWriter.PreparedEvent>? _prepared;

    /// <summary>Runs before the domain event interceptor.</summary>
    public ISaveChangesInterceptor Capture => new CaptureStep(this);

    /// <summary>Runs after the domain event interceptor; also completes the save.</summary>
    public ISaveChangesInterceptor Write => new WriteStep(this);

    private void OnCapture(DbContext? context)
    {
        if (context == null)
            return;
        if (synchronousSaving)
            _prepared = _writer.Prepare(context); // the events guard comes next: change nothing yet
        else
            _writer.Capture(context);
    }

    private sealed class CaptureStep(OutboxSaveSteps steps) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            steps.OnCapture(eventData.Context);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            steps.OnCapture(eventData.Context);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class WriteStep(OutboxSaveSteps steps) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            steps._writer.Write(eventData.Context, steps._prepared);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            steps._writer.Write(eventData.Context, steps._prepared);
            return ValueTask.FromResult(result);
        }

        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            steps._writer.Complete(eventData.Context);
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            steps._writer.Complete(eventData.Context);
            return ValueTask.FromResult(result);
        }
    }
}

/// <summary>Outbox timestamps: UTC, whole microseconds.</summary>
internal static class OutboxClock
{
    private sealed class State
    {
        public readonly Lock Gate = new();
        public long LastTicks;
    }

    // Per TimeProvider instance (normally one per container); weak, so containers and their clocks stay collectable
    private static readonly ConditionalWeakTable<TimeProvider, State> States = new();

    /// <summary>The current time, truncated to microseconds.</summary>
    public static DateTime Now(TimeProvider timeProvider) => new(Truncate(timeProvider.GetUtcNow().UtcTicks), DateTimeKind.Utc);

    /// <summary>
    /// The current time truncated to microseconds, but at least one microsecond after the previous value returned for
    /// the same <paramref name="timeProvider"/>: messages written by one process never share an
    /// <see cref="OutboxMessage.OccurredAt"/>, so ordering by it keeps their write order on every provider.
    /// </summary>
    public static DateTime Next(TimeProvider timeProvider)
    {
        var state = States.GetValue(timeProvider, static _ => new State());
        var ticks = Truncate(timeProvider.GetUtcNow().UtcTicks);
        lock (state.Gate)
        {
            if (ticks <= state.LastTicks)
                ticks = state.LastTicks + TimeSpan.TicksPerMicrosecond;
            state.LastTicks = ticks;
        }

        return new DateTime(ticks, DateTimeKind.Utc);
    }

    private static long Truncate(long ticks) => ticks - ticks % TimeSpan.TicksPerMicrosecond;
}

/// <summary>Model checks shared by the writer and the processor.</summary>
internal static class OutboxModel
{
    public static void EnsureMapped(DbContext context)
    {
        if (context.Model.FindEntityType(typeof(OutboxMessage)) == null)
            throw new InvalidOperationException(
                $"The outbox is enabled but {context.GetType().Name} does not map OutboxMessage. Call " +
                "modelBuilder.ApplyOutbox() in OnModelCreating (and add the table to your migrations).");
    }
}
