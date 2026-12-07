# FS.EntityFramework.Library documentation

Everything on these pages describes FS.EntityFramework.Library 11.x (`net11.0`, EF Core 11). Code samples use the real
API; if a sample and the library disagree, that is a documentation bug — please
[open an issue](https://github.com/furkansarikaya/FS.EntityFramework.Library/issues).

## Start here

| Page | What it covers |
|---|---|
| [Getting started](getting-started.md) | Install, register a context, save and query an entity in a few minutes |
| [Fluent configuration](configuration/fluent-configuration.md) | `AddFSEntityFramework<T>()` … `Build()`, every `With…` method, how `Build()` wraps your context registration |
| [Upgrading](migration/upgrading.md) | Version/framework table and the step-by-step 10.x → 11.0 guide |

## Data access

| Page | What it covers |
|---|---|
| [Repositories and unit of work](configuration/repositories.md) | `IUnitOfWork`, `IRepository<TEntity, TKey>`, CRUD, bulk and set-based operations, batch reads, projections, transactions, custom repositories |
| [Paging](configuration/paging.md) | Offset paging (and which APIs are 0- or 1-based), cursor paging, composite keyset paging, streaming, `IPaginate<T>` |
| [Filtering and sorting](configuration/filtering.md) | `FilterBuilder<T>`, `FilterModel`, operators, groups, scopes, nested-path opt-in, allow-lists and limits for untrusted input, parameterized values |
| [Specifications](configuration/specifications.md) | `DomainSpecification<T>`, includes, ordering, paging, search, composition, query filters |
| [Transactional outbox](configuration/outbox.md) | `IIntegrationEvent`, `WithOutbox()`, `ApplyOutbox()`, `OutboxProcessor<TContext>`, at-least-once delivery |

## Cross-cutting features

| Page | What it covers |
|---|---|
| [Audit](configuration/audit.md) | `CreatedAt`/`CreatedBy`/`UpdatedAt`/`UpdatedBy`, user providers and `IAuditUserAccessor`, `TimeProvider`, change history (audit trail) |
| [Soft delete](configuration/soft-delete.md) | `ISoftDelete`, the named `"FS.SoftDelete"` filter, restore, hard delete, set-based operations, tenant filters |
| [Multi-tenancy](configuration/multi-tenancy.md) | The named `"FS.Tenant"` filter, write checks, tenant identifiers and collations, ASP.NET Core tenant resolution |
| [ID generation](configuration/id-generation.md) | GUID v7, ULID, custom generators, keys assigned on `Add()`, compiled models |
| [Domain events](configuration/domain-events.md) | Raising, handling and dispatching events, dispatch options, post-save handlers, synchronous `SaveChanges()` |
| [Metrics, tracing and logging](configuration/metrics.md) | OpenTelemetry-compatible metrics and tracing, EF Core logging through `ILoggerFactory` |

## Domain-driven design

| Page | What it covers |
|---|---|
| [Domain modeling](domain-modeling.md) | Entities, aggregate roots, optimistic concurrency, value objects (complex types), business rules, `DomainGuard`, domain repositories |

## Hosting, providers, testing

| Page | What it covers |
|---|---|
| [ASP.NET Core](aspnetcore.md) | The `FS.EntityFramework.Library.AspNetCore` package, `UsingHttpContext()`, tenant `UsingClaim()`/`UsingHeader()` |
| [Database providers](providers.md) | Provider-agnostic design and the PostgreSQL / SQL Server differences the integration suite pins |
| [Testing](testing.md) | Testing your application with `FakeTimeProvider`; how this repository's suites run |
| [Troubleshooting](troubleshooting.md) | Exceptions the library throws and what they mean |

## Elsewhere

- [Changelog](../CHANGELOG.md)
- [Contributing](../CONTRIBUTING.md) and [security policy](../SECURITY.md)
