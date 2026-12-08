# Domain events

Entities collect domain events while they change; the library dispatches them to handlers when the context saves.

## Raise

Every `BaseEntity<TKey>` can hold events (`AddDomainEvent`, `RemoveDomainEvent`, `ClearDomainEvents`,
`DomainEvents`). Aggregate roots use `RaiseDomainEvent`, which also increments `Version`.

```csharp
using FS.EntityFramework.Library.Common;

public sealed class OrderPlaced(Guid orderId, string number) : DomainEvent
{
    public Guid OrderId { get; } = orderId;
    public string Number { get; } = number;
}

public class Order : AggregateRoot<Guid>
{
    public string Number { get; private set; } = string.Empty;

    public void Place(string number)
    {
        Number = number;
        RaiseDomainEvent(new OrderPlaced(Id, number));
    }
}
```

`DomainEvent` sets `OccurredOn` (UTC) and `EventId`, a GUID v7 whose timestamp is `OccurredOn`. Both have public
`init` accessors (for deserialization): an `OccurredOn` set that way is normalized to UTC (`Local` converted,
`Unspecified` treated as UTC), and an `EventId` set by the application (an id from elsewhere, for idempotency) is kept
as is and need not embed `OccurredOn`. The parameterless constructor uses `TimeProvider.System`; pass the time
explicitly for deterministic events:

```csharp
public sealed class OrderShipped(Guid orderId, DateTime shippedAt) : DomainEvent(shippedAt)
{
    public Guid OrderId { get; } = orderId;
}
```

`DomainEvent(DateTime occurredOn)` keeps a UTC value, converts a local one to UTC and treats `Unspecified` as UTC.

## Handle

```csharp
using FS.EntityFramework.Library.Events;

public sealed class SendConfirmation(IEmailSender email) : IDomainEventHandler<OrderPlaced>
{
    public Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
        => email.SendAsync($"Order {domainEvent.Number} placed", cancellationToken);
}
```

## Configure

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithDomainEvents()
        .UsingDefaultDispatcher()            // or UsingCustomDispatcher<TDispatcher>()
        .WithAutoHandlerDiscovery()          // scans the calling assembly
    .Complete()
    .Build();
