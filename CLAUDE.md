# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project

FS.EntityFramework.Library is a set of NuGet packages on top of EF Core: repositories and unit of work, specifications,
dynamic filtering, offset/cursor/keyset paging, audit and change history, soft delete, multi-tenancy, domain events, a
transactional outbox, DDD building blocks (optimistic concurrency), application-side ID generation, metrics and
tracing, configured through a fluent API (`AddFSEntityFramework<TContext>()…Build()`). Cross-cutting features are
opt-in.

| Package (`src/`) | Contents | Dependencies |
|---|---|---|
| `FS.EntityFramework.Library` | everything including GUID v7 generation, except the below | `Microsoft.EntityFrameworkCore` only |
| `FS.EntityFramework.Library.AspNetCore` | `UsingHttpContext()`, tenant `UsingClaim()`/`UsingHeader()` | core + `FrameworkReference Microsoft.AspNetCore.App` |
| `FS.EntityFramework.Library.UlidGenerator` | `WithUlid()`, `ConfigureUlidEntities`, `ConfigureAsUlid` | core + `Ulid` |

The package major version tracks the target framework: 11.x targets `net11.0` only (EF Core 11; this line), 10.x
(`net10.0`) lives on `release/10.x` (security fixes only), 9.x targeted `net9.0`. Do not add other target frameworks. The version is set
once in `Directory.Build.props`; `Directory.Build.targets` publishes sibling package dependencies as
`[Version, NextMajor)` (guarded by `FSCheckSiblingRange`, checked again on the packed .nuspec files in CI).

**Provider-agnostic.** `src/` never references `Microsoft.EntityFrameworkCore.Relational` or a provider package; work
only through EF Core abstractions (interceptors, conventions, value generators, named query filters, LINQ). Provider
behavior is verified by the integration suite instead.

**No shared-framework `Microsoft.Extensions.*` `PackageReference`s** (NU1510). The .NET 11 base shared framework
holds only `Caching`, `Configuration`, `DependencyInjection`, `Diagnostics`, `FileProviders`, `Hosting` and `Logging`
`.Abstractions`, plus `Options` and `Primitives`; implementations (`Microsoft.Extensions.DependencyInjection`,
`Logging`, `Caching.Memory`) come transitively through EF Core. ASP.NET Core stays out of the core package.

## Commands

SDK is pinned by `global.json` (11.0.100, `rollForward: latestFeature`), which also opts `dotnet test` into
Microsoft.Testing.Platform (required by xunit v3).

```bash
dotnet build -c Release

# main suite (SQLite in-memory)
dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release
dotnet test --project tests/FS.EntityFramework.Library.Tests -- --filter-class "FS.EntityFramework.Library.Tests.SoftDelete.SoftDeleteTests"
dotnet test --project tests/FS.EntityFramework.Library.Tests -- --filter-method "*Restore*"

# coverage + gates, as CI runs them (CI sets TZ=Asia/Kathmandu for this step)
rm -rf TestResults && TZ=Asia/Kathmandu dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release \
  --results-directory $PWD/TestResults -- --coverage --coverage-output-format cobertura \
  --coverage-output coverage.cobertura.xml --coverage-settings $PWD/tests/coverage.runsettings
git fetch origin main   # the diff gate compares with origin/main, as CI does
python3 tests/coverage_report.py TestResults/coverage.cobertura.xml --files --min-line 90 --min-branch 85 \
  --diff-base origin/main --min-diff-line 90
dotnet list package --vulnerable --include-transitive   # CI fails on "has the following vulnerable packages"

# integration suite: PostgreSQL + SQL Server in Docker (Testcontainers)
dotnet test --project tests/FS.EntityFramework.Library.IntegrationTests -c Release
FSEF_SQLSERVER=skip dotnet test --project tests/FS.EntityFramework.Library.IntegrationTests -c Release   # local only

# packaging (all packages)
for project in src/*/*.csproj; do dotnet pack "$project" -c Release -o artifacts; done
```

The SQL Server image is linux/amd64 only. On Apple Silicon it runs under Rosetta or is skipped with a reason;
`FSEF_SQLSERVER=skip` skips it explicitly and is ignored when `CI`/`GITHUB_ACTIONS` is `true`/`1`.

