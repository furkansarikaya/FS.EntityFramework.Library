# Upgrading

## Version compatibility

The major version of every FS.EntityFramework.Library package matches the .NET version it targets. Each major
version targets exactly one framework and the matching EF Core major version.

| FS.EntityFramework.Library | Target framework | EF Core | Maintained on | Highlights |
|---|---|---|---|---|
| 11.x | `net11.0` | 11.x | `main` | Multi-tenancy, transactional outbox, change history, composite keyset paging and streaming, set-based operations, optimistic concurrency, post-save domain events, tracing; `TimeProvider` everywhere, named soft delete filter, keys generated on `Add()`, GUID v7 in core, safer dynamic filtering, ASP.NET Core split into its own package, pooling-safe interceptors |
| 10.x | `net10.0` | 10.x | `release/10.x` (security fixes only) | Type-safe `FilterBuilder<T>`, filter groups and sorting, cursor paging, projections, OpenTelemetry metrics |
| 9.x | `net9.0` | 9.x | — | Repository, unit of work, specifications, DDD building blocks, fluent configuration, GUID v7 / ULID |

All packages of one release share the same version. Pick the line that matches your target framework:

```xml
<!-- net11.0 -->
<PackageReference Include="FS.EntityFramework.Library" Version="11.*" />
<PackageReference Include="FS.EntityFramework.Library.AspNetCore" Version="11.*" />   <!-- web apps using UsingHttpContext() -->

<!-- net10.0 -->
<PackageReference Include="FS.EntityFramework.Library" Version="10.*" />
```

## Upgrading from 10.x to 11.0

