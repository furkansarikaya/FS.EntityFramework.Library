# Audit

The audit interceptor fills audit columns on every save:

| Interface | Columns | Set when |
|---|---|---|
| `ICreationAuditableEntity` | `CreatedAt` (`DateTime`), `CreatedBy` (`string?`) | the entity is `Added` |
| `IModificationAuditableEntity` | `UpdatedAt` (`DateTime?`), `UpdatedBy` (`string?`) | the entity is `Modified` |
| `ISoftDelete` | `IsDeleted`, `DeletedAt`, `DeletedBy` | the entity is `Deleted` (converted to a soft delete, see [Soft delete](soft-delete.md)) |

`BaseAuditableEntity<TKey>` implements the first two. All timestamps are `TimeProvider.GetUtcNow().UtcDateTime`, so
they are always `DateTimeKind.Utc` and come from the `TimeProvider` registered in the container.

## Configure

`WithAudit()` returns a builder; pick exactly one user source, which also ends the audit configuration:

```csharp
using FS.EntityFramework.Library.FluentConfiguration;

services.AddFSEntityFramework<AppDbContext>()
    .WithAudit()
        .UsingHttpContext()                         // web apps (package FS.EntityFramework.Library.AspNetCore)
    .Build();
```

| Method | User comes from |
|---|---|
| `UsingHttpContext(claimType = ClaimTypes.NameIdentifier)` | the claim of `HttpContext.User`; see [ASP.NET Core](../aspnetcore.md) |
| `UsingUserProvider(Func<IServiceProvider, string?>)` | your function, called on every save with the scope's service provider |
| `UsingUserContext<TUserContext>()` | `TUserContext.CurrentUser`; `TUserContext : class, IUserContext` must be registered |
| `UsingStaticUser(string userId)` | a constant (background jobs, seeding, tests) |

`WithAudit()` without one of these registers nothing.

```csharp
// A function
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingUserProvider(sp => sp.GetService<ICurrentUserService>()?.UserId)
    .Build();

// An IUserContext implementation
public sealed class ApplicationUserContext(ICurrentUserService users) : IUserContext
{
    public string? CurrentUser => users.UserId;
}

services.AddScoped<ApplicationUserContext>();
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingUserContext<ApplicationUserContext>()
    .Build();
```