CI (`.github/workflows/build.yml`): restore → build → main suite with coverage (`TZ=Asia/Kathmandu`) → coverage gates
(line ≥ 90%, branch ≥ 85%, on PRs ≥ 90% of changed lines) → vulnerable-package check → pack; the integration suite is
a separate job. `release.yml` publishes on a GitHub release (tag must equal `Version`) via NuGet Trusted Publishing.
Merge into `main` before tagging: README.md and the package release notes link to `blob/main/...`.
Pack validates the public API against `PackageValidationBaselineVersion` (`Directory.Build.props`, the last release
on nuget.org); raise it after each release. An intentional break in a new major needs the baseline removed for that
release.

## Architecture

**`Build()` (`FluentConfiguration/FluentDependencyInjection.cs`).** The fluent builder only records registrations;
`Build()` wires them into the context:
- registers `IDbContextOptionsConfiguration<TContext>` (`FSDbContextOptionsConfiguration`), which EF Core applies to
  the container's `DbContextOptions<TContext>` for `AddDbContext`, `AddDbContextPool` and `AddDbContextFactory`;
- wraps the context registration (implementation-type registrations move to a keyed inner registration) so every
  resolved context records the scope that resolved it (`DbContextScopeTracker`, a `ConditionalWeakTable`, in
  `Infrastructure/DbContextServiceScopes.cs`). Scoped services (user, generators, handlers) are resolved from that
  scope, also for pooled contexts;
- pooling: `FSContextStateResetter` (`IResettableService`) clears the library's per-lease state when a context
  returns to the pool, including pending hard deletes, audit-trail key fix-up and the recorded DI scope;
- `EnsureLibraryOptionsApplied` throws when a context was built from options that did not come from the container
  while audit/soft delete/events/validation/ID generation/outbox/concurrency/multi-tenancy are configured (otherwise the
  library would silently do nothing). When every constructor takes `DbContextOptions` and the options were built by EF Core it reads the
  container's `DbContextOptions<T>` instead (no context initialization), which catches
  `RemoveDbContext<T>(removeConfigurationOnly: true)` after `Build()`.

**Interceptors (`Interceptors/`).** One bridge, `ScopedSaveChangesInterceptor`, is added to the options and calls the
scoped audit, tenant guard, soft delete, domain-event, domain-validation, outbox, aggregate-version, ID-generation and
audit-trail logic,
then the scoped/transient `WithInterceptor<T>()` save interceptors. Order: interceptors from the options action → the
bridge → singleton `WithInterceptor<T>()` interceptors → `ConcurrencyTranslationInterceptor` (`WithOptimisticConcurrency()`) →
interceptors added in `OnConfiguring`. Inside the bridge, async is audit → tenant guard → soft delete → outbox capture
→ events → audit + soft delete again for what the handlers added/changed/removed (`HandlerChangesStep`) → domain validation → outbox write
→ versions → ids → tenant guard → audit trail → app; sync is outbox prepare (serializes only) → the events guard (it
throws for pending events with handlers before anything is modified) → audit → tenant guard → soft delete → domain validation → outbox
write → versions → ids → tenant guard → audit trail → app (no second audit pass: no handlers ran). The tenant guard
(`WithMultiTenancy()`) runs twice so entities added by event handlers are stamped and checked, and before the trail so
a rejected save produces no trail rows. Both audit passes share the save's `SaveStamp` (entered per bridge
`SavingChanges` call, restored after it): the clock is read once; two sets, `Stamped` (audit: stamped or
soft-deleted) and `SoftDeleteDecided` (conversion), so an entity stamped as modified that a handler removes is still
soft-deleted; `SoftDeleteConversion.Apply` converts each entry at most once per save. The members after the write
(`SavedChanges`, `SaveChangesFailed`, `SaveChangesCanceled`, `ThrowingConcurrencyException`) run audit/soft delete
(end hard-delete requests) → audit trail (key fix-up save) → outbox complete → events (post-save handlers, last) →
app. Failed saves: EF Core calls no `SaveChangesFailed` for a concurrency conflict or an exception while saving; the
events interceptor carries the post-save events of a failed save (`PostSaveDomainEvents.Fail`: they follow its
unaccepted changes, taken over by the retry) from `SaveChangesFailed`/`Canceled`/`ThrowingConcurrencyException`, and
the bridge catches exceptions of its own `SavingChanges` (carry + drop the trail state). The trail keeps a stack of
pending states per context (one per save in progress), so a save nested in another's completion keeps the outer one.

