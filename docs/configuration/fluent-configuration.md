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

## Reference

| Method | Returns | What it does | Page |
|---|---|---|---|
| `WithAudit()` | `IAuditConfigurationBuilder` | Starts audit configuration; finish with one user source below | [Audit](audit.md) |
| `.UsingHttpContext(claimType)` | builder | User from `HttpContext.User` (package `FS.EntityFramework.Library.AspNetCore`) | [ASP.NET Core](../aspnetcore.md) |
| `.UsingUserProvider(Func<IServiceProvider, string?>)` | builder | User from your function, called per save | [Audit](audit.md) |
| `.UsingUserContext<TUserContext>()` | builder | User from a registered `IUserContext` implementation | [Audit](audit.md) |
| `.UsingStaticUser(string)` | builder | A fixed user (jobs, tests) | [Audit](audit.md) |
| `WithSoftDelete()` | builder | Registers the soft delete model configuration used by `FSDbContext` | [Soft delete](soft-delete.md) |
| `WithIdGeneration()` | `IIdGenerationConfigurationBuilder` | Key generation; `.WithGenerator<TKey, TGenerator>()`, `.WithGenerator<TKey>(instance)`, `.WithGenerator<TKey>(factory)`, `.Complete()` | [ID generation](id-generation.md) |
| `WithGuidV7()` | builder | GUID v7 for `Guid` keys (package `…GuidV7`) | [ID generation](id-generation.md) |
| `WithUlid()` | builder | ULID for `Ulid` keys (package `…UlidGenerator`) | [ID generation](id-generation.md) |
| `WithDomainEvents()` | `IDomainEventsConfigurationBuilder` | Dispatcher and handler registration; must end with `.Complete()` | [Domain events](domain-events.md) |
| `WithDomainDrivenDesign()` | `IDomainConfigurationBuilder` | `IDomainUnitOfWork` and domain repositories; ends with `.Complete()` | [Domain modeling](../domain-modeling.md#domain-repositories) |
| `WithNestedFilterPaths(maxDepth = 2)` | builder | Allows dotted filter/sort fields through mapped navigations | [Filtering](filtering.md#nested-paths) |
| `WithMetrics()` | builder | Registers `FSEntityFrameworkMetrics` (meter `FS.EntityFramework.Library`) | [Metrics and logging](metrics.md) |
| `WithDetailedLogging(enableSensitiveDataLogging = false)` | builder | Detailed errors, optional sensitive data logging, EF Core log to `ILoggerFactory` | [Metrics and logging](metrics.md#logging) |
| `WithCustomRepository<TEntity, TKey, TRepository>(lifetime)` | builder | Registers your `IRepository<TEntity, TKey>` implementation | [Repositories](repositories.md#custom-repositories) |
| `WithRepositoriesFromAssembly(assembly, lifetime)`, `WithRepositories(assembly, filter, lifetime)` | builder | Registers every `IRepository<,>` implementation found in an assembly | [Repositories](repositories.md#custom-repositories) |
| `WithInterceptor<TInterceptor>(lifetime)` | builder | Registers the type in DI only; add it to the context yourself with `AddInterceptors` | — |
| `WithServices(Action<IServiceCollection>)` | builder | Runs your registrations inside the chain | — |
| `When(bool, Action<IFSEntityFrameworkBuilder>)`, `When(Func<…, bool>, …)` | builder | Conditional configuration | — |
| `ValidateConfiguration()` | builder | Throws if the context or `IUnitOfWork` is not registered | — |
| `WithAutoTransactions(isolationLevel)`, `WithTransactionTimeout(timeout)` | builder | Store `TransactionOptions` in `IOptions<TransactionOptions>`; the library itself does not read them | — |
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

1. **Adds the library to the context options.** It registers an EF Core `IDbContextOptionsConfiguration<TContext>`,
   which EF Core applies when it builds the options for `AddDbContext`, `AddDbContextPool`, `AddDbContextFactory` and
   `AddPooledDbContextFactory` alike. It adds one stateless interceptor (the "bridge") and, when ID generation is
   configured, the convention that generates keys on `Add()`.
2. **Wraps the context registration.** The registration keeps its lifetime, its factory (for a pool: the lease) or its
   type activation (through a keyed inner registration, so `ValidateOnBuild` still checks the constructor), and
   additionally records which DI scope resolved each context instance.

When EF Core saves, the bridge resolves `AuditInterceptor`, `DomainEventInterceptor` and `IdGenerationInterceptor`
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
2. the library bridge: `AuditInterceptor` → `DomainEventInterceptor` → `IdGenerationInterceptor` for
   `SaveChangesAsync`; for the synchronous `SaveChanges()` the domain event check runs first
   (see [Domain events](domain-events.md#synchronous-savechanges));
3. interceptors added in `OnConfiguring`.

Only `ISaveChangesInterceptor` members are forwarded to the library's interceptors. If you subclass one of them and
also implement another interceptor interface (for example `IDbCommandInterceptor`), register that instance yourself
with `AddInterceptors`.

### Contexts must use the container's options

When audit, domain events or ID generation is configured, resolving a context whose options do not contain the bridge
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