Most applications compile unchanged after steps 1–4 (applications that use `WithGuidV7`/`WithUlid` with a `Func`
timestamp, `TimestampedGuidV7Generator` or `TimestampedUlidGenerator` need the change in
[GUID v7 package merge](#guid-v7-package-merge-and-removed-timestamp-overloads)). Read the rest of this page anyway: several changes alter
behavior at model-building time or at runtime, not at compile time. The full list is in the
[changelog](../../CHANGELOG.md).

### Source and trimming notes for 11.0.0

- `params ReadOnlySpan<T>` overloads were added next to the array overloads of `DomainGuard.Against`,
  `AggregateRoot.CheckRule`, `DomainSpecification<T>.AddIncludes` (expression and string forms) and
  `FilterBuilder<T>`/`FilterGroupBuilder<T>.WhereIn`/`WhereNotIn`. Calls with individual arguments bind to the span
  overload (no array allocation); arrays, `null`, method group conversions and expression trees (which cannot contain a
  span) bind to the array overload and keep their behavior. A `null` array throws `ArgumentNullException` (`DomainGuard.Against` and
  `CheckRule` threw a `NullReferenceException` in 10.x).
  Calling these methods with individual arguments inside an expression tree does not compile (a span cannot be in an
  expression tree); pass an array there. Code that overrides nothing and only calls them needs no change.
- The trimming and AOT analyzers run on the packages. Type parameters that EF Core inspects carry
  `[DynamicallyAccessedMembers]`; a generic method of yours that forwards its own `TEntity`/`TAggregate`/`TContext`
  to the library needs the same annotation (IL2091). The APIs that scan assemblies, build filter expressions over
  runtime types, or serialize change history with reflection carry `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`
  (list in the changelog): trim and AOT analyzers report them at your call site. The packages remain not trimmable and
  not AOT compatible, as EF Core is not fully compatible either.
- Implementing or overriding an annotated member needs the same attributes (IL2046/IL3051 otherwise): the
  `GetPagedWithFilterAsync` and `GetKeysetPaged…Async` overloads of `IRepository`/`BaseRepository`,
  `FindKeysetPagedAsync` of `IDomainRepository`/`DomainRepository`, `WithAutoRepositoryDiscovery` of
  `IDomainConfigurationBuilder`, the `WithAutoHandlerDiscovery…`/`WithAttributeBasedDiscovery`/`WithCustomHandlerDiscovery`
  members of `IDomainEventsConfigurationBuilder`, and `WithChangeHistory` of `IAuditConfigurationBuilder`.

### 1. Move to .NET 11 and EF Core 11

```xml
<TargetFramework>net11.0</TargetFramework>
```

Update every EF Core package you reference (your provider, `Microsoft.EntityFrameworkCore.Design`, tools) to 11.x.
FS.EntityFramework.Library 11.x targets `net11.0` only; on .NET 10, stay on 10.x.

### 2. Update the packages

```bash
dotnet add package FS.EntityFramework.Library --version 11.0.0
dotnet add package FS.EntityFramework.Library.UlidGenerator --version 11.0.0   # if used
dotnet remove package FS.EntityFramework.Library.GuidV7                       # merged into core
```

Keeping the old `FS.EntityFramework.Library.GuidV7` 10.x package next to core 11 fails with CS0433 (the same types in
two assemblies). Remove it before building.

### 3. Web apps: add the AspNetCore package for `UsingHttpContext()`

`UsingHttpContext()` moved out of the core package, which no longer depends on ASP.NET Core
(`Microsoft.AspNetCore.Http*` 2.3.9 pulled in a vulnerable `Microsoft.AspNetCore.WebUtilities` 2.3.0).

```bash
dotnet add package FS.EntityFramework.Library.AspNetCore --version 11.0.0
```

The extension method lives in the same namespace as before, so the call site does not change:

```csharp
// 10.x and 11.0: identical source
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit()
        .UsingHttpContext()            // 11.0: requires FS.EntityFramework.Library.AspNetCore
    .Build();
```

Without the package the call fails to compile with CS1061. If your project used `IHttpContextAccessor` or other
`Microsoft.AspNetCore.Http` types only because the core package brought them in, reference ASP.NET Core yourself
(`<FrameworkReference Include="Microsoft.AspNetCore.App" />`, already present in `Microsoft.NET.Sdk.Web` projects).

### 4. Name your own query filters on `ISoftDelete` entities

The soft delete filter is now an EF Core **named** filter, `SoftDeleteQueryFilter.Name` (`"FS.SoftDelete"`). EF Core 11
does not allow an anonymous and a named filter on the same entity type, so an anonymous filter on a soft-deletable
entity fails model building with `InvalidOperationException`.

```csharp
// 10.x: anonymous filter. One of the two filters silently replaced the other
// (soft-deleted rows leaked, or the tenant filter was lost).
modelBuilder.Entity<Invoice>().HasQueryFilter(i => i.TenantId == _tenantId);

// 11.0: named filter, combined with the library's soft delete filter
modelBuilder.Entity<Invoice>().HasQueryFilter("Tenant", i => i.TenantId == _tenantId);
```

Code that ignores filters by name must use the same names:
`query.IgnoreQueryFilters(["Tenant"])`, `query.IgnoreQueryFilters([SoftDeleteQueryFilter.Name])`.

An `ISoftDelete` entity whose hierarchy root is not `ISoftDelete` still fails (EF Core only filters root types); only
the exception message changed. Implement `ISoftDelete` on the root.

### 5. Build and run your tests

Then go through the behavior changes below. Each one says what you have to do; "nothing" means the change only fixes
behavior that was wrong.

## Breaking and behavior changes

### Soft delete bypasses keep your other filters

| API | 10.x | 11.0 |
|---|---|---|
| `query.IncludeDeleted()` | `IgnoreQueryFilters()`: every filter | ignores only `"FS.SoftDelete"` |
| `query.OnlyDeleted()` | every filter | only `"FS.SoftDelete"` |
| `repository.RestoreAsync(id)` | every filter | only `"FS.SoftDelete"` |
| specification `ApplyIgnoreQueryFilters()` | every filter | every filter (unchanged) |
| specification `ApplyIgnoreSoftDeleteFilter()` | — | only `"FS.SoftDelete"` (new) |

What to do: nothing for single-tenant applications. In multi-tenant applications `IncludeDeleted()` and
`RestoreAsync(id)` no longer cross tenants, which is almost always what you want. To make an existing specification
stay inside the tenant, replace `ApplyIgnoreQueryFilters()` with `ApplyIgnoreSoftDeleteFilter()`:

```csharp
public sealed class DeletedInvoicesSpecification : DomainSpecification<Invoice>
{
    public DeletedInvoicesSpecification()
    {
        // 10.x: ApplyIgnoreQueryFilters();   // every tenant's deleted invoices
        ApplyIgnoreSoftDeleteFilter();          // 11.0: the current tenant's deleted invoices
    }

    public override bool IsSatisfiedBy(Invoice candidate) => candidate.IsDeleted;
    public override Expression<Func<Invoice, bool>> ToExpression() => i => i.IsDeleted;
}
```

### Synchronous `SaveChanges()` with domain events

10.x dispatched events from the synchronous `SaveChanges()` by blocking on the asynchronous handlers
(`GetAwaiter().GetResult()`), which can deadlock. 11.0 refuses instead:

```csharp
order.Place();                 // raises OrderPlaced, which has a handler
db.SaveChanges();              // 11.0: InvalidOperationException ("... call SaveChangesAsync() ...")
await db.SaveChangesAsync();   // dispatches and saves
```

The check runs before audit, soft delete conversion and ID generation (interceptors added in your `AddDbContext`
options action have already run), so a refused save changes nothing and the events stay on their entities for the
next `SaveChangesAsync()`. A synchronous save whose pending events have no
registered handler still succeeds.

What to do: use `SaveChangesAsync()` wherever entities raise events. A custom `IDomainEventDispatcher` gets a default
`Dispatch(IReadOnlyList<IDomainEvent>)` that throws; implement it if your dispatcher can dispatch synchronously.

### Nested filter and sort paths now work (opt-in)

In 10.x a dotted field such as `"Category.Name"` (including one produced by a `FilterBuilder<T>` lambda through a
navigation) never resolved: the filter item matched nothing and the sort key was skipped. 11.0 can resolve them, but
only when you opt in, so the default behavior is unchanged:

```csharp
// For every repository (GetPagedWithFilterAsync)
services.AddFSEntityFramework<AppDbContext>()
    .WithNestedFilterPaths(maxDepth: 2)
    .Build();

// Or per query
var options = new FilterOptions { AllowNestedPaths = true, MaxNavigationDepth = 2 };
var rows = await db.Products.ApplyFilter(filter, options).ApplySort(filter, options).ToListAsync();
```

With the opt-in, every segment must be mapped in the EF Core model: reference navigations, owned and complex types,
and a mapped scalar property at the end. Collection navigations, `[NotMapped]` and shadow members are rejected.
`FilterBuilder<T>` lambdas through a navigation (`p => p.Category.Name`) produce nested paths and need the opt-in too.

Also new: a top-level field that is not mapped in the model (a computed getter) is rejected in EF Core queries instead
of causing a translation exception. Field names are matched case-insensitively and validated as Unicode identifiers.

What to do: nothing, unless you want filters or sorts through navigations to work; then call
`WithNestedFilterPaths()`. See [Filtering](../configuration/filtering.md#nested-paths).

### `SearchTerm` searches mapped string properties only

10.x applied `SearchTerm` to every public `string` property of the entity. A computed or `[NotMapped]` string getter
made every search on that entity throw a translation exception, and the search reached every string column, including
ones such as `PasswordHash`. In 11.0, for EF Core queries, only string properties mapped in the model are searched
(never `[NotMapped]`, shadow or navigation members). You can list the searchable properties explicitly:

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithFilterOptions(new FilterOptions { SearchableProperties = ["Name", "Description"] })
    .Build();
```

`gt`/`gte`/`lt`/`lte` on a type without ordering (`string`, `bool`, a struct without operators) now match nothing
instead of throwing an exception with type names; enums compare by their underlying value. On a projection
(`Select`), only the members the `Select` assigns in an object initializer or anonymous type are fields; members passed
only to a constructor (positional records), and every field of a projection the library cannot read (a conditional
`Select`) or of an unmapped type from another source such as `Database.SqlQuery<Dto>()`, are unknown fields
(filters match nothing, sorts are ignored) instead of throwing a translation exception (see
[Filtering](../configuration/filtering.md)).

What to do: set `SearchableProperties` for entities whose string columns must not be searchable by clients.

### Filter values: UTC dates, parameters

| Value | 10.x | 11.0 |
|---|---|---|
| `DateTime` `"2030-01-01T00:00:00Z"` | local time of the server (`Kind = Local`) | UTC instant (`Kind = Utc`) |
| `DateTime` `"2030-01-01"` | `Kind = Unspecified` | taken as UTC |
| `DateTimeOffset` | never parsed (`MinValue`) | ISO 8601; no offset means UTC; normalized to offset 0 |
| `TimeOnly` | always midnight | parsed invariantly |
| any value | inlined as a SQL literal | SQL parameter (`in`/`notin`: one collection parameter) |

What to do: send UTC instants or values with an offset. If your API sent local times without a designator and relied
on the server's time zone, convert them on the client.

PostgreSQL `timestamp without time zone` columns (legacy schemas, or `Npgsql.EnableLegacyTimestampBehavior`): Npgsql
refuses to write a UTC `DateTime` to them, so every `DateTime` filter on such a column fails with
`InvalidCastException` ("Cannot write DateTime with Kind=UTC"); 10.x's `Unspecified` values without designator worked.
Set the kind of filter values to `Unspecified` (same wall-clock time):

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithFilterOptions(new FilterOptions { DateTimeKind = DateTimeKind.Unspecified })
    .Build();
```

`FilterOptions` registered in the container is container-wide: it applies to every context type. For a mix of column
types, pass options per query (`ApplyFilter(filter, options)`).

### Keys are generated on `Add()`

`WithGuidV7()`, `WithUlid()` and `WithIdGeneration().WithGenerator<TKey, TGenerator>()` now generate the key when the
entity is added, through an EF Core value generator, instead of in the save interceptor.

```csharp
var order = new Order();
db.Orders.Add(order);
// 10.x: order.Id was a random v4 Guid (EF Core's default); WithGuidV7() had no effect
// 11.0: order.Id is a GUID v7 from the registered TimeProvider
```

Rules: only the single-column `Id` key of root entities whose key type has a registered generator; not when that key
is also a foreign key; integer keys are skipped (they stay store-generated). Keys you assign yourself are kept, and
explicit `ValueGeneratedNever()` (for example `ConfigureAsGuidV7`) or `HasValueGenerator` still win
(`ValueGeneratedNever()` keys are filled at save, as before; `HasValueGenerator` keys get your generator's value).

Consequences:

- `Update()`/`Attach()` of an entity whose `string`/`Ulid` key is still default marks it `Added` and generates a key
  (10.x threw). This is EF Core's standard behavior for generated keys, and `Guid` keys already behaved this way.
- The next `dotnet ef migrations add` writes `.ValueGeneratedOnAdd()` for `Ulid`/`string` keys with a generator into
  the model snapshot. The schema does not change (empty `Up`/`Down` if nothing else changed).
- If a context's model asks for a generated key but no `IIdGenerator<TKey>` can be resolved, `Add()` throws
  `InvalidOperationException` instead of silently using a v4 Guid or the default value.
- With `UseInternalServiceProvider(...)` EF Core does not apply the library's options extensions: keys are filled by the
  save interceptor, and `Guid` keys keep EF Core's v4 value from `Add()`.

What to do: nothing for most applications; review the regenerated model snapshot.

Keys filled at save (`ValueGeneratedNever()`, `UseInternalServiceProvider`) are now read through the EF Core model
instead of reflection on the CLR `Id` property:

- `Id` counts as unassigned when it is `null`, an empty string or the property's sentinel. The sentinel is the CLR
  default unless you configure `HasSentinel(...)`: with a sentinel, an `Id` equal to the sentinel is generated and the
  CLR default (for example `Guid.Empty`) is kept as a real value (10.x replaced the default).
- A temporary value is never replaced: it belongs to a store-generated key (identity, sequence). 10.x (and earlier
  11.0 builds) replaced the temporary value of an `int`/`long` identity key with a registered `IIdGenerator<int>`/
  `<long>`, against the documented rule that integer keys stay store-generated. Configure `ValueGeneratedNever()` on
  integer keys that should come from your generator.
- An `Id` that is not mapped (`Ignore(e => e.Id)`) is no longer filled (10.x set the CLR property anyway).
- `Id` is still filled when it is not the whole primary key (part of a composite key, a non-key column, an owned type).

### Ulid keys: call `ConfigureUlidEntities()` (it works now)

EF Core cannot map `Ulid`. In 10.x `ConfigureUlidEntities()` was broken (the key was never found, and model validation
failed with "could not be mapped because it is of type 'Ulid'"), so applications had to map every Ulid property with
`ConfigureAsUlid`. In 11.0 one call maps every `Ulid`/`Ulid?` property as a 26-character string:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.ConfigureUlidEntities();   // FS.EntityFramework.Library.UlidGenerator.EntityFramework
}
```

The stored format is the same as `ConfigureAsUlid` (`Ulid.ToString()`), so existing data and existing
`ConfigureAsUlid` calls keep working; no extra index is created.

### Contexts must come from the container's options

When audit, soft delete, domain events or ID generation is configured, the library checks each resolved context for its interceptor.
A context built from options the container did not build now throws `InvalidOperationException` on resolve (10.x
silently skipped audit, events and key generation):

```csharp
// 11.0: throws when resolved
services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options));

// Fix: use the container's options...
services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs));
services.AddScoped(sp => new AppDbContext(sp.GetRequiredService<DbContextOptions<AppDbContext>>()));
// ...or just AddDbContext / AddDbContextPool / AddDbContextFactory
```

A context configured only in `OnConfiguring` and activated by the container fails the same way: configure it in
`AddDbContext` instead. Contexts you create directly with `new` or from `IDbContextFactory<T>` are not checked.

The check also covers soft delete conversion (`WithSoftDelete()` alone; without it deletes would silently be physical)
and contexts registered with `AddDbContext`, `AddDbContextPool` or `AddDbContextFactory` whose options lost the
library configuration after `Build()`, for example through EF Core 11's
`RemoveDbContext<TContext>(removeConfigurationOnly: true)` in a test host. Call `AddFSEntityFramework<TContext>()…Build()`
again after re-registering the options.

What to do: make sure every context goes through `AddDbContext`, `AddDbContextPool` or `AddDbContextFactory`.
In return, `AddDbContextPool` now really pools (10.x's `Build()` silently made it unpooled), and contexts from
`IDbContextFactory<T>` and singleton contexts get audit, events and key generation (10.x gave them none).
If `TContext` is registered more than once, 11.0 uses the last registration (10.x used the first).

What to do with `AddDbContextPool`: in 10.x each request actually got a new context instance. Now instances are
reused, so any state you keep on the context (fields/properties such as a tenant id set per request) survives
into the next lease. Reset such state per request (for example in a scoped service that sets it on every resolve),
or switch to `AddDbContext`.

What to do with `IDbContextFactory<T>` (or a singleton context): domain event handlers now run for their saves
(10.x dispatched nothing), so review those handlers. They run in a separate scope created for the save, so writes
through an injected `DbContext` are not saved with the triggering save (the handler gets another instance).

### Detailed logging goes to your `ILoggerFactory`

```csharp
// 10.x: WithDetailedLogging() always wrote EF Core's log to the console
// 11.0: EF Core's log goes to the app's ILoggerFactory (your logging configuration filters it)
services.AddFSEntityFramework<AppDbContext>()
    .WithDetailedLogging(enableSensitiveDataLogging: false)
    .Build();

