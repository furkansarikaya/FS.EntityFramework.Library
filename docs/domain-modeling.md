# Domain modeling

The `FS.EntityFramework.Library.Common` and `FS.EntityFramework.Library.Domain` namespaces contain building blocks for
domain-driven design that work with EF Core mapping.

## Entities

| Type | Adds |
|---|---|
| `BaseEntity<TKey>` | `Id`, domain events (`AddDomainEvent`, `RemoveDomainEvent`, `ClearDomainEvents`, `DomainEvents`), identity equality |
| `BaseAuditableEntity<TKey>` | `CreatedAt`, `CreatedBy`, `UpdatedAt`, `UpdatedBy` (filled by [audit](configuration/audit.md)) |
| `ISoftDelete` | `IsDeleted`, `DeletedAt`, `DeletedBy` ([soft delete](configuration/soft-delete.md)) |
| `AggregateRoot<TKey>` | `Version`, `RaiseDomainEvent` (adds the event and increments `Version`), `CheckRule` |
| `AggregateRoot` | `AggregateRoot<Guid>` whose constructor assigns a GUID v7 id |

`TKey` must implement `IEquatable<TKey>` (`int`, `long`, `Guid`, `string`, `Ulid`, …).

**Equality.** Two entities are equal when they have the same type and the same non-default `Id`. An entity whose `Id`
is still `null`/default (transient) is equal only to itself, so new entities can be put into a `HashSet` together.

**`DomainEvents` is not mapped automatically.** If EF Core complains about it, ignore it in the model
(`b.Ignore(e => e.DomainEvents)`); the read-only collection usually needs no configuration.

## Aggregate roots

```csharp
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;

public class Order : AggregateRoot          // Guid id, GUID v7 assigned in the constructor
{
    private readonly List<OrderLine> _lines = [];

    private Order() { }                      // EF Core
    public Order(string number, DateTimeOffset createdAt) : base(createdAt)   // deterministic id timestamp
    {
        DomainGuard.AgainstNullOrWhiteSpace(number, nameof(number));
        Number = number;
        RaiseDomainEvent(new OrderCreated(Id, number));
    }

    public string Number { get; private set; } = string.Empty;
    public IReadOnlyCollection<OrderLine> Lines => _lines.AsReadOnly();

    public void AddLine(string product, decimal unitPrice, int quantity)
    {
        DomainGuard.AgainstNegativeOrZero(unitPrice, nameof(unitPrice));
        DomainGuard.AgainstNegativeOrZero(quantity, nameof(quantity));
        CheckRule(new OrderLineLimitRule(_lines.Count));
        _lines.Add(new OrderLine(product, unitPrice, quantity));
        RaiseDomainEvent(new OrderLineAdded(Id, product, quantity));
    }
}
```

The parameterless `AggregateRoot()` constructor takes the id timestamp from `TimeProvider.System`; use
`AggregateRoot(DateTimeOffset createdAt)` (with `timeProvider.GetUtcNow()`) when tests need predictable ids, or
`AggregateRoot(Guid id)` to set the id. `AggregateRoot<TKey>` does not assign ids; use
[ID generation](configuration/id-generation.md) or set them yourself.

### Optimistic concurrency

`Version` is not a concurrency token by default. Map it yourself
(`b.Property(o => o.Version).IsConcurrencyToken()`): it then changes only when your code changes it
(`RaiseDomainEvent` increments it), so changes that raise no event do not advance the token and are not protected
from concurrent updates. Or turn on the library's handling, `WithOptimisticConcurrency()`, which changes the token on
every write. The integration suite verifies both on PostgreSQL and SQL Server.

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithOptimisticConcurrency()   // or .WithOptimisticConcurrency(o => o.TranslateConcurrencyExceptions = false)
    .Build();
