# Transactional outbox

An integration event has to leave the process (a message broker, another service) exactly when the business change
that raised it is committed. Publishing inside `SaveChanges` cannot guarantee that: the broker may accept the message
and the transaction then roll back, or the commit succeed and the publish fail. The outbox writes the event into a
table **in the same transaction** as the business data and publishes it afterwards.

The outbox is opt-in and provider-agnostic (no provider-specific SQL, no hosting dependency).

## Setup

```csharp
public sealed class OrderPlaced(Guid orderId, decimal total) : DomainEvent, IIntegrationEvent
{
    public Guid OrderId { get; } = orderId;
    public decimal Total { get; } = total;
}

services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
services.AddSingleton<IOutboxPublisher, BrokerPublisher>();   // yours
services.AddFSEntityFramework<AppDbContext>()
    .WithOutbox(o => o
        .RegisterType<OrderPlaced>("orders.placed.v1")
        .RegisterType<OrderCancelled>("orders.cancelled.v1"))
    .Build();

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyOutbox();                        // table "OutboxMessages"; ApplyOutbox("Outbox", "messaging")
    }
}
```

`ApplyOutbox()` maps `OutboxMessage` (key `Id`, `LockId` as concurrency token, an index on `(ProcessedAt, OccurredAt)`);
add the table to your migrations. A context that saves integration events without the mapping fails with a message
that names `ApplyOutbox()`; contexts that never raise integration events do not need it.

| Option | Default | Meaning |
|---|---|---|
| `RegisterType<TEvent>(key)` | | The stable key stored for an event type. Required for every integration event type. |
| `MaxAttempts` | `10` | Failed publishes (or claims without a recorded result) after which a message is dead-lettered. |
| `LeaseDuration` | 1 minute | How long a claim keeps other processors away. Make it longer than a publish takes. |
| `RetryDelay` | `min(2^n s, 5 min)` | `Func<int, TimeSpan>`: wait after the n-th failed publish (`OutboxOptions.DefaultRetryDelay`). Zero or negative retries on the next run; values above `OutboxOptions.MaxRetryDelay` (1 day) are limited to it; a delegate that throws falls back to the default. |
| `JsonSerializerOptions` | `JsonSerializerDefaults.Web` | Payload serialization, both ways. |

### Type keys

The stored type is a key you choose (`orders.placed.v1`), never the CLR or assembly-qualified name, so renaming or
moving a class does not orphan stored messages, and a stored row cannot name an arbitrary type to deserialize. Keys
are unique both ways and at most 256 characters. An integration event without a key aborts the save
(`InvalidOperationException`) before anything is changed. To map keys differently, register your own
`IOutboxTypeResolver` (it replaces the default).

Payloads are System.Text.Json documents. `DomainEvent.EventId` and `OccurredOn` have public `init` accessors, so they
are restored on deserialization, also by a source-generated `JsonSerializerContext` (which cannot use non-public
members). Other get-only properties need a constructor parameter of the same name (records and primary constructors do
this). `OccurredOn` set through `init` is normalized to UTC like the constructor's; `EventId` can be set by the
application (an id from elsewhere) and is then kept as is. Payloads are serialized through `JsonTypeInfo`; without a
resolver of your own, `WithOutbox()` sets System.Text.Json's reflection resolver. For trimmed or native AOT
applications use source generation: `o.JsonSerializerOptions.TypeInfoResolver = MyJsonContext.Default` (or
`o.JsonSerializerOptions.TypeInfoResolverChain.Insert(0, MyJsonContext.Default)`), with every integration event type
in the context.

`WithOutbox()` is annotated `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]` **unconditionally**: the analyzer
cannot see which resolver the options get, so a trimmed or AOT build warns (IL2026/IL3050) at the call even with a
source-generated resolver. Once every event type is in your `JsonSerializerContext`, suppress the warnings at the call
site:

```csharp
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Outbox payloads use the source-generated MyJsonContext, which contains every integration event.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Outbox payloads use the source-generated MyJsonContext, which contains every integration event.")]
static void AddOutbox(IFSEntityFrameworkBuilder builder) =>
    builder.WithOutbox(o =>
    {
        o.JsonSerializerOptions.TypeInfoResolver = MyJsonContext.Default;
        o.RegisterType<OrderPlaced>("orders.placed.v1");
    });
```

(or `#pragma warning disable IL2026, IL3050` around the call). An event type missing from the context then fails at
the save with a `NotSupportedException` instead of being trimmed silently.

## Writing: one transaction

Raise integration events like any domain event (`RaiseDomainEvent` / `AddDomainEvent`). On every `SaveChanges`/
`SaveChangesAsync` the library adds one `OutboxMessage` per pending integration event of the tracked entities to the
same context, so the rows are inserted by the same command batch and transaction as the business changes: a failed
save stores neither. The events are removed from their entities after the save succeeded (with `WithDomainEvents()`
the dispatch already cleared them).