```

A dispatcher must be chosen first; the other methods and `Complete()` throw `InvalidOperationException` otherwise.

| Method | Registers |
|---|---|
| `WithAutoHandlerDiscovery()` | every `IDomainEventHandler<T>` and `IDomainEventPostSaveHandler<T>` in the assembly that calls it |
| `WithAutoHandlerDiscovery(assembly)` / `(params Assembly[])` | handlers in the given assemblies |
| `WithAutoHandlerDiscoveryFromTypes(params Type[])` | handlers in the assemblies containing the types |
| `WithAttributeBasedDiscovery(assembly)` | Pre-save and post-save handlers marked `[DomainEventHandler]`. `ServiceLifetime` (default `Scoped`) and `IsEnabled` (default `true`) are honored. `Order` is read by the dispatcher, see [handler order](#handler-order). |
| `WithCustomHandlerDiscovery(assembly, filter, lifetime)` | handlers matching your filter |
| `WithHandler<TEvent, THandler>()` | one handler |
| `WithPostSaveHandler<TEvent, THandler>()` | one [post-save handler](#post-save-handlers) |
| `WithDispatchOptions(options => ...)` | [dispatch options](#dispatch-options) (also `WithDomainEvents(options => ...)`) |

Without the fluent API, the same registrations are `IServiceCollection` extension methods (namespace
`FS.EntityFramework.Library.Extensions` unless noted). They register services only; the interceptor that dispatches
is added by `Build()`, so keep a `WithDomainEvents()` chain or add `DomainEventInterceptor` yourself.

| Method | Registers |
|---|---|
| `AddDomainEvents()` / `AddDomainEvents<TDispatcher>()` | the default or your `IDomainEventDispatcher` |
| `AddDomainEventHandler<TEvent, THandler>()` | one pre-save handler (scoped) |
| `AddDomainEventPostSaveHandler<TEvent, THandler>()` | one post-save handler (scoped) |
| `AddDomainEventHandlersFromAssembly(assembly)`, `AddDomainEventHandlersFromAssemblies(params Assembly[])`, `AddDomainEventHandlersFromAssemblyContaining<T>()` / `(params Type[])`, `AddDomainEventHandlersFromCallingAssembly()` | every pre- and post-save handler in the assemblies (scoped) |
| `AddDomainEventHandlers(assembly, filter, lifetime)` | the handlers that match your filter |
| `AddDomainEventHandlersWithDecorator(assembly, decoratorType)` | every pre-save handler (scoped), wrapped in `decoratorType` (see below); post-save handlers are not included |
| `AddAttributedDomainEventHandlers(assembly)` (namespace `FS.EntityFramework.Library.Attributes`) | pre-save and post-save handlers marked `[DomainEventHandler]`, as `WithAttributeBasedDiscovery` |

Registration rules, for every method above:

- A handler already registered for an event is not registered again (it would run twice): `WithHandler<,>()` plus
  assembly discovery, or two modules registering the same handler, give one registration. The first registration
  wins, with its lifetime (a later `WithCustomHandlerDiscovery(..., ServiceLifetime.Transient)` does not change the
  lifetime of a handler already registered as scoped). Only registrations by implementation type (and the library's
  decorated ones) are recognized: a handler you registered with your own factory
  (`AddScoped<IDomainEventHandler<E>>(sp => new MyHandler(...))`) is registered again by discovery; exclude it with
  `WithCustomHandlerDiscovery`'s filter.
- An open generic handler whose type parameter is the event (`LoggingHandler<T> : IDomainEventHandler<T>`, also
  post-save) is registered as an open generic and runs for every event its constraints allow. Other open generic shapes
  (`Handler<T, U>`, `Handler<T> : IDomainEventHandler<Wrapper<T>>`) are skipped.
- Decorators, types that take the handler interface they implement in a constructor, are never registered as
  handlers by scanning.

`AddDomainEventHandlersWithDecorator(assembly, typeof(LoggingDecorator<>))` creates the decorator with
`ActivatorUtilities` (one constructor parameter is the inner handler, the others come from the container). Open
generic handlers stay undecorated, and so do the handlers of events that the decorator's constraints exclude. A type
that cannot decorate (abstract, not a handler, no constructor taking the inner handler, open generic not over its event
type) throws `ArgumentException` at registration. Called again with another decorator, the new one wraps the decorated
handler.

```csharp
public sealed class LoggingDecorator<T>(IDomainEventHandler<T> inner, ILogger<LoggingDecorator<T>> logger)
    : IDomainEventHandler<T> where T : IDomainEvent
{
    public async Task Handle(T domainEvent, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Handling {Event} with {Handler}", typeof(T).Name, inner.GetType().Name);
        await inner.Handle(domainEvent, cancellationToken);
    }
}
```

`IDomainEventsConfigurationInfo` (singleton) tells at runtime which dispatcher was configured and when.

## Dispatch

`DomainEventInterceptor` dispatches during `SavingChanges`:

1. collects the events of every tracked entity and clears them from the entities;
2. dispatches them **before** the rows are written, inside the current transaction (another connection does not see
   the new rows yet, and a handler that writes through the same context takes part in the same save; for contexts
   resolved from a DI scope, see below for the others);
3. what the handlers added, changed or removed is treated like the application's own changes: audit stamps (with the
   save's single timestamp and user), soft delete conversion of removed `ISoftDelete` entities, the tenant stamp and
   check, aggregate versions, key generation and the change history (asynchronous save; a synchronous save runs no
   handlers);
4. EF Core then writes the changes.

The default `DomainEventDispatcher` dispatches events one after another in the order they were raised; handlers of one
event run sequentially in registration order by default. Parallel execution is opt-in and safe only when handlers do
not use the shared scoped context. It resolves handlers from the scope that resolved the context.
**It isolates handler failures**: an exception from one handler is logged as an error through
`ILogger<DomainEventDispatcher>` (with the exception the handler threw), counted in
`fs.efcore.domain_event.handler.errors` (with [metrics](metrics.md) on), and does not stop the other handlers or the
save. A handler that cannot be resolved (its constructor or a dependency throws) is isolated the same way (logged,
counted, the save goes on); since the container resolves the handlers of an event together, all handlers of that
event are skipped for that dispatch. To make failures abort the save, set `OnHandlerError = Propagate` (below).

### Dispatch options

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithDomainEvents(options =>
    {
        options.RunHandlersInParallel = false;                             // the default: one handler after the other
        options.OnHandlerError = DomainEventHandlerErrorBehavior.Propagate; // a failing handler fails the save
        options.OrderHandlersByTypeName = true;                            // by full type name, not registration
        options.MaxDispatchPasses = 3;                                      // dispatch events raised by handlers
    })
        .UsingDefaultDispatcher()
        .WithAutoHandlerDiscovery()
    .Complete()
    .Build();
```

