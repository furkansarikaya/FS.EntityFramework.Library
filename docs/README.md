# FS.EntityFramework.Library documentation

Everything on these pages describes FS.EntityFramework.Library 11.x (`net11.0`, EF Core 11). Code samples use the real
API; if a sample and the library disagree, that is a documentation bug — please
[open an issue](https://github.com/furkansarikaya/FS.EntityFramework.Library/issues).

## Start here

| Page | What it covers |
|---|---|
| [Getting started](getting-started.md) | Install, register a context, save and query an entity in a few minutes |
| [Fluent configuration](configuration/fluent-configuration.md) | `AddFSEntityFramework<T>()` … `Build()`, every `With…` method, how `Build()` wraps your context registration, interceptor order |
| [Upgrading](migration/upgrading.md) | Version/framework table and the step-by-step 10.x → 11.0 guide |

## Data access

| Page | What it covers |
|---|---|
| [Repositories and unit of work](configuration/repositories.md) | `IUnitOfWork`, `IRepository<TEntity, TKey>`, CRUD, projections, batch reads, set-based operations, transactions, custom repositories, `IQueryable` helpers |
| [Specifications](configuration/specifications.md) | `DomainSpecification<T>` and `BaseSpecification<T>`: criteria, includes, ordering, paging, search, composition, query filters |
| [Filtering and sorting](configuration/filtering.md) | `FilterBuilder<T>`, `FilterModel`, operators, groups, scopes, nested paths, allow-lists and limits for untrusted input |
| [Paging](configuration/paging.md) | Offset paging (and which APIs are 0- or 1-based), cursor paging, composite keyset paging, streaming |

## Data integrity and history

| Page | What it covers |
|---|---|
| [Audit and change history](configuration/audit.md) | `CreatedAt`/`CreatedBy`/`UpdatedAt`/`UpdatedBy`, user sources, `IAuditUserAccessor`, the `AuditTrailEntry` change history, masking and exclusions |
| [Soft delete](configuration/soft-delete.md) | `ISoftDelete`, the named `"FS.SoftDelete"` filter, restore, hard delete, set-based operations, cascades |
| [Multi-tenancy](configuration/multi-tenancy.md) | The named `"FS.Tenant"` filter, write checks, tenant identifiers and collations, cross-tenant access |
| [Optimistic concurrency](configuration/concurrency.md) | `WithOptimisticConcurrency()`, aggregate `Version` as concurrency token, `ConcurrencyConflictException`, retries |
| [ID generation](configuration/id-generation.md) | GUID v7, ULID, custom generators, keys assigned on `Add()`, compiled models |

## Events and messaging

| Page | What it covers |
|---|---|
| [Domain events](configuration/domain-events.md) | Raising and handling events, dispatch inside the save, dispatch options, post-save handlers, registration without the fluent API |
| [Transactional outbox](configuration/outbox.md) | `IIntegrationEvent`, `WithOutbox()`, `ApplyOutbox()`, `OutboxProcessor<TContext>`, retries, dead letters, at-least-once delivery |

## Domain-driven design

| Page | What it covers |
|---|---|
| [Domain modeling](domain-modeling.md) | Entities, aggregate roots, value objects (complex types), business rules, `DomainGuard`, domain repositories, `IDomainUnitOfWork` |

## Observability and build

| Page | What it covers |
|---|---|
| [Metrics, tracing and logging](configuration/metrics.md) | OpenTelemetry-compatible instruments and activities, EF Core logging through `ILoggerFactory` |
| [Trimming and native AOT](trimming.md) | What the trim/AOT annotations mean for your build, reflection-free alternatives |

## Hosting, providers, testing

| Page | What it covers |
|---|---|
| [ASP.NET Core](aspnetcore.md) | The `FS.EntityFramework.Library.AspNetCore` package: `UsingHttpContext()`, tenant `UsingClaim()`/`UsingHeader()` |
| [Database providers](providers.md) | Provider-agnostic design and the PostgreSQL / SQL Server differences the integration suite pins |
| [Testing](testing.md) | Testing your application with `FakeTimeProvider`; how this repository's suites run |
| [Troubleshooting](troubleshooting.md) | Exceptions the library throws and what they mean |

## Project

- [Changelog](../CHANGELOG.md)
- [Contributing](../CONTRIBUTING.md), [code of conduct](../CODE_OF_CONDUCT.md) and [security policy](../SECURITY.md)