// To keep console output:
services.Configure<DbContextLoggerOptions>(o => o.LogToConsole = true);
```

`MinimumLevel` applies only to the console output.

### `WithSoftDelete()` converts deletes without audit

In 10.x the delete → soft delete conversion ran only inside the audit interceptor. With `WithSoftDelete()` but without
`WithAudit()`, `Remove()`/`DeleteAsync()` of an `ISoftDelete` entity deleted the row **physically**, and the query
filter only hid rows nobody had flagged. In 11.0 `WithSoftDelete()` converts deletes by itself: `IsDeleted = true`,
`DeletedAt` from the registered `TimeProvider` (UTC), `DeletedBy` from the registered `IAuditUserAccessor` (every
audit `Using…()` registers one; without audit only an application registration does, otherwise `null`).

| Configuration | 10.x | 11.0 |
|---|---|---|
| `WithSoftDelete()` + `WithAudit()` | soft delete, `DeletedBy` = user | unchanged |
| `WithSoftDelete()` only | **physical delete** | soft delete, `DeletedBy` = `null` (your `IAuditUserAccessor`'s user if you register one) |
| `WithAudit()` only | soft delete, no library filter | unchanged |
| neither | physical delete | unchanged |

What to do: if you relied on `WithSoftDelete()` without audit deleting rows physically, use `HardDeleteAsync(...)`,
`ExecuteDelete`, or remove `WithSoftDelete()`.

### Several contexts: the first one is the default

In 10.x every `AddFSEntityFramework<TContext>()` registered `IUnitOfWork` again, so with two contexts the last one won
and the first context's unit of work was silently replaced. Now each context gets `IUnitOfWork<TContext>`, and the
first `AddFSEntityFramework<TContext>()` also registers the untyped `IUnitOfWork` (the same instance as its
`IUnitOfWork<TContext>`) and `DbContext`; later calls do not replace them.

```csharp
services.AddFSEntityFramework<SalesDbContext>().Build();     // the default: IUnitOfWork, DbContext
services.AddFSEntityFramework<ReportingDbContext>().Build();