**Change history (`Interceptors/AuditTrailInterceptor.cs`, `Audit/`).** Opt-in (`WithAudit().WithChangeHistory()`).
Captures in `SavingChanges` after the other bridge steps (it sees stamps, soft delete/restore, versions, generated
ids); one row per aggregate root, owned entries folded into the root's row (`OwnerIndex`, shared with
`AggregateVersionInterceptor`). The default sink adds `AuditTrailEntry` rows to the same save; `SavedChanges` subtracts
them from the result. Temporary values are `"<generated>"` until `SavedChanges` fills them in and writes those rows
with a second save during which the bridge runs only the trail interceptor (`IsFixing`). Rows it created are marked
(`ConditionalWeakTable`) and dropped if still Added at the next capture. Values go through the value converter into
System.Text.Json, never `ToString()`.

**Multi-tenancy (`WithMultiTenancy()`).** `MultiTenancyOptionsExtension` adds `MultiTenancyConvention` (model
finalizing, context from `ICurrentDbContext`) to every container-configured context: named filter `"FS.Tenant"`
(`TenantQueryFilter.Name`) on `ITenantEntity` roots unless already declared (`ApplyTenantQueryFilters(this)` is
optional), `e.TenantId == TenantFilterValue(ctx)` with the context as a constant that EF Core replaces with the
executing one (one parameter per execution, read through `DbContextServiceScopes.Acquire`; no tenant → a control-char
sentinel that matches nothing), and `TenantId` as concurrency token (disconnected writes to another tenant's row affect
0 rows). The library's filter carries the `FS:TenantFilter` entity annotation and a fixed expression shape
(`HasLibraryFilter`); another filter named `"FS.Tenant"` throws. `TenantModelValidation` (query-compilation interceptor
+ save) refuses models without the library's filter; the same interceptor rejects every `ExecuteUpdate` that writes
`TenantId` (independent of bypass/options: EF Core's compiled-query cache is process-wide). On SQL Server (provider
name) without `NormalizeTenantId` or a `Relational:Collation` on `TenantId`, the convention logs `TenantCollationWarning` (CI collation: case variants read
and write other tenants' rows; pinned in the integration suite). Tenant ids (`IsValidTenantId`): no padding, no
Cc/Cf/Zl/Zp, no unpaired surrogate, optional `NormalizeTenantId`/`ValidateTenantId`. `TenantWriteGuard` (bridge)
stamps Added entities and rejects Added/Modified/Deleted rows whose original or current `TenantId` is not the current
tenant (ordinal); written `TenantId`s must be valid even under `BypassTenantChecks()` (per-context
`ConditionalWeakTable` state, cleared per lease by the wrapper and by `FSContextStateResetter`), which lifts only the
tenant comparisons. `Build()` throws without a tenant source. `AuditTrailEntry` is an
`ITenantEntity`: the trail sets its `TenantId` (entity's, else current) and the convention filters it. EF Core 11 compiled models
reject query filters.

**Transactional outbox (`Outbox/`).** Opt-in `WithOutbox()` + `modelBuilder.ApplyOutbox()` (table name via the
`Relational:TableName`/`Relational:Schema` annotations, no relational reference). `IIntegrationEvent : IDomainEvent`.
`OutboxWriter` (scoped) runs as bridge steps: capture (before the event interceptor, which clears events and may
throw; async adds the rows, sync only serializes so the guard finds nothing changed), write (after it) adds the
prepared rows and those of handler-raised events, complete (`SavedChanges`) removes saved events from their entities.
Written events are remembered per context (CWT: event → row + source entity; reset on pool return); an event whose
row is still tracked is never written twice, one whose row left the tracker is written again, and an unsaved row whose
source entity is Detached is detached at the next save (no phantom message; a Deleted source keeps its row).
Everything is serialized before anything changes. `WithOutbox()` is RUC/RDC-annotated unconditionally (JsonTypeInfo;
reflection resolver unless the options carry one). `DomainEventInterceptor` is unchanged. Type keys only
(`RegisterType<T>(key)`/`IOutboxTypeResolver`). `OccurredAt` is µs-truncated and strictly increasing per
`TimeProvider` (CWT state), so ordering never relies on GUID order (SQL Server). `OutboxProcessor<TContext>`
(singleton, scope per run) claims with a fresh `LockId` concurrency token + `LockedUntil` lease (`ClaimCount++`,
counts towards `MaxAttempts`); completion/failure keep `LockId` (no ABA); failures set `LockedUntil` to the retry time
(`RetryDelay`, clamped to 0..1 day, default on throw); conflicts are skipped (`lease_lost` metric). `RequeueDeadLetteredAsync` (ExecuteUpdate) and
`PurgeProcessedAsync` (ExecuteDelete). At least once; no hosting dependency.

**Soft delete.** The query filter is a named filter `"FS.SoftDelete"` (`SoftDeleteQueryFilter.Name`), applied by
`modelBuilder.ApplySoftDeleteQueryFilters()` or `FSDbContext` + `WithSoftDelete()`. Bypasses (`IncludeDeleted`,
`OnlyDeleted`, `RestoreAsync`, `ApplyIgnoreSoftDeleteFilter`) ignore only that filter; `ApplyIgnoreQueryFilters`
ignores all. The Delete → update conversion (`Interceptors/SoftDeleteConversion.cs`) runs from `AuditInterceptor` and
from `SoftDeleteInterceptor` (`WithSoftDelete()`), so it works with either; `DeletedBy` comes from `IAuditUserAccessor` (registered by audit's `Using…()`). When either is
configured, `FSContextOptionsExtension` replaces EF Core's `IChangeTrackerFactory` (EF1001) so every context instance
starts with `CascadeDeleteTiming`/`DeleteOrphansTiming = OnSaveChanges`. Pooled leases restore EF Core's snapshot
(`Immediate`), so for pooled registrations (detected at `Build()` by the name of EF Core's pool service) the context
registration wrapper and a decorated pooled `IDbContextFactory<T>` set the timing again per lease (`CascadeDeferral`).
The conversion runs in `SavingChanges` before EF Core cascades, then calls `CascadeChanges()` for real deletes; each
entry is converted at most once, and an `ISoftDelete` entry whose principal is really deleted stays Deleted (else the
loop never ends). Nothing below a soft-deleted entity changes. With `Immediate` timing a fallback repairs cascades.
`SoftDeleteCascadeTimingTests` guards the internal EF Core API (constructor canary) and the loop (`Timeout`); if the
internal construction fails at runtime, `FSChangeTrackerFactory` falls back to EF Core's factory (`Immediate`) and warns
once. The EF Core reference is `[11.0.0, 12.0.0)`. Principal keys are compared with `GetKeyValueComparer()`. `Build()`
configures the implementation type's options for `AddDbContext<TContext, TImplementation>()`/`AddDbContextPool<,>()`. `WithInterceptor<T>()` rejects
library types.

**Key generation (`ValueGeneration/`).** `IdGenerationConvention` marks single-column, non-integer `BaseEntity<TKey>`
root keys `ValueGeneratedOnAdd` with `IdGeneratorValueGeneratorFactory` (public, for compiled models) when an
`IIdGenerator<TKey>` is registered; keys are generated on `Add()`. Explicit configuration wins (convention priority).
The save interceptor fills the remaining keys (`ValueGeneratedNever`, `UseInternalServiceProvider`) but never replaces a
temporary value (a store-generated key: integer identity/sequence, same rule as the convention).

**Filtering (`Extensions/FilterExpressionBuilder.cs`, `FilterPathResolver.cs`).** `FilterModel` → expression:
search term OR across mapped string properties (or `FilterOptions.SearchableProperties`), AND filters, AND groups,
then sorts. Comparisons a type cannot order are `false`. Field paths are validated identifiers
resolved against the EF model (mapped members only); invalid fields become `false`/are skipped, never throw. Nested
paths are opt-in (`FilterOptions`, `WithNestedFilterPaths`), limited to reference navigations and `MaxNavigationDepth`.
Values are converted (UTC dates, kind per `FilterOptions.DateTimeKind`, invariant culture) and bound as
**parameters**, never constants. `FilterOptions` registered in DI is a container-wide singleton.

**Specifications.** `DomainSpecification<T>` (criteria, includes incl. filtered/`ThenInclude`, ordering, paging,
tracking, split query, named-filter bypass, `And`/`Or`/`Not`); one evaluator (`Infrastructure/SpecificationQuery.cs`)
serves `DomainRepository` and `BaseRepository` (`GetAsync(ISpecification<T>)`, keyset, streaming), so a specification
means the same through both. `BaseSpecification<T>` for `IRepository.GetAsync`.

**Paging and reads (`Paging/`).** Offset (`GetPaged*`, 0-based; `ApplyPaging` 1-based), single-key cursor
(`GetCursorPagedAsync`), composite keyset (`KeysetPaging`: several keys, mixed directions, primary key appended as
tie-breaker, Base64Url cursor with a checksum that is **not** a signature, values bound as parameters; nullable,
value-converted and shadow keys rejected) and `StreamAsync` (`AsAsyncEnumerable`, measured over the whole
enumeration). `GetByIdAsync` always queries (no `DbSet.Find`: it would return another tenant's tracked row).

**Set-based operations (`Repositories/BaseRepository.Bulk.cs`).** `SoftDeleteWhereAsync`, `RestoreWhereAsync`,
`PurgeDeletedAsync`, `ExecuteDeleteWhereAsync`, `HardDeleteWhereAsync`, `ExecuteUpdateWhereAsync` use
`ExecuteUpdate`/`ExecuteDelete`: no change tracker, save interceptors, events, trail or versions; named query filters
stay (restore/purge bypass only `"FS.SoftDelete"`); stamps from the context's scope (`TimeProvider`,
`IAuditUserAccessor`, `stampAudit`); `Version` incremented for concurrency-token aggregates.

**Domain events.** `DomainEventInterceptor` dispatches in `SavingChanges` (inside the save's transaction, before the
rows are written). `DomainEventDispatchOptions`: handlers of one event one after another by default
(`RunHandlersInParallel` opt-in; scoped handlers share the context, the integration suite pins the collision),
`OnHandlerError` `Isolate` (`fs.efcore.domain_event.handler.errors`) or `Propagate`, optional type-name order,
`[DomainEventHandler(Order)]` groups (ascending, one group after the other, options apply inside a group; Propagate
stops later groups; also post-save; CWT per handler type), `MaxDispatchPasses` (events raised by handlers; a cycle fails the save). Sync `SaveChanges()` throws before anything
changes if a pending event has a handler. `IDomainEventPostSaveHandler<T>` runs after `SavedChanges`
(`Events/PostSaveDomainEvents.cs`, per-context CWT): inside a transaction the save did not start, events are held per
transaction id (EF Core `TransactionId` or ambient `LocalIdentifier`) and run only on that commit (unit of work commit,
or `DispatchPostSaveDomainEventsAsync(transaction)`); never after a rollback; stale groups are discarded with a warning;
failures always isolated.

**Domain validation (`Interceptors/DomainValidationStep.cs`).** Opt-in `WithDomainValidation()`/`AddDomainValidation()`
(marker `DomainValidationEnabled`, read by the bridge per save). Added/Modified entries (owned included), plus the
top owner of changed owned entries (`OwnerIndex`) and the tracked `IAggregateRoot` principals of changed/deleted
non-root entities (FKs with `PrincipalToDependent` only, current + original values, through non-root principals,
visited set); never Deleted, being
soft-deleted in this save (original `IsDeleted` false), `AuditTrailEntry`, `OutboxMessage`; the trail fix-up save runs
only the trail. Validators resolved once per service type per save:
`IValidatableEntity.GetInvariants()` then `IDomainValidator<T>` for the CLR type and its base classes (from the
context's scope; CWT per type), async `ValidateAsync`/sync `Validate`; first entity with broken rules throws
`DomainValidationException` (all rules).

**Metrics (`Diagnostics/FSEntityFrameworkMetrics.cs`).** Meter `FS.EntityFramework.Library`, opt-in via
`WithMetrics()`; durations use `TimeProvider`. Tracing: opt-in `WithTracing()`, static `FSEntityFrameworkTracing.ActivitySource`;
repository operations go through `RepositoryOperationObserver` (metrics + activity, nothing when unobserved).

**Handler registration (`Extensions/DomainEventExtensions.cs`).** Every method skips a handler already registered for
the interface (also decorated: the decorator factory's target is recognized). Open generic handlers over their event
type are registered as open generics, other open shapes skipped; decorators (constructor takes the interface they
implement) are never scanned as handlers. `AddDomainEventHandlersWithDecorator` closes open decorators per event
(constraint violation → undecorated), validates at registration, nests a second decorator; each decorator instance is
bound to its handler type (`DecoratedHandlerTypes`, CWT) so Order/type-name order come from the decorated handler.

**Ownership.** Each context has `IUnitOfWork<TContext>` (`UnitOfWork<TContext>`); the first configured context's is
also the untyped `IUnitOfWork` (same instance) and `DbContext` (`TryAdd`); domain repositories take the context of their
`IUnitOfWork` (`UnitOfWork.Context`), never a separately resolved `DbContext`. `ExecuteInTransactionAsync` runs through
`Database.CreateExecutionStrategy()` (retries clear the tracker first). `UnitOfWork`/`DomainUnitOfWork.Dispose` never dispose the DI-owned context, `IUnitOfWork` or DI-resolved
repositories; an open transaction is rolled back.

## Rules

- **Time comes from `TimeProvider`** (resolved from DI, default `TimeProvider.System`). Never `DateTime.Now/UtcNow`,
  `DateTimeOffset.UtcNow`, `Stopwatch` or real delays in library code.
- **Static caches keyed by `Type` or instances use `ConditionalWeakTable`**, never `ConcurrentDictionary`/strong
  lists (collectible assemblies must unload; contexts must be collectable).
- **Locks are `System.Threading.Lock`**, not `object`.
- **New constructor parameters are optional and trailing**, so existing registrations and subclasses keep compiling.
- **Trim/AOT analyzers run on the packages** (`EnableTrimAnalyzer`/`EnableAotAnalyzer`; not declared trimmable).
  Type parameters that reach EF Core carry `[DynamicallyAccessedMembers]`; code that reflects over user types or builds
  generic code at run time carries `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`, also on interface members and
  overrides (IL2046/IL3051). IL2026/IL3050/IL2091 warnings fail the strict build; suppress only with a justification.
- **Every public/protected member has XML docs**; CS1591 is not suppressed. Locally a missing doc is a warning; CI
  (`TreatWarningsAsErrors` when `GITHUB_ACTIONS=true`) fails on it. Reproduce with
  `GITHUB_ACTIONS=true dotnet build -c Release --no-incremental`.
- **Record behavior or public API changes in `CHANGELOG.md` and `docs/`**; breaking changes also go into
  `docs/migration/upgrading.md`, which holds the version/framework table.

## Tests

Maintainer's rules (verbatim):

> Test süreçlerimiz olabildiğinde hızlı tamamlanmalı. Hiç bir testin süresi iterasyonlarda farklılık göstermemeli. Flaky bir test varsa, Workflow'u yeniden çalıştırıp bu sefer hata almayacağını ummak yerine, tüm süreci durdurup bu testleri analiz edip sorunu düzeltmen gerekiyor. Eğer herhangi bir task içerisinde Fake Delay kullanmaya çalışıyorsa, gerçekten o kadar süre beklemek yerine, toplam süreyi kısaltan bir Fake TimeProvider kullanmalısın

In short: fast and constant-duration tests; a flaky test means stop and fix the root cause, never re-run; no real
waiting, use a fake `TimeProvider`. Every bug fix gets a regression test that fails without the fix.

Main suite (`tests/FS.EntityFramework.Library.Tests`, xunit v3 on MTP, `maxParallelThreads` 0.5x), `Infrastructure/`:
- `TestHost.Build(...)` returns a `TestHarness` over a real container configured through the fluent API: a
  `FakeTimeProvider` starting at 2030-01-02T03:04:05Z, a private SQLite `DataSource=:memory:` connection per test,
  `ValidateScopes`, `AddScoped<DbContext>`, a `CommandCounter`. Nothing is shared between tests.
- `AssemblyWarmUp` (assembly fixture) pushes the main paths through once so JIT/type-loading cost is not charged to the
  first test.
- `LocalTimeZone` (serial collection) runs date tests in `Asia/Kathmandu` (UTC+05:45, no DST; skipped on Windows). CI
  runs the whole suite with `TZ=Asia/Kathmandu` because on a UTC runner local time and UTC are indistinguishable, so a
  local-vs-UTC misread would pass.
- Concurrency is coordinated with deterministic gates (`TaskCompletionSource`), never waits or polling with delays.
- Use `TestContext.Current.CancellationToken`.

Integration suite (`tests/FS.EntityFramework.Library.IntegrationTests`): Testcontainers `postgres:17.6` (fsync off)
and `mcr.microsoft.com/mssql/server:2022-CU21-ubuntu-22.04`; one container per provider per run
(`DatabaseServersFixture`), one database per test class created up front with a warm-up database, emptied per test.
Classes are named `Postgres*`/`SqlServer*` and share scenarios via `ProviderTest`; `IntegrationHost.Start` carries
extra ticks so precision differences are visible. Provider differences are pinned per provider
(see `docs/providers.md`), never papered over.

## Conventions

- Commit messages: gitmoji + conventional type (`🐛 fix(scope): …`, `✨ feat: …`, `✅ test: …`, `📝 docs: …`), body as
  bullets explaining why.
- Add commit trailers when they carry information: `Constraint:`, `Rejected:`, `Confidence:`, `Scope-risk:`,
  `Not-tested:`.
