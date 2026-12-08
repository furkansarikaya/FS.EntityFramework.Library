# Metrics, tracing and logging

## Metrics

`WithMetrics()` registers `FSEntityFrameworkMetrics` (singleton), which publishes through `System.Diagnostics.Metrics`
on the meter **`FS.EntityFramework.Library`** (version = package version, for example `11.0.0`). Metrics are off unless
you call it; no package dependency is added.

When an `IMeterFactory` is registered (`services.AddMetrics()`, or any ASP.NET Core / generic host), the meter is
created by that factory and belongs to it: the factory disposes it with the container, and meters of different
containers stay separate. Without a factory, `FSEntityFrameworkMetrics` creates its own meter and disposes it.

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithMetrics()
    .Build();

services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter(FSEntityFrameworkMetrics.MeterName));
```

Names follow the OpenTelemetry conventions: an `fs.efcore.` prefix, durations in seconds (`s`), annotation units such as
`{operation}` for counts, attributes in the `fs.efcore.` namespace, and the standard `error.type` attribute (the full
name of the exception type) on failures.

| Instrument | Type | Unit | Attributes | Recorded by |
|---|---|---|---|---|
| `fs.efcore.repository.operations` | counter | `{operation}` | `fs.efcore.operation` | every `BaseRepository` operation and every `DomainRepository` specification query (see below), successful or not |
| `fs.efcore.repository.operation.errors` | counter | `{error}` | `fs.efcore.operation`, `error.type` | `BaseRepository`, `DomainRepository`: failed operations |
| `fs.efcore.repository.operation.duration` | histogram | `s` | `fs.efcore.operation`, `error.type` (failed operations only) | `BaseRepository`, `DomainRepository` |
| `fs.efcore.unit_of_work.save_changes` | counter | `{call}` | `fs.efcore.status` (`success`/`failure`), `error.type` (failures) | `UnitOfWork.SaveChangesAsync` |
| `fs.efcore.unit_of_work.transactions` | counter | `{operation}` | `fs.efcore.transaction.operation` (`begin`/`commit`/`rollback`) | `UnitOfWork` (also the rollback on `Dispose()` of an open transaction) |
| `fs.efcore.unit_of_work.repository_cache.hits` | counter | `{hit}` | | `UnitOfWork.GetRepository` |
| `fs.efcore.unit_of_work.repository_cache.misses` | counter | `{miss}` | | `UnitOfWork.GetRepository` |
| `fs.efcore.audit.entities` | counter | `{entity}` | `fs.efcore.entity.state` (`added`/`modified`/`deleted`) | audit interceptor (`deleted`: entities soft-deleted by the save; an `ISoftDelete` entity that ends up hard-deleted with its principal is not counted) |
| `fs.efcore.id_generation.generated` | counter | `{id}` | `fs.efcore.key.type` | key generation (on `Add()` and at save) |
| `fs.efcore.domain_event.dispatches` | counter | `{event}` | `fs.efcore.event.type` | `DomainEventDispatcher` |
| `fs.efcore.domain_event.handler.errors` | counter | `{error}` | `fs.efcore.event.type`, `fs.efcore.handler.type` | `DomainEventDispatcher` |
| `fs.efcore.domain_event.dispatch.duration` | histogram | `s` | `fs.efcore.event.type` | `DomainEventDispatcher` |
| `fs.efcore.outbox.messages` | counter | `{message}` | `fs.efcore.outbox.outcome` (`published`/`failed`/`dead_lettered`/`lease_lost`), `fs.efcore.outbox.message.type` | `OutboxProcessor<TContext>`: the result of each claimed message |
| `fs.efcore.outbox.publish.duration` | histogram | `s` | `fs.efcore.outbox.message.type`, `error.type` (failed or cancelled publishes only) | `OutboxProcessor<TContext>`: each `IOutboxPublisher.PublishAsync` call |

`fs.efcore.operation` values (lower_snake_case): `add`, `update`, `delete`, `hard_delete`, `restore`, `bulk_insert`,
`bulk_update`, `bulk_delete`, `save_changes`, `get`, `get_by_id`, `get_all`, `get_with_includes`,
`get_with_include_string`, `first_or_default`, `single_or_default`, `any`, `exists`, `find`, `count`, `get_paged`,
`get_paged_with_filter`, `get_cursor_paged`, `get_keyset_paged`, `get_keyset_paged_with_filter`, `get_by_ids`,
`max_by`, `min_by`, `stream` (measured from the first row request to the end of the enumeration). `DomainRepository`
specification queries use the same names where the
query is the same (`find`, `any`, `count`, `first_or_default`, `single_or_default`, `get_by_id` with a selector) plus
`find_with_selector`, `find_paged` and `find_keyset_paged`; its `GetByIdAsync`, `AddAsync`, `UpdateAsync` and `RemoveAsync` delegate to the
`IRepository` and are measured there (`get_by_id`, `add`, `update`, `delete`). Projection overloads use the name of the
method they mirror.

Type attributes (`error.type`, `fs.efcore.event.type`, `fs.efcore.handler.type`, `fs.efcore.key.type`,
`fs.efcore.entity.type`) always hold the full type name, for example `MyApp.Orders.OrderPlaced` or `System.Guid`.
`fs.efcore.outbox.message.type` is the registered outbox type key (for example `orders.placed.v1`), not a CLR name.

Every repository operation records one count and one duration, and one error when it throws. A call that another
repository operation makes itself is part of that operation and is not counted again: `AddAsync(saveChanges: true)` is
one `add` whose duration includes the save, `DeleteAsync(id)` is one `delete` (not `get_by_id` + `delete` +
`save_changes`). Domain event handlers run outside the operation that saved the events, so their repository calls are
counted. This relies on the default `DomainEventDispatcher`: with your own `IDomainEventDispatcher`, repository calls
of handlers that run during `AddAsync(saveChanges: true)` (or another repository save) count as part of that operation
and are not counted on their own; they still get their own child activities.

Both histograms advise the OpenTelemetry database-client bucket boundaries (`0.001, 0.005, 0.01, 0.05, 0.1, 0.5, 1, 5,
10` seconds); a view in your exporter configuration overrides them. Durations are measured with the registered
`TimeProvider` (`GetTimestamp`/`GetElapsedTime`), so they are deterministic under a `FakeTimeProvider`. While no
listener is subscribed to the repository instruments, repository operations skip the measurement work entirely.

## Tracing

`WithTracing()` turns on activities (spans) from `FSEntityFrameworkTracing.ActivitySource`, named
**`FS.EntityFramework.Library`** (`FSEntityFrameworkTracing.ActivitySourceName`, version = package version). Tracing is
off unless you call it, and even then an activity is created only while a listener samples the source
(`ActivitySource.HasListeners()`), so an application without a tracer pays nothing.

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithTracing()
    .Build();

services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(FSEntityFrameworkTracing.ActivitySourceName));
```