public sealed class ReportService(IUnitOfWork<ReportingDbContext> reporting, IUnitOfWork sales) { ... }
```

Domain repositories and `IDomainUnitOfWork` resolve the untyped `IUnitOfWork`, so they use the first context; a domain
repository takes the context of its unit of work (in 10.x it took the registered `DbContext`, which could be another
context). `new DomainRepository(unitOfWork, context)` throws `ArgumentException` when `context` is not the unit of
work's; use `new DomainRepository(unitOfWork)`. What to
do: inject `IUnitOfWork<TContext>` where a service needs another context, or configure the default context first. A
`DbContext` registration of your own still wins when it comes after `AddFSEntityFramework`.

### Audit user and stamps

- `UsingHttpContext()` reads the claim only from authenticated identities (`ClaimsIdentity.IsAuthenticated`, that is
  with an authentication type), like the tenant source `UsingClaim()`. A claim on an unauthenticated identity no
  longer becomes `CreatedBy`/`UpdatedBy`/`DeletedBy`. Make sure your authentication handler sets an authentication type
  (all ASP.NET Core handlers do).
- The audit user is resolved through the scoped `IAuditUserAccessor` that each `Using…()` method registers. An
  application registration of `IAuditUserAccessor` wins over it, whatever the order; when `Using…()` is called more
  than once, the last call wins (as in 10.x).
- Audit stamps are written through `ICreationAuditableEntity`/`IModificationAuditableEntity`, no longer by reflection
  on public properties named `CreatedAt`, `UpdatedBy`, …: entities that implement the interfaces explicitly are now
  stamped. An entity that implemented an interface explicitly *and* had an unrelated public `CreatedAt` property got
  the stamp on the public property in 10.x and gets it through the interface now.

### `WithInterceptor<T>()` attaches the interceptor

In 10.x `WithInterceptor<T>()` only registered `T` in DI; the interceptor never ran unless you also added it with
`AddInterceptors(...)`. In 11.0 it runs:

- scoped (default) and transient registrations: save changes interceptors only, resolved per call from the scope that
  resolved the context and run after the library's interceptors;
- singleton registrations: any interceptor kind, added to the context options after the library's bridge.

`T` must implement `IInterceptor`, and a scoped or transient `T` that is not only an `ISaveChangesInterceptor` throws
`ArgumentException` at registration. An interceptor whose type you also add in `AddDbContext` is not added twice.
The library's own interceptors (`AuditInterceptor`, `SoftDeleteInterceptor`, `DomainEventInterceptor`,
`IdGenerationInterceptor`) are rejected with `ArgumentException` naming the method that enables them (`WithAudit()`,
`WithSoftDelete()`, `WithDomainEvents()`, `WithIdGeneration()`). A registration of `T` you added yourself (for example
a factory that passes constructor arguments) is kept and only attached, with its own lifetime.

What to do: if you registered a command, connection or transaction interceptor with `WithInterceptor<T>()`, pass
`ServiceLifetime.Singleton` (or keep adding it with `AddInterceptors` and drop `WithInterceptor<T>()`). If you used
both `WithInterceptor<T>()` and `AddInterceptors` for a save changes interceptor added in `OnConfiguring`, remove one
of them.

### `WithAutoTransactions()` and `WithTransactionTimeout()` are removed

They only stored a `TransactionOptions` object that nothing read, so they never had an effect. `TransactionOptions`,
`TransactionConfigurationExtensions.WithAutoTransactions(isolationLevel)` and `WithTransactionTimeout(timeout)` are
removed (compile error).

What to do: delete the calls. For a transaction, use `IUnitOfWork.ExecuteInTransactionAsync(...)` or
`BeginTransactionAsync()` / `CommitTransactionAsync()` (or `context.Database.BeginTransactionAsync(isolationLevel)`
for an isolation level); for a timeout, set the command timeout in the provider options, for example
`UseSqlServer(cs, o => o.CommandTimeout(120))` or `UseNpgsql(cs, o => o.CommandTimeout(120))`.

### Soft delete defers cascades to `SaveChanges`

EF Core cascades `Remove()` to loaded dependents immediately by default. In 10.x a soft-deleted principal therefore
lost its loaded required dependents (physically deleted) and its optional dependents' foreign keys (set to `NULL`),
although the principal row itself was only flagged.

In 11.0, when soft delete conversion is configured (`WithSoftDelete()` or `WithAudit()`), every new context instance
starts with `ChangeTracker.CascadeDeleteTiming` and `DeleteOrphansTiming` set to `CascadeTiming.OnSaveChanges`, and a
pooled context (`AddDbContextPool`, `AddPooledDbContextFactory`) gets them again on every lease (overriding a value
set in its constructor; set another timing after resolving the context if you need one). The removed `ISoftDelete` entity is turned into an update at the start of the save,
before EF Core cascades, so nothing below it changes:

| After `Remove(order)` of a soft-deletable `Order` with loaded children | 10.x | 11.0 |
|---|---|---|
| Required plain dependents (`OrderLine`) | deleted | kept |
| Optional dependents (`Review.OrderId`) | set to `NULL` | kept |
| Loaded `ISoftDelete` dependents (`Comment`) | soft-deleted with the order | kept (live) |
| A dependent you also `Remove()` in the same save | deleted | deleted |
| A foreign key you set to `null` in the same save | `NULL` | `NULL` |
| `db.Entry(line).State` right after `Remove(order)` | `Deleted` | `Unchanged` |
| Not loaded dependents | untouched | untouched |
| `HardDeleteAsync(order)` | cascades | cascades |

Real deletes and orphan removals (`order.Lines.Remove(line)`) still cascade at save time; an orphaned `ISoftDelete`
entity is soft-deleted, and an `ISoftDelete` entity whose principal is really deleted (a plain entity you `Remove()`)
is deleted with it, as the database cascade would do.

What to do: if dependents must go with a soft-deleted principal (for example soft-deletable comments), delete them
explicitly. If code inspects cascade states before saving, call `ChangeTracker.CascadeChanges()` first. If you set
`CascadeDeleteTiming = CascadeTiming.Immediate` yourself (or replace EF Core's `IChangeTrackerFactory`), the library
repairs what EF Core cascaded from a soft-deleted entity after the fact: direct `ISoftDelete` dependents are
soft-deleted with it, other dependents are restored; it cannot tell an explicit change to those dependents from the
cascade, so such changes are discarded.

The core package now references EF Core `[11.0.0, 12.0.0)`. The deferral uses an internal EF Core API; should an
11.x patch change it, the library falls back to the repair mode above and logs one warning (see
[Soft delete](../configuration/soft-delete.md#dependents-of-a-soft-deleted-principal)).

### Disposing a unit of work leaves the context alone

`UnitOfWork.Dispose()` no longer disposes the `DbContext` it wraps, and `DomainUnitOfWork.Dispose()` no longer
disposes the injected `IUnitOfWork`. In 10.x disposing either one broke the context for every other service of the
same DI scope, and a context leased from a pool could go back to the pool while the scope still used it.

Now the context belongs to whoever created it: the DI scope, the pool, or your code. `Dispose()` releases only what
the unit of work owns: a transaction begun through it and still open is rolled back and disposed, and repositories it
created itself are disposed (repositories resolved from DI are left to the container).

```csharp
// Only relevant when you build the unit of work by hand:
await using var context = new AppDbContext(options);   // 11.0: dispose the context yourself
using var uow = new UnitOfWork(context, serviceProvider);
```

What to do: nothing when `IUnitOfWork` comes from DI. If you create a context with `new` and pass it to
`new UnitOfWork(...)`, dispose the context yourself.

`UnitOfWork` and `DomainUnitOfWork` also implement `IAsyncDisposable`: a scope disposed with `DisposeAsync` (ASP.NET
Core requests) rolls an open transaction back asynchronously.

`IUnitOfWork` and `IDomainUnitOfWork` now expose `IAsyncDisposable` as part of their contracts. If you provide a
custom implementation of either interface, implement `DisposeAsync()` as well as `Dispose()`; built-in implementations
already support both.

### Entity equality

`BaseEntity<TKey>.Equals` and `==` return `false` when either entity's `Id` is `null` or the default value, unless
both are the same instance. In 10.x two new entities were equal, so a `HashSet` or `Distinct()` kept only one of them,
and `null` string keys threw `NullReferenceException`.

`BaseEntity<TKey>.GetHashCode()` is now `HashCode.Combine(GetType(), Id)` and `ValueObject.GetHashCode()` combines
the components in order with `HashCode` (10.x: string concatenation and an order-insensitive XOR; a value object
without components threw). Equal objects still have equal hash codes, but the values differ from 10.x and from one
process to the next. What to do: do not persist hash codes or compare them across processes.

### Specifications

- **`EnableSplitQuery()` really splits.** In 10.x it was silently a no-op. With a relational provider the query is now
  sent as one command per collection include. EF Core 11 can throw `DbQueryConcurrencyException` when data changes
  between those commands; the library does not catch it. Remove `EnableSplitQuery()` where you need a single snapshot.
- **`And`/`Or`/`Not` keep the operands' settings.** The combined predicate includes each operand's `AddCriteria`
  conditions (10.x dropped them, which widened the result). `IgnoreQueryFilters`, `IgnoreSoftDeleteFilter`,
  `AsSplitQuery`, identity resolution and tracking are on when any operand sets them; includes are the union.
  Ordering, paging, limit, selector, distinct, grouping, search and tag are not carried (as before).
- **`BaseSpecification<T>`: the last of `ApplyOrderBy`/`ApplyOrderByDescending` wins.** In 10.x the descending key
  silently replaced the ascending one when both were set. For several sort keys use `DomainSpecification<T>`
  (`AddOrderBy`/`AddOrderByDescending` chain as `ThenBy`).
- **`GroupBy`** specifications order by the group key, then by the specification's ordering (10.x produced an
  untranslatable `GroupBy().SelectMany()`).

### Cursor paging

`GetCursorPagedAsync` fixes, which change the pages you get:

- `beforeCursor` returns the items right before the cursor; `HasNext`/`HasPrevious` are correct.
- String cursors work.
- For value-type cursors, backward paging is used when `beforeCursor` is set (not default) and `afterCursor` is null or
  default. In 10.x an `int` `afterCursor` of 0 always won, so `(after: 0, before: 7)` returned the first page.
- A descending primary order (`orderBy: q => q.OrderByDescending(x => x.Key)`) is honored: `after` means "smaller key".
- New overloads for value-type cursors take `TCursor?` (`int?`, `Guid?`...): `null` is "no cursor". Use them for the
  first page: `GetCursorPagedAsync<int>(20, afterCursor: null, beforeCursor: null, p => p.Id)`. With the existing
  overload `afterCursor: 0` is a real cursor ("after 0"): `HasPrevious` is `true` and a descending first page is empty.
  Classes that implement `IRepository<TEntity, TKey>` directly (not through `BaseRepository`) must add the two
  overloads.

### Paging index bases (documentation fix, no runtime change)

| API | Index base |
|---|---|
| `GetPagedAsync`, `GetPagedWithFilterAsync` (`pageIndex`) | **0** (first page is 0) |
| `ToPaginate` / `ToPaginateAsync` (`index`) | 0, relative to `from` |
| `DomainSpecification.ApplyPagingByIndex` | 0 |
| `QueryableExtensions.ApplyPaging` | **1** (first page is 1) |

10.x documented `GetPagedAsync` as one-based. If you passed a one-based page number from an API, you were skipping the
first page; pass `page - 1`.

### Domain events

- Dispatched in `SavingChanges`: before the rows are written, inside the current transaction (unchanged, now
  documented). The default dispatcher isolates handler exceptions: a failing handler is counted in the
  `fs.efcore.domain_event.handler.errors` metric and does not stop the save or the other handlers. A custom dispatcher that throws
  aborts the save.
- `DomainUnitOfWork` no longer dispatches each event a second time when `DomainEventInterceptor` is configured.
- `WithAutoHandlerDiscovery()` (and `WithAutoRepositoryDiscovery()`) scan the calling assembly. In 10.x they scanned the
  library's own assembly and found nothing.
- `DomainEvent.EventId` is a GUID v7 whose timestamp equals `OccurredOn`.
- `Complete()` no longer logs "Domain events configured with dispatcher: X" (it built a second service provider to do
  it). Read `IDomainEventsConfigurationInfo` instead.
- **The handlers of one event run one after another by default** (`DomainEventDispatchOptions.RunHandlersInParallel`
  is `false`; 10.x ran them in parallel). Scoped handlers share the save's scoped `DbContext`, which is not
  thread-safe: two handlers querying it at once made EF Core throw "A second operation was started on this context
  instance", and the default `Isolate` policy only logged it, so that handler's work was lost. Set
  `RunHandlersInParallel = true` only when no handler uses the context:

  ```csharp
  .WithDomainEvents(options => options.RunHandlersInParallel = true)
  ```
- `[DomainEventHandler(Order = n)]` takes effect: handlers with different `Order` values no longer run together but in
  groups, lowest `Order` first (also for post-save handlers). Handlers without the attribute are in group 0. Inside a
  group, handlers run as `RunHandlersInParallel` says.
- A handler registered more than once (`WithHandler` plus assembly discovery, or two modules) is registered, and runs,
  once per event; 10.x ran it once per registration.
- Assembly scanning registers open generic handlers (`LoggingHandler<T> : IDomainEventHandler<T>`) as open generics
  (10.x made building the container throw) and skips decorators (types taking the handler interface they implement).
  `AddDomainEventHandlersWithDecorator` closes an open generic decorator per event, applies a closed one only to its own
  event and throws `ArgumentException` for a type that cannot decorate.
- `WithAttributeBasedDiscovery()` also registers `[DomainEventHandler]` post-save handlers.
- `WithDomainValidation()` and `AddDomainValidation()` validate on save (they registered nothing in 10.x). Entities are
  checked only if they implement the new `IValidatableEntity` or have an `IDomainValidator<TEntity>`, so existing code
  behaves the same until you add either. See [Domain validation](../domain-modeling.md#domain-validation).
  `DomainValidationException` derives from `BusinessRuleValidationException`: an existing
  `catch (BusinessRuleValidationException)` around a save now also catches save-time validation failures.

### Interceptor subclasses

The library adds a single interceptor to each context that forwards every `ISaveChangesInterceptor` member to the
`AuditInterceptor`, `DomainEventInterceptor` and `IdGenerationInterceptor` resolved from the current scope (subclasses
included). In 10.x those instances were in the options themselves, so other interfaces they implemented (for example
`IDbCommandInterceptor`) were active too. Register such an interceptor yourself with `AddInterceptors(...)`.

Subclasses of `AuditInterceptor` that override `SavedChanges`/`SavedChangesAsync` must call `base`: the base
implementation ends a hard delete request after a successful save.

Interceptors you add in the `AddDbContext` options action run before the library's; those added in `OnConfiguring`
run after it. See [Interceptor order](../configuration/fluent-configuration.md#interceptor-order).

### Time comes from `TimeProvider`

Audit timestamps, generated GUID v7/ULID timestamps, metric durations and
`IDomainEventsConfigurationInfo.ConfiguredAt` read the `TimeProvider` registered in the container
(`TimeProvider.System` is registered with `TryAddSingleton`, so yours wins if registered first; a later `AddSingleton`
also wins). Audit timestamps are always `DateTimeKind.Utc`.

The `Func`-based audit and unit-of-work time hooks still work but are obsolete (CS0618). The GUID v7 and ULID `Func`
overloads and timestamped generators were removed in 11.0.0 (see [GUID v7 package merge](#guid-v7-package-merge-and-removed-timestamp-overloads)):

```csharp
// 10.x (obsolete in 11.0; the WithGuidV7/WithUlid(Func) overloads and Timestamped*Generator classes are removed)
.WithAudit().UsingUserProvider(sp => CurrentUser(sp), sp => sp.GetRequiredService<IClock>().UtcNow)
.WithGuidV7(() => clock.UtcNow)
.WithUlid(sp => sp.GetRequiredService<IClock>().UtcNow)
services.AddGenericUnitOfWorkWithAudit<AppDbContext>(sp => CurrentUser(sp), sp => clock.UtcNow)
new TimestampedGuidV7Generator(() => clock.UtcNow) / new TimestampedUlidGenerator(...)   // removed in 11.0

