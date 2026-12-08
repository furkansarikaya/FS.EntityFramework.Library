# Fluent configuration

All features are configured through one chain that starts with `AddFSEntityFramework<TContext>()` and ends with
`Build()`:

```csharp
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;

services.AddDbContext<AppDbContext>(o => o.UseSqlServer(connectionString));   // 1. the context first

services.AddFSEntityFramework<AppDbContext>()                                  // 2. the library
    .WithAudit()
        .UsingHttpContext()                         // or UsingUserProvider / UsingUserContext<T> / UsingStaticUser
    .WithSoftDelete()
    .WithGuidV7()
    .WithDomainEvents()
        .UsingDefaultDispatcher()
        .WithAutoHandlerDiscovery()
    .Complete()
    .WithDomainDrivenDesign()
        .WithAutoRepositoryDiscovery()
    .Complete()
    .WithNestedFilterPaths(maxDepth: 2)
    .WithMetrics()
    .WithDetailedLogging()
    .Build();                                       // 3. always last
```

Every feature is optional. `AddFSEntityFramework<TContext>()` alone registers `IUnitOfWork` (scoped) and
`TimeProvider.System` (with `TryAddSingleton`, so a `TimeProvider` you registered earlier is kept).

It also registers `IUnitOfWork<TContext>` and, unless one is registered already, `DbContext` (scoped, resolving
`TContext`), which domain repositories use.

### Multiple contexts

Configure each context with its own `AddFSEntityFramework<TContext>()…Build()` chain. Each registers
`IUnitOfWork<TContext>`. The **first** one is the default: it registers the untyped `IUnitOfWork` (the same instance as
its `IUnitOfWork<TContext>`, so both see the same transaction) and `DbContext`, with `TryAdd`; later calls do not
replace them.

```csharp
services.AddFSEntityFramework<SalesDbContext>().WithAudit().UsingHttpContext().Build();   // default context
services.AddFSEntityFramework<ReportingDbContext>().Build();

public sealed class Exporter(IUnitOfWork sales, IUnitOfWork<ReportingDbContext> reporting) { /* ... */ }
```

Domain repositories (`IDomainRepository<,>`) and `IDomainUnitOfWork` resolve the untyped `IUnitOfWork` and work on its
context, the default one; a domain repository always takes the context of its unit of work, even when you register
`DbContext` for another context. Interceptors, audit, soft delete and the other features apply to each context as
its own chain configures them; container-wide registrations (for example `TimeProvider`, `FilterOptions`, domain event
handlers and their dispatch options) are shared.

## Reference