A hand-written `ActivityListener` should match the source by name
(`ShouldListenTo = s => s.Name == FSEntityFrameworkTracing.ActivitySourceName`; `ActivitySourceName` is a constant).
Comparing with `FSEntityFrameworkTracing.ActivitySource` can run the static initializer from inside the source's own
constructor notification, where the field is still `null`, and the listener would then never listen. `WithTracing()`
creates the source up front to make that unlikely, but matching by name is always safe.

| Activity | Attributes | Started by |
|---|---|---|
| `fs.efcore.repository.<operation>` (for example `fs.efcore.repository.add`) | `fs.efcore.operation`, `fs.efcore.entity.type` (full type name) | every `BaseRepository` operation and `DomainRepository` specification query; nested calls (the save of `AddAsync(saveChanges: true)`) are child activities |
| `fs.efcore.unit_of_work.save_changes` | | `UnitOfWork.SaveChangesAsync` |
| `fs.efcore.unit_of_work.transaction.begin` / `.commit` / `.rollback` | `fs.efcore.transaction.operation` | `UnitOfWork` transaction methods |
| `fs.efcore.domain_event.dispatch` | `fs.efcore.event.type`, `fs.efcore.handler.count` | `DomainEventDispatcher`, one per event |
| `fs.efcore.domain_event.dispatch_after_save` | `fs.efcore.event.type`, `fs.efcore.handler.count` | `DomainEventDispatcher`, one per event when the [post-save handlers](domain-events.md#post-save-handlers) run |
| `fs.efcore.outbox.publish` | `fs.efcore.outbox.message.type`, `fs.efcore.outbox.message.id` | `OutboxProcessor<TContext>`, one per publish attempt |

A failed operation sets the activity status to `Error` and adds `error.type` (the full name of the exception type); the
exception message is not copied into the trace, as it can carry data. A domain event dispatch is an error when one of
its handlers failed, although the failure is isolated and the save continues. A save that converts deletes into soft
deletes adds `fs.efcore.soft_delete.count` to the library's save activity (`fs.efcore.repository.save_changes` or
`fs.efcore.unit_of_work.save_changes`); activities of other sources (an incoming request, ...) are never modified, so a
`DbContext.SaveChangesAsync()` called directly carries no such attribute. The activity source is static and lives for
the process.

## Logging

`WithDetailedLogging(enableSensitiveDataLogging = false)` configures EF Core diagnostics for the context:

- `EnableDetailedErrors()` (always), `EnableSensitiveDataLogging()` when requested;
- EF Core's log goes to the application's `ILoggerFactory` (`UseLoggerFactory`), so your logging configuration
  (`Logging:LogLevel:Microsoft.EntityFrameworkCore…`) decides what is written.

The options are `DbContextLoggerOptions`:

| Option | Default | Meaning |
|---|---|---|
| `EnableDetailedErrors` | `true` | EF Core detailed errors |
| `EnableSensitiveDataLogging` | `false` | parameter values in logs and exceptions (development only) |
| `LogToConsole` | `false` | write EF Core's log to the console instead of `ILoggerFactory` |
| `MinimumLevel` | `Information` | level for the console output only |

```csharp
services.Configure<DbContextLoggerOptions>(o => o.LogToConsole = true);   // 10.x behavior
```

Filter values are bound as SQL parameters, so they appear in logs only with sensitive data logging on.

Contexts configured by `Build()` get these settings automatically. A context that builds its own options in
`OnConfiguring` can apply them with `optionsBuilder.ApplyFSEntityFrameworkLogging(serviceProvider)` (namespace
`FS.EntityFramework.Library.Extensions`); `modelBuilder.ApplyFSEntityFrameworkConfigurations(serviceProvider)` applies
the soft delete model configuration the same way (both read the registered `IFluentConfigurationApplier` /
`IDbContextLoggingConfiguration`).