// 11.0
services.AddSingleton<TimeProvider>(myTimeProvider);   // or FakeTimeProvider in tests
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingUserProvider(sp => CurrentUser(sp))
    .WithGuidV7()
    .Build();
services.AddGenericUnitOfWorkWithAudit<AppDbContext>(sp => CurrentUser(sp));
// generators: new GuidV7Generator(timeProvider) / new UlidGenerator(timeProvider)
```

`AuditInterceptor` and `BaseRepository<TEntity, TKey>` gained a trailing optional `TimeProvider? timeProvider`
parameter. Source compiles unchanged; assemblies compiled against 10.x must be recompiled. The `getCurrentTime`
parameter of `AuditInterceptor` still wins over `timeProvider` when both are passed.

### Hard delete requests

`HardDeleteAsync(entity)` without `saveChanges: true` now ends only after a successful save, so retrying a failed
`SaveChangesAsync()` still hard deletes. The request is cleared when a pooled context returns to the pool and whenever
the container hands out a context, so it can never turn a `Remove()` of a later request into a hard delete.

The request covers only the entity passed to `HardDeleteAsync` (and what its delete cascades to). In 10.x it covered
the whole context: every other delete saved with it was physical too. If you relied on that to hard delete several
entities in one save, call `HardDeleteAsync` for each of them.

### Paging arguments are validated

`ToPaginate`/`ToPaginateAsync`, `GetPagedAsync`, `GetPagedWithFilterAsync`, `GetCursorPagedAsync` and
`QueryableExtensions.ApplyPaging` throw `ArgumentOutOfRangeException` for a page size of 0 or less, a negative index
(`ApplyPaging`: less than 1) or `from`, and an offset (`index * size`) larger than `int.MaxValue`. In 10.x a zero size
returned `Pages = int.MaxValue` and negative values reached the database. Validate page numbers that come from
clients before calling these methods, or map the exception to a 400 response.

Specifications: `DomainSpecification.ApplyPagingByIndex` throws `ArgumentOutOfRangeException` (was `ArgumentException`,
its base type, so `catch (ArgumentException)` still works) and also for an offset larger than `int.MaxValue`;
`BaseSpecification.ApplyPaging(skip, take)` rejects a negative `skip` and a `take` of 0 or less; `FindPagedAsync`
rejects a custom specification with `Skip < 0` or `Take <= 0` (it divided by zero).

### GUID v7 package merge and removed timestamp overloads

| API | 10.x | 11.0 |
|---|---|---|
| Package | `FS.EntityFramework.Library.GuidV7` | merged into `FS.EntityFramework.Library`; namespaces unchanged |
| `WithGuidV7(Func<DateTimeOffset>)`, `WithGuidV7(Func<IServiceProvider, DateTimeOffset>)`, `TimestampedGuidV7Generator` | available | removed |
| `WithUlid(Func<DateTimeOffset>)`, `WithUlid(Func<IServiceProvider, DateTimeOffset>)`, `TimestampedUlidGenerator` | available | removed |
| Generator lifetime | scoped | singleton (a scoped `TimeProvider` is unsupported) |
| `WithGuidV7(GuidV7Options)` | - | new; `new GuidV7Options { Monotonic = true }` |

Migration: `dotnet remove package FS.EntityFramework.Library.GuidV7`, register a singleton `TimeProvider`
(`services.AddSingleton<TimeProvider>(...)`, a `FakeTimeProvider` in tests) and call `WithGuidV7()` / `WithUlid()`.
The old `Func` overloads were not obsolete in 10.x, so there is no deprecation period: a call like
`.WithGuidV7(() => clock.UtcNow)` or `.WithUlid(sp => clock.UtcNow)` no longer compiles. `WithGuidV7` deliberately takes
an options object rather than an `Action<GuidV7Options>`, so an old `Func` lambda cannot silently bind to it.

Monotonic mode (`WithGuidV7(new GuidV7Options { Monotonic = true })`) keeps ids strictly increasing within one
generator instance (one per container, not across processes or containers), also when the clock stands still or moves
backwards. The counter (RFC 9562 method 1) is seeded randomly per millisecond, so at least 2048 ids per millisecond are
guaranteed; beyond that the embedded timestamp moves ahead of the clock without waiting. On SQL Server,
`uniqueidentifier` does not sort by GUID byte order, so the sequential benefit of v7 keys is limited there (see
[providers](../providers.md#guid-ordering)).

### Metrics instrument renames

11.0 renames the instruments to the OpenTelemetry-style `fs.efcore.*` namespace, reports durations in **seconds**
(`s`, was `ms`: divide old thresholds by 1000), adds annotation units to the counters (`{operation}`, `{error}`, ...),
and renames the attributes. Update dashboards, alerts and queries:

| 10.x instrument | 11.0 instrument | Unit (10.x → 11.0) |
|---|---|---|
| `repository.operations` | `fs.efcore.repository.operations` | — → `{operation}` |
| `repository.operations.errors` | `fs.efcore.repository.operation.errors` | — → `{error}` |
| `repository.operation.duration` | `fs.efcore.repository.operation.duration` | `ms` → `s` |
| `unitofwork.savechanges` | `fs.efcore.unit_of_work.save_changes` | — → `{call}` |
| `unitofwork.transactions` | `fs.efcore.unit_of_work.transactions` | — → `{operation}` |
| `unitofwork.cache.hits` | `fs.efcore.unit_of_work.repository_cache.hits` | — → `{hit}` |
| `unitofwork.cache.misses` | `fs.efcore.unit_of_work.repository_cache.misses` | — → `{miss}` |
| `interceptor.audit.entities` | `fs.efcore.audit.entities` | — → `{entity}` |
| `interceptor.idgeneration.generated` | `fs.efcore.id_generation.generated` | — → `{id}` |
| `events.dispatched` | `fs.efcore.domain_event.dispatches` | — → `{event}` |
| `events.handler.errors` | `fs.efcore.domain_event.handler.errors` | — → `{error}` |
| `events.dispatch.duration` | `fs.efcore.domain_event.dispatch.duration` | `ms` → `s` |

| 10.x attribute | 11.0 attribute |
|---|---|
| `operation` | `fs.efcore.operation` |
| `error_type` (short type name, `InvalidOperationException`) | `error.type` (full type name, `System.InvalidOperationException`) |
| `status` | `fs.efcore.status` (failures also carry `error.type`) |
| `type` (transactions) | `fs.efcore.transaction.operation` |
| `state` | `fs.efcore.entity.state` |
| `key_type` (`Guid`) | `fs.efcore.key.type` (`System.Guid`) |
| `event_type` (short type name) | `fs.efcore.event.type` (full type name) |
| `handler_type` (short type name) | `fs.efcore.handler.type` (full type name) |

Repository measurements changed too. 10.x counted only `add`, `update`, `delete`, `bulk_insert`, `bulk_delete` and
`query` (`GetByIdAsync` only), and measured duration and errors only for `AddAsync`. 11.0 measures every repository
operation with its own lower_snake_case name (`get_by_id`, `get_all`, `find`, `count`, `get_paged`, ...; `query` is
gone; see the [metrics guide](../configuration/metrics.md#metrics)), each with one count, one duration and one error
on failure; `DomainRepository` specification queries are measured too (new). Calls made by another operation are not
counted separately (`AddAsync(saveChanges: true)` is one `add`).

`FSEntityFrameworkMetrics` takes an optional `IMeterFactory` (resolved from the container): with `services.AddMetrics()`
or a host, the meter is created by the factory, which owns it. `new FSEntityFrameworkMetrics()` still creates its own
meter.

### Repository interfaces

Only code that implements `IRepository<TEntity, TKey>` or `IDomainRepository<TAggregate, TKey>` directly is affected;
classes deriving from `BaseRepository<,>`/`DomainRepository<,>` and callers compile unchanged (apart from the
`IEnumerable` → `IReadOnlyList` change below, which only breaks code that assigns the result to a more specific type
or overrides the methods).

| Before (10.x) | Now (11.0) | Migration |
|---|---|---|
| `IRepository.FindAsync(...)`, `FindAsync<TResult>(...)` return `Task<IEnumerable<T>>` | `Task<IReadOnlyList<T>>` | change the return type of implementations and overrides; callers can index and use `Count` |
| `IDomainRepository.FindAsync(spec)`, `FindAsync<TResult>(spec, selector)`, `FindWithSelectorAsync(...)` return `Task<IEnumerable<T>>` | `Task<IReadOnlyList<T>>` | same |
| — | new `IRepository` members: `GetByIdsAsync`, `MaxByAsync`, `MinByAsync`, `GetAsync(ISpecification<T>)`, `StreamAsync` (4 overloads), `GetKeysetPagedAsync` (3), `GetKeysetPagedWithFilterAsync`, `BulkUpdateAsync` | implement them, or derive from `BaseRepository` |
| — | new set-based `IRepository` members: `SoftDeleteWhereAsync`, `RestoreWhereAsync`, `PurgeDeletedAsync`, `ExecuteDeleteWhereAsync`, `HardDeleteWhereAsync`, `ExecuteUpdateWhereAsync` | implement them, or derive from `BaseRepository`; see the note below |
| — | new `IDomainRepository` members: `StreamAsync(spec)`, `FindKeysetPagedAsync` | implement them, or derive from `DomainRepository` |
| — | new `IRepository` `GetCursorPagedAsync` overloads for nullable value-type cursors (`TCursor?`) | implement them, or derive from `BaseRepository`; see [Cursor paging](#cursor-paging) |
| `BulkUpdate(entities)` | `[Obsolete]`, use `BulkUpdateAsync(entities)` (same behavior) | rename the call |
| `IDomainEventDispatcher` | new `DispatchAfterSaveAsync` with a default that does nothing | implement it if a custom dispatcher should run [post-save handlers](../configuration/domain-events.md#post-save-handlers) |

The set-based members run directly in the database and bypass the change tracker, save interceptors, domain events,
audit-trail capture, aggregate-version interceptors and the tenant write guard (the tenant query filter still applies,
and with `WithMultiTenancy()` an `ExecuteUpdate` that writes `TenantId` always throws); see
[Set-based repository operations](../configuration/soft-delete.md#set-based-repository-operations).
`BulkUpdateAsync` is not one of them: it updates through the change tracker.

Behavior changes in the same area:

- `MaxByAsync`/`MinByAsync` skip rows whose selector value is `null` (as LINQ's `MaxBy`/`MinBy`), so the result is
  the same on every provider.
- Domain event dispatch is unchanged by default (`DomainEventDispatchOptions` defaults: parallel handlers, isolated
  failures, registration order, one dispatch pass).

### Smaller changes

- `WithDetailedLogging()` registers `IDbContextLoggingConfiguration` as a singleton (was scoped).
- Meter `FS.EntityFramework.Library` reports the package version (was the hard-coded `10.0.3`).
- `DomainRepository` search boxes value-type properties and lowercases with `ToLowerInvariant` (culture-independent).
- `BaseRepository` include and paged queries honor `disableTracking: false`.
- `UnitOfWork.ExecuteInTransactionAsync` surfaces the real commit failure.
- `ExecuteInTransactionAsync` runs through the context's execution strategy, so it now works with
  `EnableRetryOnFailure()` (10.x threw "does not support user-initiated transactions"). A transient failure rolls back
  and runs the whole operation again after `ChangeTracker.Clear()`: make the operation repeatable (load or create what it
  changes inside it) and idempotent (a connection lost during the commit also reruns it). Entities tracked before the
  call are Detached after a retry, and with a retrying strategy the call throws `InvalidOperationException` when the
  context has pending changes (save or discard them first). With the default (non-retrying) strategy, a transient
  provider error may now arrive wrapped in EF Core's `InvalidOperationException` ("An exception has been raised that is
  likely due to a transient failure"); catch the inner exception if you matched the provider exception type.
- `IUnitOfWork.ExecuteInTransactionAsync(Func<Task<TKey>>)` is obsolete (CS0618). Use
  `ExecuteInTransactionAsync(async ct => ..., cancellationToken)` (or the overload without a result): the token reaches
  the operation, `BeginTransactionAsync` and `CommitTransactionAsync`, and any result type is accepted (the old overload
  required `IEquatable<TKey>`). Custom `IUnitOfWork` implementations inherit default implementations of the new
  overloads.
- `HardDeleteAsync(id)` purges a soft-deleted row (10.x found nothing and did nothing). It ignores only the soft delete
  filter; the tenant filter and your other named filters still apply.
- `IUnitOfWork` has transaction overloads with a `CancellationToken` (default interface members); `UnitOfWork` and
  `DomainUnitOfWork` pass the token to EF Core. A canceled commit rolls back (the rollback itself is not canceled).
  Your own `IUnitOfWork` implementations compile unchanged, but the inherited defaults drop the token: override them.
- `DomainEventDispatcher` logs handler failures through `ILogger<DomainEventDispatcher>` (was `Debug.WriteLine`), with
  the exception the handler threw (a synchronous throw is no longer wrapped in `TargetInvocationException`).
  `UnitOfWork` logs errors swallowed during disposal through `ILogger<UnitOfWork>`.
- `UnitOfWork.GetRepository<TRepository>()` scans for repository types (for the error message) only in DEBUG builds of the library.
- `DomainEventDispatcher(null)` throws `ArgumentNullException` for `null` instead of failing later.
- Binary compatibility: constructors gained trailing optional parameters (`TimeProvider? timeProvider = null` on
  `AuditInterceptor` and `BaseRepository<TEntity, TKey>`, `bool? tracingEnabled = null` on `BaseRepository<TEntity, TKey>`,
  `IMeterFactory? meterFactory = null` on `FSEntityFrameworkMetrics`). Source compiles unchanged; recompile assemblies
  built against 10.x.

## New in 11.0

| Feature | Docs |
|---|---|
| `FS.EntityFramework.Library.AspNetCore` package | [ASP.NET Core](../aspnetcore.md) |
| `TimeProvider` for every timestamp; deterministic tests with `FakeTimeProvider` | [Testing](../testing.md) |
| Named soft delete filter, `ApplyIgnoreSoftDeleteFilter()` | [Soft delete](../configuration/soft-delete.md) |
| Keys generated on `Add()`, compiled model support | [ID generation](../configuration/id-generation.md) |
| Nested filter paths, `FilterOptions` (`SearchableProperties`, `DateTimeKind`), `WithNestedFilterPaths()`, `WithFilterOptions()` | [Filtering](../configuration/filtering.md) |
| Cursor paging with nullable value-type cursors | [Paging](../configuration/paging.md) |
| Composite keyset paging, streaming, `GetByIdsAsync`, `MaxByAsync`/`MinByAsync` | [Paging](../configuration/paging.md#composite-keyset-paging), [Repositories](../configuration/repositories.md#batch-reads) |
| Domain event dispatch options, dispatch passes, post-save handlers, handler order groups | [Domain events](../configuration/domain-events.md#dispatch-options) |
| Save-time domain validation (`IValidatableEntity`, `IDomainValidator<TEntity>`) | [Domain modeling](../domain-modeling.md#domain-validation) |
| Multi-tenancy: named tenant filter, write checks, ASP.NET Core tenant sources | [Multi-tenancy](../configuration/multi-tenancy.md) |
| Transactional outbox for integration events | [Transactional outbox](../configuration/outbox.md) |
| Change history (`WithChangeHistory()`), `IAuditUserAccessor` | [Audit](../configuration/audit.md#change-history) |
| Set-based soft delete, restore, purge, `ExecuteUpdate`/`ExecuteDelete` | [Soft delete](../configuration/soft-delete.md#set-based-repository-operations) |
| Optimistic concurrency for aggregates (`WithOptimisticConcurrency()`) | [Optimistic concurrency](../configuration/concurrency.md) |
| Value objects as complex types (`ComplexValueObjectsFromAssembly`) | [Domain modeling](../domain-modeling.md#value-objects) |
| Filter allow-lists and limits for untrusted input, `ExcludeFromFiltering()` | [Filtering](../configuration/filtering.md) |
| OpenTelemetry-style metrics (`fs.efcore.*`) and opt-in tracing (`WithTracing()`) | [Metrics, tracing and logging](../configuration/metrics.md) |
| GUID v7 in the core package, monotonic option | [ID generation](../configuration/id-generation.md) |
| `AddDbContextPool`, `AddDbContextFactory` and singleton contexts fully supported | [Fluent configuration](../configuration/fluent-configuration.md#how-build-works) |
| Provider behavior verified on PostgreSQL and SQL Server | [Database providers](../providers.md) |

## Upgrading from 9.x to 10.x

10.x targets `net10.0` and added the type-safe `FilterBuilder<T>`, filter groups, dynamic sorting, cursor paging,
projections and metrics. Move the project to .NET 10 and update the packages. There are no detailed migration notes for
this step; if something does not compile, please
[open an issue](https://github.com/furkansarikaya/FS.EntityFramework.Library/issues).

