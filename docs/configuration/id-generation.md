# ID generation

The library can generate primary keys in the application instead of the database: time-ordered GUID v7 from core,
ULID from its extension package, or any generator you write.

```csharp
using FS.EntityFramework.Library.GuidV7.Extensions;      // namespace retained in core
using FS.EntityFramework.Library.UlidGenerator.Extensions; // package FS.EntityFramework.Library.UlidGenerator

services.AddFSEntityFramework<AppDbContext>()
    .WithGuidV7()     // Guid keys
    .WithUlid()       // Ulid keys
    .Build();
```

## When keys are generated

Keys are assigned **when the entity is added** (`Add()`, `AddAsync`, `AddRange`), through an EF Core value
generator, so `entity.Id` is known before `SaveChanges`:

```csharp
var order = new Order { Number = "A-1" };   // Order : BaseEntity<Guid>
db.Orders.Add(order);
Console.WriteLine(order.Id);                // a GUID v7 from the registered TimeProvider
```

`Build()` adds a model convention that marks the `Id` key as `ValueGeneratedOnAdd` with the library's value generator
when all of these hold:

- the entity derives from `BaseEntity<TKey>` and is the root of its hierarchy;
- `Id` is the single-column primary key and not also a foreign key;
- an `IIdGenerator<TKey>` is registered for the key type;
- the key type is not an integer type (`int`, `long`, `short`, `byte`, unsigned variants, `decimal` stay
  store-generated, even when a matching `IIdGenerator<TKey>` is registered).

Everything is set with convention priority, so your explicit configuration wins: `ValueGeneratedNever()` (as
`ConfigureAsGuidV7` does) or `HasValueGenerator(...)` keep their meaning. `ValueGeneratedNever()` keys are filled by
the save interceptor instead (also integer ones: that is how an `IIdGenerator<int>` is used), `HasValueGenerator(...)`
keys get your generator's value. The interceptor never replaces a temporary value: that is a store-generated key
(identity, sequence), whose value comes from the database. Keys you assign yourself are kept (EF Core only generates for the CLR default value), which
includes the GUID v7 that the non-generic `AggregateRoot` assigns in its constructor.

Generation uses the registered singleton `TimeProvider` (a scoped `TimeProvider` is unsupported because the generator
is singleton), so a `FakeTimeProvider` gives predictable timestamps in tests. Each generated key is counted in
`fs.efcore.id_generation.generated` when [metrics](metrics.md) are on.

Notes:

- `Update()`/`Attach()` of an entity whose `string`/`Ulid` key is still default marks it `Added` and generates a key
  (EF Core's semantics for generated keys).
- If the model asks for a generated key but the context's services have no `IIdGenerator<TKey>` (for example a
  context built from options outside the container), `Add()` throws `InvalidOperationException` naming the entity, key
  type and fix.
- With `UseInternalServiceProvider(...)` the convention is not applied; keys are filled at save.
- Migrations: the model says `ValueGeneratedOnAdd` for these keys. There is no schema change, but the model snapshot
  records it.

## GUID v7

`WithGuidV7()` registers `GuidV7Generator` (`Guid.CreateVersion7(timeProvider.GetUtcNow())`) for `Guid` keys.
GUID v7 values are time-ordered in their string/RFC 9562 byte order, which PostgreSQL `uuid` follows. **SQL Server
`uniqueidentifier` sorts bytes 10–15 first, which in a v7 GUID are random**, so `ORDER BY Id` does not follow creation
time there; sort by a timestamp column (for example `CreatedAt`) when you need creation order. See [Database providers](../providers.md#guid-ordering).

```csharp
using FS.EntityFramework.Library.GuidV7.EntityFramework;

modelBuilder.Entity<Parcel>().ConfigureAsGuidV7(p => p.Id);   // ValueGeneratedNever: filled at save instead of Add()
```

`ConfigureAsGuidV7` is optional; without it keys are generated on `Add()`.

## ULID

`WithUlid()` registers `UlidGenerator` (`Ulid.NewUlid(timeProvider.GetUtcNow())`) as a singleton for `Ulid` keys. EF Core
cannot map `Ulid`, so map it to a string in `OnModelCreating`:

```csharp
using FS.EntityFramework.Library.UlidGenerator.EntityFramework;

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.ConfigureUlidEntities();   // every Ulid / Ulid? property → 26-character string
}
```

`ConfigureUlidEntities()` maps every public `Ulid`/`Ulid?` property of every entity type (keys, foreign keys, plain
properties) with `UlidConverter` and a max length of 26, and makes single-column `Ulid` keys required. Call it after
your entities are added to the model. Per-property mapping is also available:
`modelBuilder.Entity<Widget>().ConfigureAsUlid(w => w.Id)`. Both store `Ulid.ToString()`, which sorts by creation time
on every provider.

ULID ordering has millisecond precision: keys generated in the same millisecond share the timestamp and are ordered
randomly among themselves. GUID v7 is randomly ordered within a millisecond by default. Opt into monotonic generation
with `.WithGuidV7(new GuidV7Options { Monotonic = true })`. The generator then uses the RFC 9562 section 6.2 method 1
`rand_a` counter, seeded randomly (0 to 0x7FF) in every new millisecond, so at least 2048 ids per millisecond are
strictly increasing. After that it moves its timestamp one millisecond ahead without waiting, so the embedded time can
run ahead of the clock during sustained bursts. If the clock moves backwards the last timestamp is kept. Ordering holds
per generator instance (one singleton per container), not across processes or containers. On SQL Server
`uniqueidentifier` does not sort by GUID byte order, so v7 keys are not sequential there (see
[providers](../providers.md#guid-ordering)).

## Custom generators

Implement `IIdGenerator<TKey>`:

```csharp
using FS.EntityFramework.Library.Abstractions;

public sealed class InvoiceNumberGenerator(TimeProvider time) : IIdGenerator<string>
{
    public Type KeyType => typeof(string);
    public string Generate() => $"INV-{time.GetUtcNow():yyyyMMdd}-{Guid.CreateVersion7(time.GetUtcNow()):N}";
    object IIdGenerator.Generate() => Generate();
}

services.AddFSEntityFramework<AppDbContext>()
    .WithIdGeneration()
        .WithGenerator<string, InvoiceNumberGenerator>()              // resolved from DI (scoped)
        // .WithGenerator<string>(new InvoiceNumberGenerator(...))    // an instance
        // .WithGenerator<string>(sp => new InvoiceNumberGenerator(...))   // a factory
    .Complete()
    .Build();
```

Generators are resolved per call from the scope that resolved the context, so they may depend on scoped services.
The registered `IIdGeneratorFactory` (`GetGenerator<TKey>()`, `GetGeneratorForType(Type)`) is what the library uses to
find them; resolve it yourself when you need a key outside of `Add()`.

## Compiled models

`dotnet ef dbcontext optimize` works: the generated model references the public
`IdGeneratorValueGeneratorFactory` type (an infrastructure type hidden from IntelliSense; do not use it directly).