| Method | Returns | What it does | Page |
|---|---|---|---|
| `WithAudit()` | `IAuditConfigurationBuilder` | Starts audit configuration; finish with one user source below | [Audit](audit.md) |
| `.UsingHttpContext(claimType)` | builder | User from `HttpContext.User` (package `FS.EntityFramework.Library.AspNetCore`) | [ASP.NET Core](../aspnetcore.md) |
| `.UsingUserProvider(Func<IServiceProvider, string?>)` | builder | User from your function, called per save | [Audit](audit.md) |
| `.UsingUserContext<TUserContext>()` | builder | User from a registered `IUserContext` implementation | [Audit](audit.md) |
| `.UsingStaticUser(string)` | builder | A fixed user (jobs, tests) | [Audit](audit.md) |
| `WithSoftDelete()` | builder | Converts deletes of `ISoftDelete` entities into soft deletes (with or without audit) and registers the soft delete model configuration used by `FSDbContext` | [Soft delete](soft-delete.md) |
| `WithOptimisticConcurrency(...)` | builder | Aggregate `Version` as concurrency token, incremented on every write; conflicts as `ConcurrencyConflictException` | [Optimistic concurrency](concurrency.md) |
| `WithIdGeneration()` | `IIdGenerationConfigurationBuilder` | Key generation; `.WithGenerator<TKey, TGenerator>()`, `.WithGenerator<TKey>(instance)`, `.WithGenerator<TKey>(factory)`, `.Complete()` | [ID generation](id-generation.md) |
| `WithGuidV7()` | builder | GUID v7 for `Guid` keys (core package) | [ID generation](id-generation.md) |
| `WithUlid()` | builder | ULID for `Ulid` keys (package `…UlidGenerator`) | [ID generation](id-generation.md) |
| `WithDomainEvents()` | `IDomainEventsConfigurationBuilder` | Dispatcher and handler registration; must end with `.Complete()` | [Domain events](domain-events.md) |
| `WithDomainDrivenDesign()` | `IDomainConfigurationBuilder` | `IDomainUnitOfWork` and domain repositories; ends with `.Complete()` | [Domain modeling](../domain-modeling.md#domain-repositories) |
| `WithDomainValidation()` | `IDomainConfigurationBuilder` | Checks `IValidatableEntity` invariants and `IDomainValidator<T>`s on every save | [Domain modeling](../domain-modeling.md#domain-validation) |
| `WithNestedFilterPaths(maxDepth = 2)` | builder | Allows dotted filter/sort fields through mapped navigations (container-wide `FilterOptions`) | [Filtering](filtering.md#nested-paths) |
| `WithFilterOptions(options)` | builder | Sets the container-wide `FilterOptions`: nested paths, searchable properties, `DateTime` kind | [Filtering](filtering.md#searchable-properties) |
| `WithMetrics()` | builder | Registers `FSEntityFrameworkMetrics` (meter `FS.EntityFramework.Library`, through `IMeterFactory` when registered) | [Metrics, tracing and logging](metrics.md) |
| `WithTracing()` | builder | Activities on `FSEntityFrameworkTracing.ActivitySource` (`FS.EntityFramework.Library`) while a listener samples it | [Metrics, tracing and logging](metrics.md#tracing) |
| `WithDetailedLogging(enableSensitiveDataLogging = false)` | builder | Detailed errors, optional sensitive data logging, EF Core log to `ILoggerFactory` | [Metrics, tracing and logging](metrics.md#logging) |
| `WithCustomRepository<TEntity, TKey, TRepository>(lifetime)` | builder | Registers your `IRepository<TEntity, TKey>` implementation | [Repositories](repositories.md#custom-repositories) |
| `WithRepositoriesFromAssembly(assembly, lifetime)`, `WithRepositories(assembly, filter, lifetime)` | builder | Registers every `IRepository<,>` implementation found in an assembly | [Repositories](repositories.md#custom-repositories) |
| `WithInterceptor<TInterceptor>(lifetime = Scoped)` | builder | Registers the interceptor and attaches it to the context (see [Interceptor order](#interceptor-order)) | [below](#your-own-interceptors) |
| `WithServices(Action<IServiceCollection>)` | builder | Runs your registrations inside the chain | — |
| `When(bool, Action<IFSEntityFrameworkBuilder>)`, `When(Func<…, bool>, …)` | builder | Conditional configuration | — |
| `ValidateConfiguration()` | builder | Throws if the context or `IUnitOfWork` is not registered | — |
| `Build()` | `IServiceCollection` | Wires everything into the context registration. Call it last | [below](#how-build-works) |

Conditional configuration example:

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingHttpContext()
    .When(builder.Environment.IsDevelopment(), b => b.WithDetailedLogging(enableSensitiveDataLogging: true))
    .When(b => metricsEnabled, b => b.WithMetrics())
    .Build();
```

## How `Build()` works

`Build()` never creates your context. It finds the last registration of `TContext` and:

0. **Finds whose options EF Core builds.** Usually `DbContextOptions<TContext>`. With
   `AddDbContext<TContext, TImplementation>()` or `AddDbContextPool<TContext, TImplementation>()` EF Core builds
   `DbContextOptions<TImplementation>` only, so the library configures those options, detects pooling on
   `TImplementation`, and wraps both the `TContext` and the `TImplementation` registrations. If several implementation
   types of `TContext` are registered, `Build()` throws `InvalidOperationException`: call
   `AddFSEntityFramework<TImplementation>()` for the type you resolve.

1. **Adds the library to the context options.** It registers an EF Core `IDbContextOptionsConfiguration<TContext>`,
   which EF Core applies when it builds the options for `AddDbContext`, `AddDbContextPool`, `AddDbContextFactory` and
   `AddPooledDbContextFactory` alike. It adds one stateless interceptor (the "bridge") and, when ID generation is
   configured, the convention that generates keys on `Add()`.
2. **Wraps the context registration.** The registration keeps its lifetime, its factory (for a pool: the lease) or its
   type activation (through a keyed inner registration, so `ValidateOnBuild` still checks the constructor), and
   additionally records which DI scope resolved each context instance.

When EF Core saves, the bridge resolves `AuditInterceptor`, the soft delete interceptor (`WithSoftDelete()`),
`DomainEventInterceptor`, `IdGenerationInterceptor` and your scoped/transient `WithInterceptor<T>()` interceptors
**from the scope that resolved the context**, per call. Nothing scoped is captured in the shared options, so:

- `AddDbContextPool` stays pooled; a leased instance uses the interceptors of the scope that leased it.
- Singleton options, `ValidateScopes = true` and `ValidateOnBuild = true` work.
- Contexts created by `IDbContextFactory<TContext>`, with `new` from container-resolved options, and singleton contexts
  have no recorded scope; for them each save (and each generated key) uses a short-lived scope of the application
  provider, disposed right after. Scoped services such as a current-user service are fresh instances there.
- Per-context library state (a pending hard delete request, the recorded scope) is reset when a pooled context returns
  to the pool, and whenever the container hands out a context.

`Build()` is idempotent: calling it again for the same context replaces the library's options configuration (with
the generators registered by then) and does not wrap the registration twice.

### Interceptor order

Within one save, interceptors run in this order:

1. interceptors added in your `AddDbContext(o => o.AddInterceptors(...))` options action;
2. the library bridge: `AuditInterceptor` → soft delete → `DomainEventInterceptor` → `IdGenerationInterceptor` for
   `SaveChangesAsync` and the other members; for the synchronous `SaveChanges()` the domain event check runs first
   (see [Domain events](domain-events.md#synchronous-savechanges)); then your scoped and transient
   `WithInterceptor<T>()` interceptors, in registration order;
3. your singleton `WithInterceptor<T>()` interceptors, in registration order;
4. interceptors added in `OnConfiguring`.

Steps 2 and 3 do not depend on the order of the `WithInterceptor<T>()` calls across lifetimes: a scoped interceptor
always runs before a singleton one, even when the singleton was registered first. Registration order counts only
among the scoped/transient ones and among the singletons.

Only `ISaveChangesInterceptor` members are forwarded to the library's interceptors. If you subclass one of them and
also implement another interceptor interface (for example `IDbCommandInterceptor`), register that instance yourself
with `AddInterceptors`.

### Your own interceptors

`WithInterceptor<TInterceptor>(lifetime)` registers `TInterceptor` as itself and attaches it to every context of the
builder:

- **Scoped (default) or transient:** save changes interceptors only (`ISaveChangesInterceptor`). EF Core options hold
  shared instances, so the bridge resolves the interceptor per call from the scope that resolved the context (a new
  instance per call for transient) and runs it after the library's interceptors. Any other interceptor kind, or a type
  that is a save changes interceptor and another kind, throws `ArgumentException`: register it as a singleton.
- **Singleton:** any interceptor kind (command, connection, transaction, materialization, save changes). One instance
  is added to the context options after the bridge.
- An interceptor whose type you also add in `AddDbContext` runs once: the library does not add a second one.
- An interceptor registered for a base context type also runs for contexts derived from it, whatever its lifetime.
- A registration of `TInterceptor` that already exists (for example your `AddScoped(sp => new MyInterceptor(...))`,
  registered before the call) is kept and only attached, with its own lifetime; the `lifetime` argument is then
  ignored. Calling `WithInterceptor<T>()` twice attaches `T` once.
- The library's own interceptors cannot be registered this way: `WithInterceptor<AuditInterceptor>()`,
  `<SoftDeleteInterceptor>()`, `<DomainEventInterceptor>()`, `<IdGenerationInterceptor>()` (or any other library type)
  throw `ArgumentException` naming `WithAudit()`, `WithSoftDelete()`, `WithDomainEvents()` or `WithIdGeneration()`.
  (Before 11.0, `WithInterceptor<AuditInterceptor>()` after `WithAudit()` replaced the audit registration and broke
  every save.)

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingHttpContext()
    .WithInterceptor<OutboxSaveChangesInterceptor>()                              // scoped, after audit
    .WithInterceptor<SlowCommandLogger>(ServiceLifetime.Singleton)               // a DbCommandInterceptor
    .Build();
```

In 10.x `WithInterceptor<T>()` only registered the service and the interceptor never ran.

### Contexts must use the container's options

When audit, soft delete, domain events or ID generation is configured, resolving a context whose options do not contain the bridge
throws `InvalidOperationException`, because the features would silently not run. That happens for contexts built from
options the container did not build:

```csharp
// Throws when resolved: options built by hand
services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(cs).Options));

// Works: the container's options
services.AddDbContext<AppDbContext>(o => o.UseSqlite(cs));
services.AddScoped(sp => new AppDbContext(sp.GetRequiredService<DbContextOptions<AppDbContext>>()));
```

A context configured only in `OnConfiguring` fails the same way; configure the provider in `AddDbContext` instead.
The check is skipped (and the context is not initialized on resolve) when every public constructor takes
`DbContextOptions` and the options come from EF Core's own registration.

### `UseInternalServiceProvider`

With `UseInternalServiceProvider(...)` EF Core does not apply the library's options extensions. The bridge still runs
(audit, events, save-time key generation), but keys are not generated on `Add()`: `Guid` keys keep EF Core's v4
value until the save, and string/`Ulid` keys are filled at save.

## Without the fluent API

`AddGenericUnitOfWork<TContext>()`, `AddGenericUnitOfWorkWithAudit<TContext>(getCurrentUser)` and
`AddGenericUnitOfWorkWithAudit<TContext, TUserContext>()` (namespace `FS.EntityFramework.Library`) register the unit of
work and the audit interceptor without `Build()`. In that case nothing adds the interceptor to your context; add it
yourself:

```csharp
services.AddGenericUnitOfWorkWithAudit<AppDbContext>(sp => sp.GetService<ICurrentUser>()?.Id);
services.AddDbContext<AppDbContext>((sp, o) => o
    .UseSqlite(cs)
    .AddInterceptors(sp.GetRequiredService<AuditInterceptor>()));   // options are scoped with AddDbContext
```

This does not work with `AddDbContextPool` (pooled options are shared and cannot hold a scoped interceptor). The fluent
API with `Build()` handles every registration style and is the recommended path.
