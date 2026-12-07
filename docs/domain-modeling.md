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

The base classes implement small interfaces you can use on your own types: `IEntity<TKey>` (`Id`), `IHasDomainEvents`
(the domain event members; the event interceptor collects events from every tracked entity that implements it) and
`IAggregateRoot` (`Version`; see [Optimistic concurrency](configuration/concurrency.md)).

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

`Version` is not a concurrency token by default. Map it yourself (`b.Property(o => o.Version).IsConcurrencyToken()`)
or let the library maintain it with `WithOptimisticConcurrency()`. Both are described in
[Optimistic concurrency](configuration/concurrency.md).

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

`BusinessRule` is the abstract base of `IBusinessRule` (`IsBroken()`, `Message`, `ErrorCode`); implement the interface
directly when a rule already has a base class. A broken rule throws `BusinessRuleValidationException` (`BrokenRule`,
`ErrorCode`), through
`AggregateRoot.CheckRule(params rules)` or `DomainGuard.Against(rule)` / `Against(params rules)`.

`DomainGuard` also offers `Against(bool condition, string message, string? errorCode)`, `AgainstNull`,
`AgainstNullOrEmpty` (strings and collections), `AgainstNullOrWhiteSpace`, `AgainstNegative`, `AgainstNegativeOrZero`
and `AgainstOutOfRange`.

`DomainException` is the abstract base for your own domain exceptions (`ErrorCode`, `Details`);
`AggregateNotFoundException` and `DomainInvariantViolationException` are provided. `ConcurrencyConflictException` is
not one of them: it is a `DbUpdateConcurrencyException` (see [Optimistic concurrency](configuration/concurrency.md)).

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

`WithDomainDrivenDesign()` always registers `IDomainUnitOfWork`.

Without the fluent API, the namespace `FS.EntityFramework.Library.Extensions` has the same registrations on
`IServiceCollection`: `AddDomainServices()` (`IDomainUnitOfWork`), `AddDomainRepository<TAggregate, TKey>(lifetime)`,
`AddCustomDomainRepository<TAggregate, TKey, TRepository>(lifetime)`, `AddDomainRepositoriesFromAssembly(assembly,
lifetime)`, `AddDomainRepositoriesFromCallingAssembly(lifetime)` and `AddDomainValidation()` (see
[Domain validation](#domain-validation)).

The generated domain repositories resolve the non-generic `DbContext` from DI, so register your context under that
service type as shown. A custom repository derives from `DomainRepository<TAggregate, TKey>` (constructor
`(IUnitOfWork, DbContext)`).

`IDomainUnitOfWork` (`SaveChangesAsync`, `BeginTransactionAsync`, `CommitTransactionAsync`,
`RollbackTransactionAsync`) wraps the scoped `IUnitOfWork`. Disposing it does not dispose the `IUnitOfWork` or the
context; the DI scope owns both.

## Domain validation

`CheckRule` protects a single method call. Domain validation checks rules every time an entity is saved, whatever
changed it. Turn it on with `WithDomainDrivenDesign().WithDomainValidation().Complete()` or, without the fluent
builder, `services.AddDomainValidation()` (before or after `Build()`; the check runs in the save interceptor that
`Build()` installs).

Rules that need only the entity's state go into the entity, through `IValidatableEntity`:

```csharp
public class Order : AggregateRoot<Guid>, IValidatableEntity
{
    public IEnumerable<IBusinessRule> GetInvariants() =>
    [
        new OrderLineLimitRule(Lines.Count),
        new OrderMustHaveCustomerRule(CustomerId),
    ];
}
```

Rules that need services go into an `IDomainValidator<TEntity>`, resolved from the context's DI scope, so scoped
dependencies are those of the current request:

```csharp
public sealed class CreditLimitValidator(ICreditService credit) : IDomainValidator<Order>
{
    public IEnumerable<IBusinessRule> Validate(Order order) => [new CreditLimitRule(credit.LimitOf(order.CustomerId), order.Total)];

    // Optional: SaveChangesAsync() calls this one; the default calls Validate
    public async ValueTask<IEnumerable<IBusinessRule>> ValidateAsync(Order order, CancellationToken ct) =>
        [new CreditLimitRule(await credit.LimitOfAsync(order.CustomerId, ct), order.Total)];
}

services.AddScoped<IDomainValidator<Order>, CreditLimitValidator>();
// or: services.AddDomainValidatorsFromAssembly(typeof(CreditLimitValidator).Assembly);   // Scoped by default
```

What a save checks:

- every Added or Modified entry, including owned entities (an owned type can implement `IValidatableEntity`; it is
  checked when its own entry changed);
- the owner of every Added, Modified or Deleted owned entity (the top of the ownership chain), even when the owner
  itself is unchanged: its rules may depend on the owned value;
- the aggregate root of every Added, Modified or Deleted entity that is not an `IAggregateRoot` itself: the tracked
  principal of each of its relationships whose principal has a navigation to it (`Order.Lines` for an `OrderLine`;
  the foreign key's original value too, so a removed or moved child still finds its old root), followed through
  non-root principals up to the root (`LineTag` → `OrderLine` → `Order`). Adding, changing or removing an `OrderLine`
  therefore checks the `Order`, even when the order itself is unchanged. A reference without a navigation back
  (`OrderLine.ProductId` → `Product`) and a many-to-many link (the join row) do not check the referenced roots: they
  are other aggregates.
- for each of them, the entity's `GetInvariants()`, then the validators registered for its CLR type, then those
  registered for each base class (`IDomainValidator<Order>` applies to a `SpecialOrder` too; validators for interfaces
  are not looked up), each validator resolved once per save;
- only the rules whose `IsBroken()` is `true`. The first entity with a broken rule fails the save with
  `DomainValidationException`: `BrokenRules` holds all of its broken rules, `BrokenRule`/`ErrorCode` the first,
  `EntityType` and `EntityKey` (`null` while a store-generated key is not known) the entity. The message joins the
  rule messages only (like `BusinessRuleValidationException`, it is marked as safe to show). Nothing is written.

Limits of the aggregate check:

- the root is checked only when it is tracked. A child changed without its root loaded (a disconnected update, a
  repository or query that loads only the child) does not check the root's rules: load the root, with the navigation
  the rule reads, before you change the child;
- a validator sees the entities as they are in memory. A child removed with `DbSet.Remove(child)` (or
  `context.Remove`) is Deleted but stays in the root's collection until the save, so a rule such as "at least one
  line" still counts it. Remove the child through the navigation (`order.Lines.Remove(line)`, which deletes a required
  dependent), or let the rule skip children whose entry is Deleted.

Not checked: Deleted entries and the roots they belong to when those are deleted too, entities this save soft-deletes
(a delete converted to a soft delete, or `IsDeleted` set to `true`) and their roots in that case, the library's own
change history and outbox rows, and the key fix-up save of the change history. A row that was soft-deleted by an
earlier save and is changed now is checked, as is a restore.

`SaveChangesAsync()` runs the check after the domain event handlers, so entities they added or changed are checked too.
The handlers have already run when a rule fails, and their other side effects are not undone. A failed save writes
nothing in this save, but every change stays in the context, the handlers' changes included: the next
`SaveChanges` writes them. If you give up, call `ChangeTracker.Clear()` or discard the context. `SaveChanges()` has no
handlers to run (see [Domain events](configuration/domain-events.md)) and checks after audit and soft delete. A
validator may query the context; it should not change tracked entities. Without
`WithDomainValidation()`/`AddDomainValidation()` nothing is checked and nothing is resolved.