Each event gets exactly one row per context. A row that was added but not saved (the database rejected the save, a
domain event dispatcher threw) stays `Added` in the change tracker, like the business entities, and the retried save
writes it once. The synchronous `SaveChanges()` that refuses handled events adds no row: its events guard throws with
nothing changed, and the later save writes them. If the row leaves the change tracker (`ChangeTracker.Clear()`, a
pooled context returned to the pool) while its event is still pending on an entity, the event is written again by the
next save. If instead the entity that raised the event leaves the change tracker (the application drops the
aggregate after a failed save), its unsaved row is detached at the next save, so a message is never saved without its
business data; an entity that is deleted (still tracked as `Deleted`) keeps its row. `SaveChanges(acceptAllChangesOnSuccess: false)`
behaves as for any entity: the rows stay `Added` until `AcceptAllChanges()`.

| Column | Value |
|---|---|
| `Id` | GUID v7 (the registered `TimeProvider`); the idempotency key for consumers |
| `Type` | the registered key |
| `Payload` | the serialized event |
| `OccurredAt` | write time (UTC, whole microseconds), **strictly increasing per process** |
| `CorrelationId` | `IIntegrationEvent.CorrelationId` (default interface member, `null` unless the event implements it) |
| `ProcessedAt`, `Attempts`, `ClaimCount`, `LastError`, `DeadLetteredAt`, `LockedUntil`, `LockId` | set by the processor |