| Option | Default | Effect |
|---|---|---|
| `RunHandlersInParallel` | `false` | `true` starts the handlers of one event (of one [order group](#handler-order)) together and waits for all. Only for handlers that do not use the context: see below. |
| `OnHandlerError` | `Isolate` | `Propagate`: the first failure is counted (not logged: the caller gets it) and thrown after the handlers that already started have finished; no further handler starts and the save fails. |
| `OrderHandlersByTypeName` | `false` | Orders the handlers of an event by full type name, for a stable order across registrations. |
| `MaxDispatchPasses` | `1` | See [dispatch passes](#dispatch-passes). Applied by the interceptor, with any dispatcher. |

The options are a container-wide singleton; the first three apply to the default dispatcher only (a custom dispatcher
decides itself). Events of one save are always dispatched one after another.

**Parallel handlers and the context.** Scoped handlers are resolved from the scope of the save, so they share its
`DbContext`, and a `DbContext` is not thread-safe. Two handlers that query or save it at the same time make EF Core
throw `InvalidOperationException` ("A second operation was started on this context instance before a previous
operation completed"); with `OnHandlerError = Isolate` that handler's failure is only logged and its work is lost. The
integration suite reproduces this on PostgreSQL and SQL Server. Keep the default unless no handler touches the
context (for example handlers that only call other services).

### Handler order

`[DomainEventHandler(Order = n)]` puts a handler into a group (a handler without the attribute is in group 0). The
default dispatcher runs the handlers of one event group by group, lowest `Order` first, and starts a group only when
the previous one has finished. Inside a group the options above apply: parallel or one after the other, registration
or type-name order (`OrderHandlersByTypeName` sorts within a group only). With `OnHandlerError = Propagate` a failing
group stops the later groups and fails the save; with `Isolate` the later groups run. The attribute is read from the
type of the resolved handler however it was registered (`WithHandler<,>()` included; with
`AddDomainEventHandlersWithDecorator` it is read from the decorated handler, not the decorator, and so is the type name
for `OrderHandlersByTypeName`), and post-save handlers are grouped the same way. With
equal or no `Order` values the dispatch is unchanged.

```csharp
[DomainEventHandler(Order = 0)] public sealed class ReserveStock : IDomainEventHandler<OrderPlaced> { /* ... */ }
[DomainEventHandler(Order = 1)] public sealed class SendConfirmation : IDomainEventHandler<OrderPlaced> { /* ... */ }
```

### Dispatch passes

Handlers that change entities can raise new events (`order.Place()` in a handler of `PaymentReceived`). With the
default `MaxDispatchPasses = 1` those events are not dispatched by the save that raised them: they stay on their
entities for the next save (10.x behavior). With `MaxDispatchPasses = n`, the interceptor collects again after each
pass and dispatches the new events in the same save, up to `n` passes. Events still pending after the last pass fail
the save with `InvalidOperationException` (a handler cycle, or too low a limit): nothing is written, the pending events
stay on their entities, the message names their types. Each pass removes exactly the events it dispatched, so events
raised during a pass are never lost. With the [transactional outbox](outbox.md), the integration events of every pass are
written in the same save.

### Post-save handlers

`IDomainEventPostSaveHandler<TEvent>.HandleAfterSave(event, cancellationToken)` runs **after** the rows were written
(`SavedChanges`), for every event of the save, all passes included. Use it for work that must only happen for a
successful save: e-mail, cache invalidation, publishing to a broker. It runs after the library has completed the save
(the change history keys are fixed up, the saved integration events are removed from their entities), so a handler
that saves the same context starts from a finished save.

```csharp
public sealed class SendConfirmation(IEmailSender email) : IDomainEventPostSaveHandler<OrderPlaced>
{
    public Task HandleAfterSave(OrderPlaced e, CancellationToken ct) => email.SendOrderPlacedAsync(e.OrderId, ct);
}
```

When does it run?

| Save | Post-save handlers |
|---|---|
| no open transaction (`SaveChangesAsync` committed its own transaction) | right after the save, before `SaveChangesAsync` returns |
| inside `IUnitOfWork`/`IDomainUnitOfWork` `BeginTransactionAsync` … `CommitTransactionAsync` | after the commit, from `CommitTransactionAsync`; discarded on rollback, on a failed commit and when the unit of work is disposed with the transaction open |
| inside `Database.BeginTransaction()` (a transaction the library did not start) | held for that transaction: the library cannot see its commit. Call `context.DispatchPostSaveDomainEventsAsync(transaction)` right after `transaction.CommitAsync()`. |
| inside a `TransactionScope` | held for the ambient transaction: dropped automatically when the scope aborts; after `scope.Complete()` and the scope's end call `context.DispatchPostSaveDomainEventsAsync()`. |
| failed or canceled save (also a concurrency conflict) | not for that save: the events follow its unaccepted changes and run once a retry writes them (below) |
| rolled back transaction | never (unless the changes stay unaccepted, below) |
| synchronous `SaveChanges()` | refused, as for pre-save handlers (see below) |

Post-save failures are always isolated (logged and counted, never thrown): the data is already committed, so failing
the call would invite a retry that saves twice. Post-save handlers run one after another, or in parallel with
`RunHandlersInParallel = true`. They run in-process and once: if the process stops between the commit and the
handler, the work is lost. Where that is not acceptable, use the [transactional outbox](outbox.md): an
`IIntegrationEvent` is written in the same transaction and published with retries.

Held events belong to their transaction. They run only for its commit (never after a rollback, never on the commit
of another transaction), and events of a transaction that ended without a dispatch (rolled back, disposed after an
exception, or committed without the call) are discarded by the context's next save or unit of work
`BeginTransactionAsync`, with a warning (category `FS.EntityFramework.Library.Events.PostSaveDomainEvents`). After a
rollback nothing is needed; `context.DiscardPostSaveDomainEvents(transaction)` drops them at once. A pooled context
drops held events when it returns to the pool.

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(ct);
// ... SaveChangesAsync() one or more times ...
await transaction.CommitAsync(ct);
await db.DispatchPostSaveDomainEventsAsync(transaction, ct);
```

**Post-save events follow unaccepted changes.** EF Core's retry pattern for user transactions with an execution
strategy saves with `SaveChangesAsync(acceptAllChangesOnSuccess: false)`, rolls back on a transient failure and saves
the same changes again in a new transaction. Pre-save handlers run once, in the first attempt (the events are removed
from the entities then). The post-save events of an attempt whose transaction ended uncommitted are therefore not
discarded while the changes it wrote are still pending (tracked and not accepted): the next save, which writes those
changes again, takes them over, and they run once, for the commit of that save's transaction.

```csharp
var strategy = db.Database.CreateExecutionStrategy();
await strategy.ExecuteAsync(async () =>
{
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
    await transaction.CommitAsync(ct);
    db.ChangeTracker.AcceptAllChanges();
    await db.DispatchPostSaveDomainEventsAsync(transaction, ct);
});
```

- After `ChangeTracker.Clear()` or `AcceptAllChanges()` the changes are given up: their held events are discarded
  (with the warning) by the next save.
- The decision is made per event: an event is taken over only while the entity that raised it is still tracked in the
  state it was saved in. An entity given up on its own (detached, or set to `Unchanged`) drops its events with the
  warning; the other events of that save are not affected.
- A synchronous `SaveChanges()` cannot run post-save handlers, so while such events wait it throws
  `InvalidOperationException` before anything is written: retry with `SaveChangesAsync()`.
- Any next save takes them over, also a different one: it writes the pending changes too, so their events run with
  that save's commit (or right away without a transaction).
- A save that accepts its changes (the default) and is rolled back drops its events, as above.
- **A failed save** (database error, concurrency conflict, cancellation, an interceptor that throws while saving)
  leaves its changes unaccepted, so the same rule applies: its events are taken over by the next save that writes
  those changes (for a concurrency conflict: refresh the original values and save again) and run once it succeeds.
  Giving the changes up (`ChangeTracker.Clear()`, `AcceptAllChanges()`, `Reload()`) drops them, without a warning.

**Savepoints are not tracked.** `RollbackToSavepointAsync` inside a transaction is invisible to the library: the
events of saves made after the savepoint stay in the transaction's group and run on its commit although their rows
were rolled back. If you roll back to a savepoint, discard with `context.DiscardPostSaveDomainEvents(transaction)`
and re-raise what still applies, or avoid post-save handlers for that work.

A custom `IDomainEventDispatcher` inherits a `DispatchAfterSaveAsync` that does nothing; implement it to support
post-save handlers.

Contexts that no DI scope resolved (created by `IDbContextFactory<TContext>`, with `new` from container options, or
registered as singletons) dispatch in a short-lived scope created for the save. A handler there gets its own
instances of scoped services, including a different `DbContext`: entities it adds through an injected context are
**not** part of the save and are discarded. In such handlers use the event's data and your own context or factory, and
save explicitly. (10.x dispatched no events at all for these contexts.)

Because dispatch happens before the database write, a pre-save handler must not assume the save succeeded. For work
that must only happen after a commit, use a [post-save handler](#post-save-handlers) (in-process, at most once) or
raise an `IIntegrationEvent` and let the [transactional outbox](outbox.md) write it in the same transaction and
publish it afterwards (durable, with retries). An integration event is a domain event too: its handlers still run
during the save.

## Synchronous `SaveChanges()`

Handlers are asynchronous. The synchronous `SaveChanges()` does not block on them (that could deadlock). Instead:

- if any pending event has a registered handler (pre-save or post-save), `SaveChanges()` throws `InvalidOperationException`
  ("… call SaveChangesAsync() …"). The check runs before audit, soft delete conversion and key generation, so nothing
  was changed: the events stay on their entities and a later `SaveChangesAsync()` dispatches them;
- if no pending event has a handler, the save succeeds and the events are cleared.

Use `SaveChangesAsync()` wherever entities raise events. A custom `IDomainEventDispatcher` inherits a default
`Dispatch(IReadOnlyList<IDomainEvent>)` that throws for any pending event; implement it to support synchronous saves.
`MaxDispatchPasses` applies to synchronous dispatch too: the interceptor removes the dispatched events and dispatches
those the dispatcher raised in the next pass.

## `IDomainUnitOfWork`

`WithDomainDrivenDesign()` registers `IDomainUnitOfWork`. Its `SaveChangesAsync` saves through `IUnitOfWork` and then
dispatches the events still pending on aggregates registered with `DomainUnitOfWork.RegisterAggregate`. With
`DomainEventInterceptor` configured those events were already dispatched during the save, so nothing is dispatched
twice.