`IUserContext` is in the `FS.EntityFramework.Library` namespace. The user function and user context are resolved from
the DI scope that resolved the context (see [How `Build()` works](fluent-configuration.md#how-build-works)), so scoped
services are safe to use. Contexts created by `IDbContextFactory<T>` get a short-lived scope per save, so a scoped
user service is a fresh instance there.

## Time

Register a `TimeProvider` to control the audit clock; `TimeProvider.System` is used otherwise:

```csharp
services.AddSingleton<TimeProvider>(myTimeProvider);   // before or after AddFSEntityFramework
```

In tests, register a `FakeTimeProvider` and the audit columns become exact values; see [Testing](../testing.md).

The clock is read once per save: every entity of the save gets the same `CreatedAt`/`UpdatedAt`/`DeletedAt`, also
the entities that domain event handlers add, change or remove during an asynchronous save (they are stamped and
soft-deleted after the handlers, with that timestamp and the same user). An entity soft-deleted before the handlers
ran keeps only its soft delete columns written.

## Current user (`IAuditUserAccessor`)

Every `Using…()` method registers a scoped `IAuditUserAccessor` (`string? CurrentUser { get; }`). Audit stamps,
soft delete `DeletedBy` and change history read the user through it. To supply the user yourself, register your own
implementation (before or after `AddFSEntityFramework`); it wins over the one the `Using…()` method registered. When
`Using…()` is called more than once, the last call wins:

```csharp
services.AddScoped<IAuditUserAccessor, MyUserAccessor>();
```

`UsingHttpContext()` reads the configured claim only from authenticated identities. Claims attached to an
unauthenticated identity do not supply an audit user.

With only `WithSoftDelete()` (no audit), a registered `IAuditUserAccessor` fills `DeletedBy` as well.

Entities may implement `ICreationAuditableEntity`/`IModificationAuditableEntity` explicitly (for example over
differently named properties): the stamps are written through the interfaces.

## Change history

Change history is opt-in. Call `WithChangeHistory()` on the audit builder, before the user source, and map the entry
entity in your model. `WithChangeHistory()` sets up audit stamping and soft delete conversion by itself; without a
user source (`.WithAudit().WithChangeHistory().Builder`) the user is `null` unless an `IAuditUserAccessor` is
registered:

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit()
        .WithChangeHistory(options => options.Mask(p => p.Name == "PasswordHash"))
        .UsingHttpContext()
    .Build();

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ApplyAuditTrail();                      // table "AuditTrail"; or ApplyAuditTrail("History", "audit")
}
```

Without `ApplyAuditTrail()` (and without a custom sink) the first save throws an `InvalidOperationException` that says so.
Add a migration for the new table.

Each added, modified, deleted, soft-deleted or restored entity of a save produces one `AuditTrailEntry`:

| Column | Content |
|---|---|
| `Id` | GUID v7 from the registered `TimeProvider`, monotonic within the process (sorts in write order) |
| `EntityType` | the EF Core entity type name (max 512) |
| `EntityKey` | the primary key as JSON with properties in ordinal order, e.g. `{"Id":5}` or `{"Number":7,"Region":"EU"}` (max 2048) |
| `Action` | `AuditTrailActions`: `Added`, `Modified`, `Deleted`, `SoftDeleted`, `Restored` (max 32) |
| `Changes` | JSON: added → the new values, deleted → the last values, modified → only changed properties as `{"new":…,"old":…}` |
| `UserId` | `IAuditUserAccessor.CurrentUser` (max 256) |
| `At` | `TimeProvider.GetUtcNow().UtcDateTime` |
| `CorrelationId` | the trace id of `Activity.Current`, if there is one |
| `TenantId` | with [multi-tenancy](multi-tenancy.md): the recorded entity's `TenantId` if it is an `ITenantEntity`, else the current tenant; empty otherwise (max 256) |

Indexes: (`EntityType`, `EntityKey`) and `At`.

- A delete of an `ISoftDelete` entity is recorded as `SoftDeleted` (with `IsDeleted` in `Changes`), a restore as
  `Restored`; `HardDeleteAsync` and deletes of other entities are `Deleted`.
- One entry per changed aggregate root: owned entities are written into their root's entry, like complex properties:
  `ShippingAddress.City`, and for owned collections (`OwnsMany`) the element key in brackets, `Stops[3].Minutes` (a
  JSON object for composite element keys, the ownership foreign key left out). A root whose only changes are in owned
  entities is `Modified`. Replacing an owned reference (EF Core tracks the old instance as Deleted and the new one as
  Added) is one change per property, `{"new":…,"old":…}`, left out when the values are equal; an added or removed
  owned element has `null` on the other side. The ownership foreign key (the owner's key) is not written. `Include`/`Exclude` apply to the root type, and `[AuditIgnore]` on an
  owned or complex navigation leaves out everything below it.
- Complex collections (`ComplexCollection`) are not recorded.
- Values are written as the database stores them (through the property's value converter) with System.Text.Json;
  complex-type members appear as `Address.City`. Values that cannot be serialized are written as `"<unserializable>"`.
  The JSON is meant for storage, not HTML: only the characters JSON requires are escaped (`ü`, `<` stay as they are).
- The audit columns (`CreatedAt`, `CreatedBy`, `UpdatedAt`, `UpdatedBy`, `DeletedAt`, `DeletedBy` of entities that
  implement the matching interface) and the aggregate `Version` (`IAggregateRoot`, see
  `WithOptimisticConcurrency()`) are left out unless `IncludeAuditFieldsInChanges = true`. A save that only bumps the
  version records nothing.
- `Mask` also applies to key properties: a masked key property is `"***"` in `EntityKey` too. Entries of different
  entities whose keys differ only in masked properties then have the same `EntityKey`, so they can no longer be told
  apart or linked to their entity.
- `[AuditIgnore]` is found on overridden properties (declared on the base property), fields and complex properties.
- An update that changes only left-out properties produces no entry. `AuditTrailEntry` rows and [outbox](outbox.md) `OutboxMessage` rows are never recorded.
- `UserId`, `At` and `CorrelationId` are read once per save: every entry of a save has the same values.

The options (`AuditTrailOptions`, the argument of `WithChangeHistory(options => …)`):

| Option | Effect |
|---|---|
| `Include = type => …` | only these root entity types are recorded (default: all) |
| `Exclude = type => …` | these root entity types are not recorded |
| `Mask(property => …)` | the values of these properties are written as `"***"` (also in `EntityKey`) |
| `[AuditIgnore]` on a property, `.Property(x => x.P).ExcludeFromAuditTrail()` | the property is left out of `Changes` |
| `IncludeAuditFieldsInChanges` | include the audit columns and `Version` in `Changes` |

The entries are captured after audit stamping, soft delete conversion, domain events, aggregate versions and ID
generation, so they see the final state of the save. Changes made by your own `WithInterceptor<T>()` save
interceptors are not recorded.

`SaveChanges` returns the number of your own entities written: the trail rows are not counted. The library
subtracts them in its own `SavedChanges` step, so interceptors added in the options action (`AddInterceptors(...)` in
`AddDbContext`), which run before it, see the raw count including trail rows; later interceptors see your count.

### Transactions and store-generated values

By default the entries are added to the context being saved, so they are written by the same `SaveChanges` and
in the same transaction: a failed or rolled back save leaves no entry.

Values generated by the database (identity keys, and foreign keys that point to a new identity row) are unknown when
the entries are created; they are written as `"<generated>"` (e.g. `{"Id":"<generated>"}`). After the save the real
values are filled in and the affected entries are written by a **second `SaveChanges`** (one more round-trip):

- It writes only the trail rows. The library's audit, soft delete, events, versions, ID generation and your scoped
  or transient `WithInterceptor<T>()` interceptors do not run for it; singleton `WithInterceptor<T>()` interceptors,
  interceptors added in `OnConfiguring` and the `DbContext.SavingChanges`/`SavedChanges` events do see it (EF Core
  raises them for every save).
- Without an explicit transaction it is not atomic with the first save: the first save is already committed when
  it runs, so if it fails, `SaveChanges` throws although your entities were saved, and the entries keep
  `"<generated>"`. The library does not open a transaction of its own for this: a transaction started inside
  `SaveChanges` is rejected by retrying execution strategies (`EnableRetryOnFailure`).
- Use the library's client-side key generation (`WithGuidV7()`, `WithUlid()`, …) to avoid the second save, or an
  explicit transaction (inside `CreateExecutionStrategy().ExecuteAsync(...)` when a retrying strategy is configured)
  to make it atomic.
- With `SaveChanges(acceptAllChangesOnSuccess: false)` the second save is skipped and the placeholders stay. The
  entries of an attempt that was not accepted are dropped when the save runs again (a retried
  `ExecuteAsync(... SaveChanges(false) ... Commit)` block writes each entry once).

### Custom sink

Register an `IAuditTrailSink` to store the entries somewhere else (another table, a queue, a log). It receives the
entries of each save in `SavingChanges`, before the database generated any values, so entries of entities with
store-generated values carry `"<generated>"` at that point; the library sets the real values on the same
`AuditTrailEntry` instances after the save (no second save). A sink that serializes or sends the entries right away
sees the placeholders: keep the instances until the save completed, or use client-side keys. For synchronous
`SaveChanges` the sink should complete synchronously. A custom sink works without `ApplyAuditTrail()`; the error for an unmapped
`AuditTrailEntry` applies only to the default sink. The sink receives the entries before the save's outcome is known:
a failed save that is retried hands entries to the sink once per attempt.

```csharp
services.AddSingleton<IAuditTrailSink, MyAuditTrailSink>();   // or AddScoped
```

The 10.x time hooks `UsingUserProvider(getCurrentUser, getCurrentTime)` and
`AddGenericUnitOfWorkWithAudit<TContext>(getCurrentUser, getCurrentTime)` still work but are obsolete. When a time
function is passed it wins over the `TimeProvider`.

## Details

- The interceptor writes the values to the CLR properties before EF Core detects changes, so they are part of the same
  `INSERT`/`UPDATE`.
- `UpdatedAt`/`UpdatedBy` are set for every `Modified` entity, including one marked modified by
  `repository.UpdateAsync(entity)` (which marks the whole entity modified).
- Column types depend on the provider: PostgreSQL stores `timestamp with time zone` (microseconds, read back as
  `Kind = Utc`), SQL Server `datetime2` (every tick, read back as `Kind = Unspecified`). See
  [Database providers](../providers.md#dates-and-times).
- With `WithMetrics()` the interceptor counts audited entities in `fs.efcore.audit.entities` (attribute `fs.efcore.entity.state`).
