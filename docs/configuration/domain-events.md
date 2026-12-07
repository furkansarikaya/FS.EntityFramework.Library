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
| `WithAutoHandlerDiscovery()` | every `IDomainEventHandler<T>` in the assembly that calls it |
| `WithAutoHandlerDiscovery(assembly)` / `(params Assembly[])` | handlers in the given assemblies |
| `WithAutoHandlerDiscoveryFromTypes(params Type[])` | handlers in the assemblies containing the types |
| `WithAttributeBasedDiscovery(assembly)` | handlers marked `[DomainEventHandler]` (`ServiceLifetime`, `IsEnabled`, `Order`) |
| `WithCustomHandlerDiscovery(assembly, filter, lifetime)` | handlers matching your filter |
| `WithHandler<TEvent, THandler>()` | one handler |

Without the fluent API: `services.AddDomainEvents()` / `AddDomainEvents<TDispatcher>()` and the
`AddDomainEventHandler*` extension methods (namespace `FS.EntityFramework.Library.Extensions`).

`IDomainEventsConfigurationInfo` (singleton) tells at runtime which dispatcher was configured and when.

## Dispatch

`DomainEventInterceptor` dispatches during `SavingChanges`:

1. collects the events of every tracked entity and clears them from the entities;
2. dispatches them **before** the rows are written, inside the current transaction (another connection does not see
   the new rows yet, and a handler that writes through the same context takes part in the same save; for contexts
   resolved from a DI scope, see below for the others);
3. EF Core then writes the changes.

The default `DomainEventDispatcher` dispatches events one after another in the order they were raised; the handlers of
one event run concurrently. It resolves handlers from the scope that resolved the context. **It isolates handler
failures**: an exception from one handler is logged as an error through `ILogger<DomainEventDispatcher>` (with the
exception the handler threw), counted in `fs.efcore.domain_event.handler.errors` (with [metrics](metrics.md) on), and does not stop
the other handlers or the save. A handler that cannot be resolved (its constructor or a dependency throws) is
isolated the same way (logged, counted, the save goes on); since the container resolves the handlers of an event
together, all handlers of that event are skipped for that dispatch. If you need a failing handler to abort the save, write a custom
dispatcher that rethrows (`UsingCustomDispatcher<T>()`).

Contexts that no DI scope resolved (created by `IDbContextFactory<TContext>`, with `new` from container options, or
registered as singletons) dispatch in a short-lived scope created for the save. A handler there gets its own
instances of scoped services, including a different `DbContext`: entities it adds through an injected context are
**not** part of the save and are discarded. In such handlers use the event's data and your own context or factory, and
save explicitly. (10.x dispatched no events at all for these contexts.)

Because dispatch happens before the database write, a handler must not assume the save succeeded. For work that must
only happen after a commit (sending e-mail, publishing to a broker), raise an `IIntegrationEvent` and let the
[transactional outbox](outbox.md) write it in the same transaction and publish it afterwards, or publish from your own
code after `SaveChangesAsync` returns. An integration event is a domain event too: its handlers still run during the
save.

## Synchronous `SaveChanges()`

Handlers are asynchronous. The synchronous `SaveChanges()` does not block on them (that could deadlock). Instead:

- if any pending event has a registered handler, `SaveChanges()` throws `InvalidOperationException`
  ("… call SaveChangesAsync() …"). The check runs before audit, soft delete conversion and key generation, so nothing
  was changed: the events stay on their entities and a later `SaveChangesAsync()` dispatches them;
- if no pending event has a handler, the save succeeds and the events are cleared.

Use `SaveChangesAsync()` wherever entities raise events. A custom `IDomainEventDispatcher` inherits a default
`Dispatch(IReadOnlyList<IDomainEvent>)` that throws for any pending event; implement it to support synchronous saves.

## `IDomainUnitOfWork`

`WithDomainDrivenDesign()` registers `IDomainUnitOfWork`. Its `SaveChangesAsync` saves through `IUnitOfWork` and then
dispatches the events still pending on aggregates registered with `DomainUnitOfWork.RegisterAggregate`. With
`DomainEventInterceptor` configured those events were already dispatched during the save, so nothing is dispatched
twice.