`OccurredAt` is truncated to microseconds (PostgreSQL's precision, so every provider stores the same value) and moved
forward by one microsecond when it would not be after the previous message of the same `TimeProvider`. Messages of one
process therefore never share a timestamp, and ordering by it keeps their write order, also within one save and on
SQL Server (whose `uniqueidentifier` order differs from the GUID v7 order).

### Integration events are domain events too

`IIntegrationEvent` extends `IDomainEvent`. With `WithDomainEvents()`:

- handlers registered for an integration event type run in-process during the save, like any domain event handler,
  **and** the event is written to the outbox. Use handlers for in-process reactions, the publisher for the outside;
- the outbox adds the rows of the pending integration events **before** the dispatch (which clears the events and may
  throw), so a failing dispatch never loses them; integration events that handlers raise on tracked entities during
  the dispatch get their rows after it (same save, same transaction);
- every event is serialized before anything changes: an event without a type key aborts the save before the dispatch,
  with entities and events untouched;
- the synchronous `SaveChanges()` keeps its rule: it throws, before anything is saved, when a pending event has
  handlers; the events stay pending and their rows stay `Added`, so the `SaveChangesAsync()` that follows writes each
  once. An integration event without handlers is written by the synchronous save as well.

Without `WithDomainEvents()`, integration events are written and removed; other domain events stay on the entities as
before.

### With audit and optimistic concurrency

The outbox write runs after audit and soft delete and before the aggregate version step of
`WithOptimisticConcurrency()`. `RaiseDomainEvent` increments the aggregate version, so two concurrent saves that raise
events on the same aggregate conflict; the loser gets `ConcurrencyConflictException` and its outbox rows are rolled
back with it.

## Publishing

Implement `IOutboxPublisher`; `OutboxProcessor<TContext>` (registered as a singleton) calls it.

```csharp
public sealed class BrokerPublisher(IBrokerClient broker) : IOutboxPublisher
{
    public async ValueTask PublishAsync(OutboxEnvelope envelope, CancellationToken cancellationToken) =>
        await broker.SendAsync(
            topic: envelope.Type,
            messageId: envelope.MessageId,            // consumers deduplicate on this
            body: envelope.Message,
            cancellationToken);
}
```

`ProcessPendingAsync(batchSize, cancellationToken)` creates a scope, resolves the context and the publisher from it,
reads up to `batchSize` pending messages (not processed, not dead-lettered, `LockedUntil` null or past) oldest first,
and for each:

1. **claims** it: writes a new `LockId`, `ClaimCount + 1` and `LockedUntil = now + LeaseDuration`. `LockId` is a
   concurrency token, so the update succeeds only if the row still holds the `LockId` the processor read. If another
   processor claimed or completed the message in between, the claim conflicts and the message is skipped;
2. deserializes the payload and calls `PublishAsync`;
3. **records the result** with the same token: `ProcessedAt` on success; on failure `Attempts + 1`, `LastError` and
   `LockedUntil = now + RetryDelay(Attempts)` (2 s, 4 s, 8 s, ... up to 5 minutes by default), and `DeadLetteredAt` once
   `Attempts` reaches `MaxAttempts`. `LockId` is kept: it changes only with the next claim.

`LockedUntil` therefore means **"not available before"**: the end of the lease while a processor holds the message,
the retry time after a failure, `null` when the message is available. A broker outage does not burn the attempts of
a message in quick succession; with the defaults a message is dead-lettered after about 14 minutes of failures (10 attempts).

`ClaimCount` counts towards `MaxAttempts` too. A message whose publish never records a result (it crashes the
process, or always outlives its lease) is not claimed forever: the claim after `MaxAttempts` claims dead-letters it
with `LastError` "Claimed N times without a recorded result ...", without publishing it again.

It returns the number of messages published and recorded. A type key that does not resolve, or a payload that does not
deserialize into an `IIntegrationEvent`, dead-letters the message at once (no retry can fix it). Dead-lettered
messages are never published again; inspect them through `DeadLetteredAt` and `LastError`, fix the cause and requeue
them:

```csharp
await processor.RequeueDeadLetteredAsync(m => m.Type == "orders.placed.v1", cancellationToken);   // or all: no filter
```

`RequeueDeadLetteredAsync` is one set-based update (`ExecuteUpdateAsync`): it clears `DeadLetteredAt`, `Attempts`,
`ClaimCount` and `LockedUntil`, writes a new `LockId` and keeps `LastError`.

`LastError` is `"<exception type>: <message>"`, without stack trace or inner exceptions, cut to 2000 characters (never
in the middle of a surrogate pair). The message of the exception your publisher throws is stored as it is, so do not
put secrets into it.

### At least once

A message can be published more than once:

- the process stops, or the result cannot be saved, after `PublishAsync` returned;
- a publish takes longer than `LeaseDuration`: another processor claims the expired lease and publishes again; the
  first one then cannot record its result (`lease_lost` in the metrics) and the second one's result stands;
- the cancellation token is cancelled during `PublishAsync`: the exception propagates, the message stays leased and is
  published again after the lease expires.

**Make the publisher and the consumers idempotent**, for example by deduplicating on `OutboxEnvelope.MessageId` (stable
across retries).

**Ordering is best effort.** Messages are taken oldest first, but a failed message waits for its retry delay while
the next ones go ahead, and parallel processors interleave. `OccurredAt` is strictly increasing within one process
only: messages written by different servers are ordered by their clocks, so clock skew between servers (and two
transactions that commit in a different order than they wrote) can reorder them. Consumers that need a strict order
must enforce it themselves (for example with a per-aggregate version in the event). Once `PublishAsync` returned, the result is saved even if
the token is cancelled, to avoid a needless second publish.

### Several processors

Any number of processors, in one process or many, may run against the same table: the optimistic claim needs no row
locks or provider-specific SQL (`SKIP LOCKED`, `UPDLOCK`). Two processors that read the same message cannot both claim
it; one gets a concurrency conflict and skips it. Conflicts on `OutboxMessage` are never translated into
`ConcurrencyConflictException` (that is for aggregate roots only).

### Scheduling

The core package does not depend on `Microsoft.Extensions.Hosting`. Run the processor from your host, for example:

```csharp
public sealed class OutboxWorker(OutboxProcessor<AppDbContext> processor, TimeProvider time, ILogger<OutboxWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // Drain: keep going while full batches come back
                while (await processor.ProcessPendingAsync(100, stoppingToken) == 100)
                {
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Outbox processing failed");   // database down, ...: retried on the next tick
            }
        }
    }
}

services.AddHostedService<OutboxWorker>();
```

`OutboxProcessor<TContext>` is a singleton, so it can be injected into a hosted service directly; it creates its own
scope per run. Passing the registered `TimeProvider` to `PeriodicTimer` keeps the worker testable with a fake clock.

### Cleanup

`PurgeProcessedAsync(olderThan)` deletes the messages processed before `now - olderThan` with one set-based
`ExecuteDeleteAsync` and returns the number of rows. Pending and dead-lettered messages are kept.

```csharp
await processor.PurgeProcessedAsync(TimeSpan.FromDays(7), cancellationToken);
```

## Multi-tenancy

`OutboxMessage` has no tenant column and is not an `ITenantEntity`, so tenant query filters do not apply to it: the
processor runs without a tenant scope and sees the messages of every tenant. Put the tenant into the event payload
(or `CorrelationId`) if the publisher or the consumers need it.

## Metrics and tracing

With `WithMetrics()` the processor records `fs.efcore.outbox.messages` (attribute `fs.efcore.outbox.outcome`:
`published`, `failed`, `dead_lettered`, `lease_lost`; and `fs.efcore.outbox.message.type`, the type key) and the
`fs.efcore.outbox.publish.duration` histogram. With `WithTracing()` every publish attempt is an
`fs.efcore.outbox.publish` activity with the type key and message id, status `Error` and `error.type` on failure. See
[metrics, tracing and logging](metrics.md).