```

- **Model.** A convention marks the mapped `Version` of every aggregate root as a concurrency token. Explicit
  configuration wins (`IsConcurrencyToken(false)`, `[ConcurrencyCheck]`). The convention runs when the model is built
  from options configured by `Build()`. A compiled model (`dotnet ef dbcontext optimize`) carries the token only if the
  design-time context was created that way too; an `IDesignTimeDbContextFactory` that builds its own options outside
  the container produces a model without it. For compiled models, configure `IsConcurrencyToken()` explicitly.
- **Saves.** Every aggregate root the save writes gets `Version` = the version it was loaded with plus one, and that
  loaded version as the concurrency check: modified, soft-deleted (a soft delete is an update) and deleted roots, and
  unchanged roots whose owned entities (`OwnsOne`/`OwnsMany`) were added, changed or removed. Other related entities
  (children with their own table and key, such as order lines) are entities of their own: changing them does not
  change the root's `Version`. Exactly one per successful save, whatever happened in memory: `RaiseDomainEvent`
  increments not saved yet are replaced, not added. Inserts keep the version they were created with (`1` unless events
  were raised). It runs after soft delete conversion and after domain event handlers (aggregates they change are
  versioned too), in the synchronous and the asynchronous save. `ConcurrencyOptions.IncrementVersionOnModify = false`
  keeps the token and leaves `Version` to your code.
- **Disconnected aggregates.** `AggregateRoot<TKey>` counts the `RaiseDomainEvent`/`IncrementVersion()` increments no
  save accounted for yet, so the loaded version is known also when the aggregate was attached after them
  (`Update`, `Attach`, `Entry(...).State = Modified`, `IRepository.UpdateAsync`): no false conflict. An original
  version the application sets itself (`Entry(order).Property(o => o.Version).OriginalValue = dto.Version`, the client's
  token) is kept. Aggregates that implement `IAggregateRoot` without deriving from `AggregateRoot<TKey>` use the original
  value. Inserts account for the increments raised before them (a constructor that raises an event), so the next
  update of the same instance, in this context or another, is not a false conflict. `ClearDomainEvents()` does not
  forget the increments: dispatch clears the events inside the save, before the versions are set. A save that failed
  and is retried writes the same version again; it does not count attempts. Do not `Reload()` an aggregate or
  overwrite its current values (`CurrentValues.SetValues(...)`) while it has unsaved increments: the count no longer
  matches the values. After a failed save you do not retry as it is, load the aggregate again in a new context.
- **Conflicts.** When a save fails because an aggregate root was changed or deleted since it was loaded,
  `SaveChanges`/`SaveChangesAsync` throw `ConcurrencyConflictException` with `AggregateType`, `Id` and `ErrorCode`
  (`CONCURRENCY_CONFLICT`). It derives from EF Core's `DbUpdateConcurrencyException`, **not** from `DomainException`:
  existing `catch (DbUpdateConcurrencyException)` blocks still catch it, and `Entries` holds every conflicting entry
  (the same entries as EF Core's exception, which is its `InnerException`). Nothing of the save was written (EF Core
  rolls back its transaction, or to its savepoint inside yours). Conflicts without an aggregate root stay a plain
  `DbUpdateConcurrencyException`. `ConcurrencyOptions.TranslateConcurrencyExceptions = false` keeps EF Core's
  exception.
- **Suppressing a conflict.** An interceptor that suppresses the conflict in `ThrowingConcurrencyException` wins over
  the translation when it runs before it: interceptors added in the `AddDbContext` options action and
  `WithInterceptor<T>()` interceptors of any lifetime. Interceptors added in `OnConfiguring` run after the translation
  and cannot suppress a conflict that involves an aggregate root.

To retry with the current database values as the new originals:

```csharp
catch (DbUpdateConcurrencyException conflict) // ConcurrencyConflictException included
{
    foreach (var entry in conflict.Entries)
        entry.OriginalValues.SetValues((await entry.GetDatabaseValuesAsync(ct))!);
    await db.SaveChangesAsync(ct); // writes database version + 1, or conflicts again
}
```

With `SaveChanges(acceptAllChangesOnSuccess: false)`, accept the changes before saving the same entries again, as with
any concurrency token.

## Value objects

```csharp
public sealed class Money : ValueObject
{
    public Money(decimal amount, string currency)
    {
        DomainGuard.AgainstNegative(amount, nameof(amount));
        DomainGuard.AgainstNullOrWhiteSpace(currency, nameof(currency));
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }
    public string Currency { get; }

    protected override IEnumerable<object> GetEqualityComponents()
    {
        yield return Amount;
        yield return Currency;
    }
}
```

Equality, `==`/`!=` and `GetHashCode` use the components. Map value objects as EF Core owned or complex types. To
map every concrete, closed `ValueObject` in an assembly as a complex type, add the convention in your context:

```csharp
using System.Reflection;
using FS.EntityFramework.Library.Extensions;
using Microsoft.EntityFrameworkCore;

protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
{
    configurationBuilder.ComplexValueObjectsFromAssembly(typeof(Money).Assembly);
}
```

The scan skips abstract and generic value objects (map those with `ComplexProperties<T>()`), skips types that cannot be
loaded, and is marked `[RequiresUnreferencedCode]`; preserve the value object types when publishing with trimming.
The base `ValueObject` equality members are methods and operators, not mapped state.

Rules for the mapped value objects:

- Get-only auto-properties (`public string City { get; } = city;`) are mapped through their backing field, so EF binds
  them to constructor parameters. Constructor parameter names must match mapped property names (case-insensitive).
- A value object nested inside another is mapped as a nested complex property. EF cannot bind a constructor parameter to
  a nested complex property, so the outer value object needs a parameterless (possibly private) constructor.
- A nullable property (`Address? Optional`) is an optional complex type and round-trips `null`.
- The get-only mapping is active only when `ComplexValueObjectsFromAssembly` is called; `ComplexProperties<T>()` alone
  does not enable it. Get-only collections (including primitive collections) are not mapped: use a `private set`.
- A collection of value objects is not a complex property; map it with `ToJson()`.
- Explicit `OwnsOne`/`ComplexProperty` configuration on an entity wins over the convention. Owned types are not covered
  by the get-only mapping: map their properties explicitly.

## Business rules and guards

```csharp
public sealed class OrderLineLimitRule(int currentLines) : BusinessRule
{
    public override bool IsBroken() => currentLines >= 100;
    public override string Message => "An order can have at most 100 lines.";
    public override string ErrorCode => "ORDER_LINE_LIMIT";   // default: the rule's type name
}
```

A broken rule throws `BusinessRuleValidationException` (`BrokenRule`, `ErrorCode`), through
`AggregateRoot.CheckRule(params rules)` or `DomainGuard.Against(rule)` / `Against(params rules)`.

`DomainGuard` also offers `Against(bool condition, string message, string? errorCode)`, `AgainstNull`,
`AgainstNullOrEmpty` (strings and collections), `AgainstNullOrWhiteSpace`, `AgainstNegative`, `AgainstNegativeOrZero`
and `AgainstOutOfRange`.

`DomainException` is the abstract base for your own domain exceptions (`ErrorCode`, `Details`);
`AggregateNotFoundException` and `DomainInvariantViolationException` are provided. `ConcurrencyConflictException` is
not one of them: it is a `DbUpdateConcurrencyException` (see [Optimistic concurrency](#optimistic-concurrency)).

## Domain repositories

`IDomainRepository<TAggregate, TKey>` works on aggregate roots and executes [specifications](configuration/specifications.md):
`GetByIdAsync`, `GetByIdRequiredAsync` (throws `AggregateNotFoundException`), `AddAsync`, `UpdateAsync`, `RemoveAsync`,
`FindAsync`, `FirstOrDefaultAsync`, `SingleOrDefaultAsync`, `AnyAsync`, `CountAsync`, `FindPagedAsync` and projection
overloads. It does not save; save through `IUnitOfWork` or `IDomainUnitOfWork`.

```csharp
using FS.EntityFramework.Library.Extensions;

services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs));
services.AddScoped<DbContext>(sp => sp.GetRequiredService<AppDbContext>());   // domain repositories resolve DbContext

services.AddFSEntityFramework<AppDbContext>()
    .WithDomainDrivenDesign()
        .WithAutoRepositoryDiscovery()                           // every AggregateRoot<TKey> in the calling assembly
        // .WithRepository<Order, Guid>()
        // .WithCustomRepository<Order, Guid, OrderRepository>()
    .Complete()
    .Build();

public sealed class PlaceOrderHandler(IDomainRepository<Order, Guid> orders, IDomainUnitOfWork uow)
{
    public async Task HandleAsync(Guid id, CancellationToken ct)
    {
        var order = await orders.GetByIdRequiredAsync(id, cancellationToken: ct);
        order.AddLine("Book", 12.5m, 1);
        await uow.SaveChangesAsync(ct);
    }
}
```

The generated domain repositories resolve the non-generic `DbContext` from DI, so register your context under that
service type as shown. A custom repository derives from `DomainRepository<TAggregate, TKey>` (constructor
`(IUnitOfWork, DbContext)`).

`IDomainUnitOfWork` (`SaveChangesAsync`, `BeginTransactionAsync`, `CommitTransactionAsync`,
`RollbackTransactionAsync`) wraps the scoped `IUnitOfWork`. Disposing it does not dispose the `IUnitOfWork` or the
context; the DI scope owns both.
