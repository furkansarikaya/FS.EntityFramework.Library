# Metrics and logging

## Metrics

`WithMetrics()` registers `FSEntityFrameworkMetrics` (singleton), which publishes through
`System.Diagnostics.Metrics` on the meter **`FS.EntityFramework.Library`** (version = package version). Metrics are off
unless you call it; no package dependency is added.

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithMetrics()
    .Build();

services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter("FS.EntityFramework.Library"));
```

| Instrument | Type | Unit | Tags | Recorded by |
|---|---|---|---|---|
| `repository.operations` | counter | | `operation` | `BaseRepository` (add, update, delete, query, bulk_insert, bulk_delete) |
| `repository.operations.errors` | counter | | `operation`, `error_type` | `BaseRepository` |
| `repository.operation.duration` | histogram | ms | `operation` | `BaseRepository` |
| `unitofwork.savechanges` | counter | | `status` (`success`/`failure`) | `UnitOfWork` |
| `unitofwork.transactions` | counter | | `type` (`begin`/`commit`/`rollback`) | `UnitOfWork` (also the rollback on `Dispose()` of an open transaction) |
| `unitofwork.cache.hits` / `unitofwork.cache.misses` | counter | | | `UnitOfWork.GetRepository` |
| `interceptor.audit.entities` | counter | | `state` (`added`/`modified`/`deleted`) | audit interceptor (`deleted`: entities soft-deleted by the save; an `ISoftDelete` entity that ends up hard-deleted with its principal is not counted) |
| `interceptor.idgeneration.generated` | counter | | `key_type` | key generation (on `Add()` and at save) |
| `events.dispatched` | counter | | `event_type` | `DomainEventDispatcher` |
| `events.handler.errors` | counter | | `event_type`, `handler_type` | `DomainEventDispatcher` |
| `events.dispatch.duration` | histogram | ms | `event_type` | `DomainEventDispatcher` |

Durations are measured with the registered `TimeProvider` (`GetTimestamp`/`GetElapsedTime`), so they are deterministic
under a `FakeTimeProvider`.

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
