# Changelog

All notable changes to FS.EntityFramework.Library are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); the package major version follows the .NET version it targets.

## [11.0.0] - 2026-12-07

Targets `net11.0` and EF Core 11 only. Projects on .NET 10 keep using the 10.x packages. Every breaking change below
has a step in the [upgrade guide](docs/migration/upgrading.md).

All packages are released together as 11.0.0. Maintainer note: after publishing, deprecate
`FS.EntityFramework.Library.GuidV7` on nuget.org (legacy/other, "merged into FS.EntityFramework.Library 11.0.0") and
publish no further versions of it.

Packages:

| Package | Notes |
|---|---|
| `FS.EntityFramework.Library` | Core. Depends only on `Microsoft.EntityFrameworkCore` 11.0.0 (provider agnostic). |
| `FS.EntityFramework.Library.AspNetCore` | **New.** Hosts `UsingHttpContext()`, moved out of the core package, and the tenant sources `UsingClaim()`/`UsingHeader()`. |
| `FS.EntityFramework.Library.UlidGenerator` | Depends on core 11.0.0 and `Ulid` 1.4.1. |

### Added

- `IUnitOfWork<TContext>` (and `UnitOfWork<TContext>`): `AddFSEntityFramework<TContext>()` registers a unit of work per
  context. The untyped `IUnitOfWork` is the same instance as the one of the first configured context; see
  [multiple contexts](docs/configuration/fluent-configuration.md#multiple-contexts). `AddFSEntityFramework<TContext>()`
  also registers `DbContext` (scoped, the first context; `TryAdd`), which domain repositories resolve.
- `DomainRepository(IUnitOfWork)`: takes the context from the unit of work.
- `IUnitOfWork.ExecuteInTransactionAsync(Func<CancellationToken, Task>, CancellationToken)` and
  `ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>>, CancellationToken)` (any result type): the
  token goes to the operation, `BeginTransactionAsync` and `CommitTransactionAsync`; the rollback after a failure is not
  canceled. Default interface implementations keep custom `IUnitOfWork` implementations compiling.
- Assembly scanning registers open generic handlers (`LoggingHandler<T> : IDomainEventHandler<T>`, also post-save) as
  open generic services, closed by the container per event.
- `FS.EntityFramework.Library.AspNetCore` package with `UsingHttpContext(claimType)` and the tenant sources
  `UsingClaim()`/`UsingHeader()`
  (`FrameworkReference Microsoft.AspNetCore.App`, no package dependencies).
- **Multi-tenancy** (opt-in): `WithMultiTenancy()` with `UsingTenantProvider<T>()`/`UsingTenantResolver(...)` (shortcuts
  `WithMultiTenancy<TTenantProvider>()` and `WithMultiTenancy(sp => ...)`), and `UsingClaim()`/`UsingHeader()` in
  `FS.EntityFramework.Library.AspNetCore`. `ITenantEntity` rows get the named query filter `"FS.Tenant"`
  (`TenantQueryFilter.Name`; `FSDbContext` applies it, other contexts call `modelBuilder.ApplyTenantQueryFilters(this)`),
  a query parameter read once per query from the executing context's scope (pooled leases included). The filter and a
  `TenantId` concurrency token are added by model convention to every context configured through `Build()`, so a
  disconnected `Update()`/`Remove()` claiming another tenant's row affects no row; a model without the filter
  (`UseModel()`) is refused. Without a tenant a query throws (`TenantOptions.RequireTenant`, default) or matches
  nothing; padded identifiers and control, format and separator characters are invalid, `NormalizeTenantId`/
  `ValidateTenantId` are optional hooks. On SQL Server (case-insensitive default collation) `NormalizeTenantId` or a
  binary `TenantId` collation is required, otherwise a case-variant tenant reads and, through a disconnected update,
  writes another tenant's rows; a warning is logged once per model when neither is configured. The filter name
  `"FS.Tenant"` is reserved: an application filter with it throws. On save, added entities without a tenant are
  stamped and writes to another tenant's rows (add, modify, delete, `TenantId` change) throw;
  `context.BypassTenantChecks()` and `query.IgnoreTenantFilter()` are the explicit escapes, and a written `TenantId`
  must be a valid identifier under the bypass too. `AuditTrailEntry` is an `ITenantEntity` (new `TenantId` column): change history rows carry the
  tenant and are filtered by it. A set-based `ExecuteUpdate` that writes `TenantId` (through the
  repository or `ExecuteUpdateAsync` directly) throws when the query is compiled, regardless of `BlockCrossTenantWrites`
  and `BypassTenantChecks()`; move rows with tracked updates inside `BypassTenantChecks()`. See
  [multi-tenancy](docs/configuration/multi-tenancy.md).
- **Transactional outbox** (opt-in): `WithOutbox(o => o.RegisterType<TEvent>("stable.key"))` and
  `modelBuilder.ApplyOutbox(table, schema)`. Events that implement the new `IIntegrationEvent` (an `IDomainEvent`,
  raised with `RaiseDomainEvent`) are serialized (System.Text.Json, stable type keys, never assembly-qualified names)
  into `OutboxMessage` rows in the same `SaveChanges` and transaction as the business data, sync and async; with
  `WithDomainEvents()` their in-process handlers still run, and integration events raised by handlers during the
  dispatch are written in the same save. `OutboxProcessor<TContext>` (singleton) publishes pending messages through
  the application's `IOutboxPublisher`, oldest first, with a provider-agnostic optimistic claim (`LockId` concurrency
  token + `LockedUntil` lease), retries with backoff (`OutboxOptions.RetryDelay`, default `min(2^n s, 5 min)`;
  `LockedUntil` means "not available before"), `MaxAttempts` dead-lettering counting failed publishes and claims
  without a recorded result (`ClaimCount`; unknown type keys and unreadable payloads at once), a `LastError` without
  stack trace cut to 2000 characters, `RequeueDeadLetteredAsync(filter)` (`ExecuteUpdateAsync`) and
  `PurgeProcessedAsync(olderThan)` (`ExecuteDeleteAsync`). Rows are added before the domain event dispatch, so a
  dispatcher that throws cannot lose them; a refused synchronous save adds none; an unsaved row whose entity left
  the change tracker is detached, so no message is saved without its business data. `WithOutbox()` is annotated
  `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]` (unconditionally; with a source-generated `TypeInfoResolver`
  suppress IL2026/IL3050 at the call, see the outbox docs). Delivery is at least once. Metrics `fs.efcore.outbox.messages` and
  `fs.efcore.outbox.publish.duration`, activity `fs.efcore.outbox.publish`. No hosting dependency: schedule the
  processor yourself. See [transactional outbox](docs/configuration/outbox.md).
- **Change history (audit trail).** `WithAudit().WithChangeHistory(options => ...)` records one `AuditTrailEntry` per
  changed aggregate root (added, modified, deleted, soft-deleted, restored) in the same `SaveChanges` (same
  transaction): entity type, key (deterministic JSON, composite keys too), action (`AuditTrailActions`), changes as
  System.Text.Json (modified rows list only changed properties as `{"new","old"}`; owned and complex members as
  `ShippingAddress.City`, owned collection elements as `Stops[3].Minutes`), user, UTC time from `TimeProvider`, GUID
  v7 id and the current `Activity` trace id. Map it with `modelBuilder.ApplyAuditTrail(table, schema)`.
  `AuditTrailOptions` filters root types (`Include`/`Exclude`) and masks values, keys included (`Mask`);
  `[AuditIgnore]` and `.ExcludeFromAuditTrail()` leave properties out; audit stamps and `Version` are listed only with
  `IncludeAuditFieldsInChanges`. `IAuditTrailSink` stores entries elsewhere. Store-generated values are filled in by a
  second save of the trail rows only (see [Audit](docs/configuration/audit.md#change-history)); `SaveChanges` does not
  count trail rows.
- **`IAuditUserAccessor`** (scoped): every `Using…()` audit user source registers one (the last call wins); audit
  stamps, soft delete `DeletedBy` and change history read the user through it. An application registration wins in
  any order, also without `WithAudit()` (then `WithSoftDelete()` fills `DeletedBy` too; see the
  [upgrade guide](docs/migration/upgrading.md#audit-user-and-stamps)).
- `WithOptimisticConcurrency(Action<ConcurrencyOptions>?)` (opt-in): maps `IAggregateRoot.Version` as a concurrency
  token by convention (explicit configuration wins). Every aggregate root a save writes (modified, soft-deleted,
  deleted, or with changed owned entities) gets the version it was loaded with plus one, with the loaded version as the
  check; `AggregateRoot<TKey>` counts unsaved `IncrementVersion()` calls so disconnected updates are not false
  conflicts. Conflicts that involve an aggregate root throw the new `ConcurrencyConflictException`, which derives from
  `DbUpdateConcurrencyException` (not `DomainException`), so existing `catch (DbUpdateConcurrencyException)` blocks
  and `Entries`-based retries keep working; it adds `AggregateType`, `Id` and `ErrorCode` (`CONCURRENCY_CONFLICT`), and
  EF Core's exception is its `InnerException`. `ConcurrencyOptions.IncrementVersionOnModify` and
  `TranslateConcurrencyExceptions` turn the two behaviors off separately. Contexts built from options outside the
  container now also fail at resolution when only `WithOptimisticConcurrency()` is configured.
- **Set-based repository operations.** Added `SoftDeleteWhereAsync`, `RestoreWhereAsync`, `PurgeDeletedAsync`,
  `ExecuteDeleteWhereAsync`, `HardDeleteWhereAsync` and `ExecuteUpdateWhereAsync` (`stampAudit` option; `Version` incremented for concurrency-token aggregates) using EF Core 11 set commands. They preserve named filters
  (bypassing only `"FS.SoftDelete"` for restore/purge), use `TimeProvider`/`IAuditUserAccessor` for stamps, and are
  measured as repository operations. See [soft delete](docs/configuration/soft-delete.md#set-based-repository-operations).
- **Composite keyset paging.** `IRepository.GetKeysetPagedAsync` (predicate, `BaseSpecification<T>` or
  `DomainSpecification<T>`), `GetKeysetPagedWithFilterAsync(FilterModel)` and `IDomainRepository.FindKeysetPagedAsync`
  page by several keys with mixed directions (`keys => keys.Descending(o => o.CreatedAt).Ascending(o => o.Number)`),
  the primary key appended as tie-breaker, forward and backward. Opaque Base64Url cursors carry the key values and a
  checksum (an integrity check, **not** a signature); values are bound as parameters. Nullable keys, value-converted,
  shadow and unsupported types are rejected with the reason. The `FilterModel` overload applies `SortableProperties`,
  `ExcludeFromFiltering()`, `MaxSortItems` and `MaxPageSize` (see [Paging](docs/configuration/paging.md#composite-keyset-paging)).
- **Streaming.** `IRepository.StreamAsync` (predicate, projection, `BaseSpecification<T>`, `DomainSpecification<T>`)
  and `IDomainRepository.StreamAsync(spec)` return `IAsyncEnumerable<T>` over `AsAsyncEnumerable()`; the `stream`
  operation is measured over the whole enumeration (completed, abandoned, canceled or failed).
- `IRepository.GetByIdsAsync`, `MaxByAsync`/`MinByAsync` (null values skipped, as LINQ), `GetAsync(ISpecification<T>)` (everything a
  `DomainSpecification<T>` configures, as `DomainRepository` applies it) and `BulkUpdateAsync`.
- **Domain event dispatch options** (`WithDomainEvents(options => ...)` or `.WithDispatchOptions(...)`):
  `RunHandlersInParallel`, `OnHandlerError` (`Isolate`/`Propagate`), `OrderHandlersByTypeName` and
  `MaxDispatchPasses` (events raised by handlers are dispatched in the same save, up to the limit; a handler cycle
  fails the save). Handlers run one after another by default (see Breaking changes).
- **Post-save domain event handlers.** `IDomainEventPostSaveHandler<TEvent>` (`WithPostSaveHandler<,>()`, assembly
  scanning, `AddDomainEventPostSaveHandler<,>()`) runs after the rows were written, for every event of the save; inside
  a unit of work transaction after `CommitTransactionAsync` (discarded on rollback). Held events belong to their
  transaction and never run after a rollback or on another transaction's commit: for transactions the library did not
  start, `DispatchPostSaveDomainEventsAsync(transaction)` runs them after your commit (a `TransactionScope`'s after it
  completed: `DispatchPostSaveDomainEventsAsync()`); events of a transaction that ended without that call are
  discarded with a warning by the next save. Post-save events follow unaccepted changes, so the execution strategy
  retry pattern (`SaveChangesAsync(false)`, rollback, save again in a new transaction) runs them once, for the
  committed attempt; an event is taken over only while its own entity is still pending (a detached entity drops its
  events), and a synchronous `SaveChanges()` refuses to take them over (`InvalidOperationException`). Savepoint rollbacks are not tracked (documented).
  A failed save (database error, concurrency conflict, which EF Core reports without `SaveChangesFailed`,
  cancellation, an interceptor throwing while saving) follows the same rule: its events run once a retry writes its
  changes, and are dropped silently when the changes are given up. Post-save handlers run last, after the library
  completed the save (change history key fix-up, outbox completion), so one that saves the same context leaves no
  `<generated>` key in the trail. The change history keeps one pending state per save in progress, so a save nested in
  another's completion does not drop the outer one's.
  Failures are isolated. See [Domain events](docs/configuration/domain-events.md#post-save-handlers).
- **Domain validation** (`WithDomainDrivenDesign().WithDomainValidation()` or `services.AddDomainValidation()`; both
  did nothing in 10.x). Every save checks the Added and Modified entities (owned ones included), the owner of every
  changed owned entity and the tracked aggregate root of every added, changed or removed child (through the
  root's navigation to it; references to other aggregates and many-to-many links are not followed), that implement
  `IValidatableEntity` (`GetInvariants()`) or have an `IDomainValidator<TEntity>` registered for their CLR type or a
  base class (resolved from the context's scope; `ValidateAsync` for `SaveChangesAsync()`, `Validate` for
  `SaveChanges()`), and throws `DomainValidationException` (a `BusinessRuleValidationException` with all
  `BrokenRules`, `EntityType`, `EntityKey`) before anything is written. It runs after the domain event handlers, so
  what they added or changed is checked too. Deleted entities, entities the save soft-deletes, the change history and
  outbox rows are not checked. `AddDomainValidatorsFromAssembly(assembly, lifetime)` registers validators by scanning.
  `BusinessRuleValidationException` is no longer sealed. See
  [Domain modeling](docs/domain-modeling.md#domain-validation).
- **Handler order.** `[DomainEventHandler(Order = n)]` is read by the default dispatcher (it was ignored): the handlers
  of an event run in groups of equal `Order`, lowest first, each group after the previous one finished; inside a group
  the dispatch options apply as before. With `OnHandlerError = Propagate` a failing group stops the later ones. Applies
  to post-save handlers too. Without the attribute (or with equal values) nothing changes.
- `DomainEventDispatcher` isolates a handler that cannot be resolved (its constructor or a dependency throws) like a
  handler that throws (`OnHandlerError = Isolate`, the default; `Propagate` fails the save): logged, counted in `fs.efcore.domain_event.handler.errors`, the save goes on; the
  container resolves an event's handlers together, so that event's handlers are skipped for that dispatch.
- `DomainEvent.EventId` and `OccurredOn` have public `init` accessors: System.Text.Json deserialization (reflection
  and source-generated contexts) restores them instead of re-creating them in the constructor. `OccurredOn` set
  through `init` is normalized to UTC; an `EventId` set by the application is kept as is.
- `DomainEvent(DateTime occurredOn)` and `AggregateRoot(DateTimeOffset createdAt)` protected constructors for
  deterministic timestamps; `DomainEvent.EventId` is a GUID v7 whose timestamp is `OccurredOn`.
- `IDomainEventDispatcher.Dispatch(IReadOnlyList<IDomainEvent>)` (default interface member) for the synchronous save
  path; `DomainEventDispatcher` implements it.
- Opt-in tracing: `WithTracing()` and `FSEntityFrameworkTracing.ActivitySource` (`FS.EntityFramework.Library`).
  Activities for repository operations, unit of work saves and transactions, and each domain event dispatch, with
  `Error` status and `error.type` on failures and the soft delete count on the save; none are created while nobody
  listens. See [metrics, tracing and logging](docs/configuration/metrics.md#tracing).
- `FSEntityFrameworkMetrics` creates its meter through a registered `IMeterFactory` (which then owns it).
- **Nested filter and sort paths** (`"Category.Name"`, `FilterBuilder<T>` lambdas such as `p => p.Category.Name`).
  In 10.x a dotted field never resolved: the filter item was `false` and the sort key was skipped. In 11.0 they
  resolve when enabled with `.WithNestedFilterPaths(maxDepth)` or `new FilterOptions { AllowNestedPaths = true }`;
  only EF-mapped reference navigations, owned and complex types are walked, up to `MaxNavigationDepth` (default 2).
  Without the opt-in the behavior is unchanged.
- `FilterOptions` (`Default`, `AllowNestedPaths`, `MaxNavigationDepth`, `SearchableProperties`, `DateTimeKind`),
  `WithNestedFilterPaths(int maxDepth = 2)`, `WithFilterOptions(FilterOptions)`, and overloads
  `ApplyFilter(query, filter, FilterOptions?)`, `ApplySort(query, filter, FilterOptions?)`,
  `FilterExpressionBuilder.BuildFilterExpression<T>(filter, FilterOptions?, IModel?)`.
- `GetCursorPagedAsync` overloads for nullable value-type cursors (`where TCursor : struct`): `afterCursor: null,
  beforeCursor: null` is the first page in either order, with `HasPrevious = false`.
- `ModelConfigurationBuilder.ComplexValueObjectsFromAssembly(assembly)` configures concrete, non-generic `ValueObject`
  types in an assembly as EF Core complex types and maps their get-only auto-properties through the backing field. The
  reflection-based scan is marked `[RequiresUnreferencedCode]`.
- `TimeProvider` everywhere: `AddFSEntityFramework<T>()`, `AddGenericUnitOfWork*` and `AddDomainEvents*` register
  `TimeProvider.System` with `TryAddSingleton`, and audit timestamps, generated GUID v7/ULID timestamps, metric
  durations and `IDomainEventsConfigurationInfo.ConfiguredAt` read the registered `TimeProvider`.
  New `GuidV7Generator(TimeProvider)`, `UlidGenerator(TimeProvider)`; optional `TimeProvider` parameter on
  `AuditInterceptor` and `BaseRepository<TEntity, TKey>`.
- `SoftDeleteQueryFilter.Name` (`"FS.SoftDelete"`).
- `DomainSpecification<T>.ApplyIgnoreSoftDeleteFilter()` and `ISpecification<T>.IgnoreSoftDeleteFilter` (default
  interface member): ignore only the soft delete filter.
- `IAuditConfigurationBuilder.UsingUserProvider(Func<IServiceProvider, string?>)` and
  `AddGenericUnitOfWorkWithAudit<TContext>(services, Func<IServiceProvider, string?>)` overloads without a time function.
- `UnitOfWork` and `DomainUnitOfWork` implement `IAsyncDisposable` (an open transaction is rolled back
  asynchronously when the scope is disposed with `DisposeAsync`).
- `DbContextLoggerOptions.LogToConsole` and the `DbContextLoggingConfiguration(IOptions<DbContextLoggerOptions>, ILoggerFactory?)`
  constructor.
- `IdGeneratorValueGeneratorFactory` (public infrastructure type, hidden from IntelliSense) so EF Core compiled models
  (`dotnet ef dbcontext optimize`) can reference the library's value generator.
- `AuditInterceptor.SavedChanges`/`SavedChangesAsync` overrides (end a hard delete request only after a successful save).
- `IUnitOfWork.BeginTransactionAsync(CancellationToken)`, `CommitTransactionAsync(CancellationToken)` and
  `RollbackTransactionAsync(CancellationToken)` (default interface members that call the overloads without a token;
  `UnitOfWork` implements them and passes the token to EF Core).
- `UnitOfWork(DbContext, IServiceProvider, ILogger<UnitOfWork>? logger = null)`: trailing optional logger for errors
  swallowed during disposal (falls back to the container's `ILogger<UnitOfWork>`, else nothing is logged).
- Support for every context registration style after `Build()`: `AddDbContext`, `AddDbContextPool`,
  `AddDbContextFactory`, `AddPooledDbContextFactory`, any lifetime, under `ValidateScopes` and `ValidateOnBuild`;
  also `AddDbContext<TContext, TImplementation>()` and `AddDbContextPool<TContext, TImplementation>()` (the library
  configures `DbContextOptions<TImplementation>`; several implementation types of one context type throw at `Build()`).

### Changed

- `AddDomainEventHandlersWithDecorator(assembly, decoratorType)` is annotated `[RequiresDynamicCode]` (it closes an
  open generic decorator per event) and creates the decorator with `ActivatorUtilities`, so a decorator may take other
  services besides the inner handler.
- `DomainGuard.Against`, `AggregateRoot.CheckRule`, the protected `DomainSpecification<T>.AddIncludes` helpers and
  `FilterBuilder<T>`/`FilterGroupBuilder<T>` `WhereIn`/`WhereNotIn` gained `params ReadOnlySpan<T>` overloads: a call
  with individual arguments no longer allocates a parameter array. The array overloads stay, so arrays, method groups and
  expression trees keep working. A `null` array now throws `ArgumentNullException` from `DomainGuard.Against`,
  `CheckRule` and `WhereIn`/`WhereNotIn` (it was a `NullReferenceException` for the first two).
- The trimming and AOT analyzers now run on the packages (they are still not marked trimmable or AOT compatible; EF Core
  is not either). Type parameters that reach EF Core carry `[DynamicallyAccessedMembers]` (entity, aggregate, context,
  handler, generator, repository and interceptor types), and the opt-in features that reflect over types or build
  generic code at run time carry `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`: assembly scanning
  (`WithAutoRepositoryDiscovery`, `WithAutoHandlerDiscovery…`, `AddDomainEventHandlersFrom…`, `WithRepositoriesFromAssembly`,
  `ComplexValueObjectsFromAssembly`, `ConfigureUlidEntities`), dynamic filtering (`BuildFilterExpression`, `ApplyFilter`,
  `ApplySort`, `GetPagedWithFilterAsync`), keyset paging (`GetKeysetPaged…Async`, `FindKeysetPagedAsync`),
  `WithChangeHistory()` and the `FSDbContext` constructors (as EF Core's
  `DbContext`).
- Dynamic filter operator aliases resolve directly to `FilterOperator` values through a frozen, case-insensitive map. Invalid operators retain the existing `ArgumentException` behavior.
- Unit of Work repository caches use runtime `Type` keys, and repeated sort/include/string method reflection is resolved once and cached.
- `DomainRepository` and `BaseRepository` share one specification evaluator, so `DomainSpecification<T>` means the same
  through `IRepository.GetAsync`, keyset paging and streaming as through `IDomainRepository`.
- Audit stamps are written through `ICreationAuditableEntity`/`IModificationAuditableEntity` instead of reflection on
  public properties named `CreatedAt`, `UpdatedBy`, …, so entities that implement the interfaces explicitly are stamped
  too; the per-type reflection cache is gone.
- Built on EF Core 11.0.0; the core package references only `Microsoft.EntityFrameworkCore` (version range
  `[11.0.0, 12.0.0)`, because the soft delete cascade deferral uses an internal EF Core API) and stays database-provider
  agnostic. If an EF Core 11.x patch changes that API, the library falls back to EF Core's change tracker (`Immediate`
  timing, repair mode) and logs one warning instead of failing.
- `Build()` no longer creates the context. It registers an `IDbContextOptionsConfiguration<TContext>` that adds one
  library interceptor (once, after interceptors added in the options action and before those added in
  `OnConfiguring`) and the ID-generation convention, and wraps the existing context registration to record the DI scope
  that resolved each context. Scoped services (interceptors, user providers, ID generators) are resolved per call from
  that scope. `Build()` is idempotent.
- Contexts created by `IDbContextFactory<TContext>`, with `new` from container-resolved options, and singleton contexts
  now get audit, domain events and key generation, each call in a short-lived scope of the application provider.
  10.x gave them none of these.
- Filter, LIKE and search values are SQL parameters instead of literals; `in`/`notin` use one collection parameter.
  One query plan serves every value and values no longer appear in SQL text or logs.
- `DateTimeOffset` filter values are normalized to offset 0 (same instant) before binding, because Npgsql writes only
  UTC values to `timestamptz`.
- `IDomainEventsConfigurationInfo` is the only record of the chosen dispatcher; `Complete()` no longer builds a second
  service provider to log it.
- `WithDetailedLogging()` registers `IDbContextLoggingConfiguration` as a singleton (was scoped).
- `FSEntityFrameworkMetrics` meter version is the assembly informational version (was the hard-coded `"10.0.3"`).
- `And`/`Or`/`Not` keep each operand's `AdditionalCriteria` and combine `IgnoreQueryFilters`,
  `IgnoreSoftDeleteFilter`, `AsSplitQuery`, `UseIdentityResolution`, tracking and includes (union) of the operands.
- A hard delete request (`HardDeleteAsync` without `saveChanges`) ends only after a successful save, so a retried
  `SaveChangesAsync` still hard deletes; it is cleared when a pooled context returns to the pool and whenever the
  container hands out a context.
- `IdGeneratorValueGenerator` throws `InvalidOperationException` naming the entity, key type and fix when no
  `IIdGenerator<TKey>` can be resolved (before: a random v4 Guid or the default value).
- Every public and protected member of the packages has XML documentation (the packages ship it for
  IntelliSense); CS1591 is no longer suppressed, so an undocumented public member fails the CI build.
- Static caches keyed by `Type` use `ConditionalWeakTable` (collectible assemblies can unload); `UnitOfWork` uses
  `System.Threading.Lock`.
- `FS.EntityFramework.Library.UlidGenerator` always builds against the core project of the same version
  (Release builds used to pin core 10.0.5 and with it an older EF Core).
- `UnitOfWork.GetRepository<TRepository>()`: the AppDomain-wide repository type scan for the error message runs only in
  DEBUG builds of the library.
- Domain events are dispatched in `SavingChanges`, before the rows are written and inside the current transaction
  (unchanged; now documented). The default dispatcher isolates handler exceptions (counted in
  `fs.efcore.domain_event.handler.errors`), so a failing handler does not prevent the save.
- GUID v7 generation moved into the core package; `GuidV7Generator` takes a `TimeProvider` and an optional monotonic mode
  (`GuidV7Options.Monotonic`, RFC 9562 method 1: random 11-bit seed per millisecond, at least 2048 ids per millisecond,
  then the logical timestamp moves one millisecond ahead without waiting; ordering is per generator instance).
  Default generation is `Guid.CreateVersion7(TimeProvider.GetUtcNow())`.
- GUID v7 and ULID generators are registered as singletons; a scoped `TimeProvider` is unsupported.
- `BaseEntity<TKey>.GetHashCode()` is `HashCode.Combine(GetType(), Id)` and `ValueObject.GetHashCode()` combines the
  components in order with `HashCode` (was a string concatenation and an order-insensitive XOR; a value object
  without components or with a `null` component no longer hashes to 0). Equality is unchanged. Hash values differ
  from 10.x and between processes: do not persist them.
- `BaseEntity<TKey>.DomainEvents` returns one cached read-only view of the entity's event list (was a new wrapper per
  access); the view reflects later `AddDomainEvent`/`RemoveDomainEvent`/`ClearDomainEvents` calls.
- `IdGenerationInterceptor` reads and writes `Id` through the EF Core model and change tracker instead of reflection.
  `Id` counts as unassigned when it is `null`, an empty string, its sentinel (the CLR default unless `HasSentinel` is
  configured; with `HasSentinel` the CLR default is kept as a real value) or a temporary value; an `Id` that is not
  mapped is no longer filled. The per-entity-type lookup is cached by the model's entity type.
- In-memory checks of `And`/`Or`/`Not` specifications compile each operand's `AdditionalCriteria` once (before: once
  per candidate); the compiled delegates are discarded when the criteria change.
- Resolving a context throws `InvalidOperationException` when audit, soft delete, domain events, domain validation, ID
  generation, the outbox, optimistic concurrency or multi-tenancy is configured but the context's options lack the library
  configuration: options built outside the container (see Breaking changes) or, for `AddDbContext`,
  `AddDbContextPool` and `AddDbContextFactory`, a container `DbContextOptions<TContext>` without it, for example after
  `RemoveDbContext<TContext>(removeConfigurationOnly: true)` (EF Core 11) following `Build()`. Before, the features
  silently did not run (with `WithSoftDelete()`, deletes were physical).

### Breaking changes

- **Domain event handlers of one event run one after another by default.** Before (10.x): in parallel. Now:
  `DomainEventDispatchOptions.RunHandlersInParallel` defaults to `false`. Scoped handlers share the scoped `DbContext`
  of the save, and a context is not thread-safe: two handlers querying it at once made EF Core throw "A second operation
  was started on this context instance", and with the default `Isolate` policy that handler's work was silently lost
  (only logged). Migration: nothing for handlers that use the context; set `RunHandlersInParallel = true` only when no
  handler uses the context (see [dispatch options](docs/configuration/domain-events.md#dispatch-options)).
- **With several contexts the first one keeps the untyped registrations.** Before: every
  `AddFSEntityFramework<TContext>()` re-registered `IUnitOfWork`, so the last one won and the unit of work of the first
  context was silently replaced. Now: the first call registers `IUnitOfWork` (and `DbContext`) with `TryAdd`; each
  context gets `IUnitOfWork<TContext>`. Domain repositories and `IDomainUnitOfWork` use the untyped registrations, that
  is the first context. Migration: inject `IUnitOfWork<TContext>` for the other contexts, or configure the default
  context first.
- **`IUnitOfWork.ExecuteInTransactionAsync(Func<Task<TKey>>)` is obsolete** (warning CS0618). Before: no cancellation
  token, result constrained to `IEquatable<TKey>`. Now: use the overloads that take `Func<CancellationToken, ...>` and a
  token. Migration: `ExecuteInTransactionAsync(async () => ...)` becomes `ExecuteInTransactionAsync(async ct => ..., ct)`.
- **Store-generated integer keys are never filled by an `IIdGenerator<TKey>`.** Before: with an `IIdGenerator<int>`/
  `<long>` registered, the save interceptor replaced the temporary value of an identity key with a generated one,
  although the convention and the docs leave integer keys to the database. Now: a temporary (store-generated) key is
  left alone; keys configured `ValueGeneratedNever()` are still filled. Migration: configure `ValueGeneratedNever()` on
  integer keys that should come from your generator.
- **`ExecuteInTransactionAsync` clears the change tracker before a retried attempt.** It now runs through the context's
  execution strategy (see Fixed); with a retrying strategy a transient failure runs the whole operation again after
  `ChangeTracker.Clear()`, so entities tracked before the call are Detached afterwards, and the call throws
  `InvalidOperationException` before anything runs when the context has pending changes (they would be lost silently).
  Migration: with a retrying strategy, save or discard pending changes first and load or create the entities the
  operation changes inside it; make it idempotent (a connection lost during the commit reruns it). With the default
  strategy pending changes are committed as before; a transient provider error may arrive wrapped in EF Core's
  `InvalidOperationException`.
- **`DomainRepository(IUnitOfWork, DbContext)` throws `ArgumentException`** when the context is not the context of the
  library's `UnitOfWork`. Before: the repository read through the given context and wrote through the unit of work, so
  a `DbContext` registration pointing at another context than the untyped `IUnitOfWork` mixed two contexts. Migration:
  use the new `DomainRepository(IUnitOfWork)` constructor (or pass the unit of work's context).
- **Target framework.** Before: `net10.0`, EF Core 10.0.5. Now: `net11.0` only, EF Core 11.0.0. Migration: move the
  project to .NET 11 and EF Core 11 (including your database provider package), or stay on 10.x.
- **`UsingHttpContext()` moved to `FS.EntityFramework.Library.AspNetCore`.** Before: a member of
  `IAuditConfigurationBuilder` in the core package, which referenced `Microsoft.AspNetCore.Http` and
  `Microsoft.AspNetCore.Http.Abstractions` 2.3.9. Now: the extension method
  `AuditConfigurationBuilderExtensions.UsingHttpContext(this IAuditConfigurationBuilder, string claimType = ClaimTypes.NameIdentifier)`
  in the new package, in the same namespace (`FS.EntityFramework.Library.FluentConfiguration`). Migration:
  `dotnet add package FS.EntityFramework.Library.AspNetCore`; `.WithAudit().UsingHttpContext()` compiles unchanged.
  Code that used `IHttpContextAccessor` only because the core package brought ASP.NET Core in must reference it itself.
- **GUID v7 is part of the core package; the `FS.EntityFramework.Library.GuidV7` package is gone.** Before: a separate
  NuGet package with `WithGuidV7()`, `WithGuidV7(Func<DateTimeOffset>)`, `WithGuidV7(Func<IServiceProvider, DateTimeOffset>)`,
  `TimestampedGuidV7Generator`, and in `FS.EntityFramework.Library.UlidGenerator` `WithUlid(Func<DateTimeOffset>)`,
  `WithUlid(Func<IServiceProvider, DateTimeOffset>)` and `TimestampedUlidGenerator` (none of them obsolete in 10.x). Now:
  `WithGuidV7()`, `WithGuidV7(GuidV7Options)`, `ConfigureAsGuidV7` and `GuidV7Generator` ship in core with unchanged
  namespaces; the `Func` overloads and timestamped generators are removed (compile errors, not silent rebinding).
  Migration: `dotnet remove package FS.EntityFramework.Library.GuidV7` (keeping it causes CS0433 duplicate types),
  register a singleton `TimeProvider` and call `WithGuidV7()` / `WithUlid()`. Generators are singletons now (a scoped
  `TimeProvider` is unsupported). New opt-in `WithGuidV7(new GuidV7Options { Monotonic = true })` for strictly
  increasing ids per generator instance.
- **Repository interfaces.** `IRepository<TEntity, TKey>` and `IDomainRepository<TAggregate, TKey>` have new members
  without default implementations: the set-based operations, keyset paging, streaming and batch reads (see Added),
  `BulkUpdateAsync`, and the nullable value-type cursor overloads of `GetCursorPagedAsync`;
  `FindAsync`/`FindAsync<TResult>` (both interfaces) and `IDomainRepository.FindWithSelectorAsync` return
  `IReadOnlyList<T>` instead of `IEnumerable<T>`. Migration: classes deriving from `BaseRepository`/`DomainRepository`
  need nothing; direct implementations add the members and change the return types (see
  [upgrade guide](docs/migration/upgrading.md#repository-interfaces)).
- **Trimming annotations reach your code.** Calling the APIs listed under *Changed* from a project that runs the trim
  or AOT analyzers now reports IL2026/IL3050 (and IL2091 where a generic argument does not carry the annotations of the
  type parameter it is passed to). Mark your own entry points the same way or suppress with a justification; nothing
  changes at run time. Entity, aggregate and context type parameters now carry `[DynamicallyAccessedMembers]`, so a
  generic method of yours that forwards its own type parameter needs the same annotation.
- **Metrics follow the OpenTelemetry conventions.** Before: `repository.operations`, `events.dispatch.duration` (ms),
  attributes `operation`, `error_type`, ... Now: `fs.efcore.*` instruments, durations in seconds (`s`) with advised
  bucket boundaries, annotation units (`{operation}`, ...), attributes `fs.efcore.*` and `error.type` (full exception
  type name; every type attribute holds the full type name). Every `BaseRepository` operation and `DomainRepository`
  specification query is measured (count, duration, errors) under its own name; `query` is gone.
  Migration: update dashboards and alerts with the
  [rename tables](docs/migration/upgrading.md#metrics-instrument-renames).
- **The soft delete query filter is a named filter (`SoftDeleteQueryFilter.Name`, `"FS.SoftDelete"`).** EF Core 11
  rejects an anonymous and a named filter on the same entity type. Before: `HasQueryFilter(e => e.TenantId == ...)` on
  an `ISoftDelete` entity silently replaced the soft delete filter, or was replaced by it. Now: model building throws
  `InvalidOperationException`. Migration: name your filter, `HasQueryFilter("Tenant", e => e.TenantId == ...)`.
- **Soft delete bypasses ignore only the soft delete filter.** Before: `IncludeDeleted()`, `OnlyDeleted()` and
  `BaseRepository.RestoreAsync(id)` called `IgnoreQueryFilters()` and crossed every filter, tenants included. Now they
  ignore only `"FS.SoftDelete"`; other named filters stay active. `ApplyIgnoreQueryFilters()` in a specification still
  ignores every filter. Migration: nothing for single-tenant apps; to stop a specification from crossing tenants, use
  the new `ApplyIgnoreSoftDeleteFilter()`.
- **Synchronous `SaveChanges()` with pending domain events.** Before: the default dispatcher blocked on the async
  handlers (`GetAwaiter().GetResult()`, a deadlock risk). Now: if any pending event has a registered handler,
  `SaveChanges()` throws `InvalidOperationException` before the library's audit, soft delete conversion and ID
  generation (interceptors added in your `AddDbContext` options action have already run); nothing is saved and the
  events stay on their entities. A save whose events have no handler still succeeds. Custom dispatchers that do not implement the
  new `IDomainEventDispatcher.Dispatch` throw for every synchronous save with pending events. Migration: use
  `SaveChangesAsync()`.
- **Unmapped top-level fields are rejected in EF Core queries.** A filter or sort on a property that is not mapped in
  the model (a computed getter, `[NotMapped]`) is `false` / skipped. Before: EF Core threw a translation exception.
  In-memory `IQueryable` without a model still uses public CLR properties.
- **`SearchTerm` searches mapped string properties only.** Before: `Contains` on every public `string` CLR property,
  so one computed or `[NotMapped]` string getter made every search on that entity throw a translation exception, and a
  search reached every string column (password hashes, tokens). Now, for EF Core queries, only string properties
  mapped in the model are searched (no `[NotMapped]`, shadow or navigation members), or exactly the properties listed
  in the new `FilterOptions.SearchableProperties`. Migration: set `SearchableProperties` to keep sensitive columns out
  of searches that untrusted input drives.
- **Ordering comparisons on types without ordering match nothing.** `gt`/`gte`/`lt`/`lte` (and `between`) on a
  `string`, `bool` or a struct without comparison operators returned an exception naming the types; now the item is
  `false`, like an unknown field. Enums are now compared by their underlying value (before: exception).
- **Generated keys are assigned on `Add()`.** Before: `WithGuidV7()`, `WithUlid()` and `WithGenerator<TKey, ...>()`
  filled keys in the save interceptor, and EF Core had already given `Guid` keys a random v4 value on `Add()`, so
  `WithGuidV7()` did nothing unless the key was `ValueGeneratedNever()`. Now a model convention marks the `Id` key of
  root entities with a registered `IIdGenerator<TKey>` as `ValueGeneratedOnAdd` with the library's value generator
  factory, and the generator runs on `Add()`. Consequences: `Update()`/`Attach()` of an entity whose `string`/`Ulid`
  key is still default marks it `Added` (10.x threw); the next `migrations add` writes `.ValueGeneratedOnAdd()` for
  those keys into the model snapshot (no schema change). Integer keys are skipped and stay store-generated. Migration:
  nothing for most apps; review the regenerated snapshot.
- **Contexts created from options built outside the container fail loudly.** With any library feature configured
  (audit, soft delete, domain events, ID generation, outbox, optimistic concurrency, multi-tenancy), resolving a context whose options do not contain the library's interceptor (for example
  `services.AddScoped(_ => new AppDbContext(optionsBuiltByHand))`, or a context configured only in `OnConfiguring`)
  throws `InvalidOperationException` naming the fix. Before: the features silently did not run.
  Migration: build the context from `sp.GetRequiredService<DbContextOptions<AppDbContext>>()` or register it with
  `AddDbContext`/`AddDbContextPool`/`AddDbContextFactory`.
- **`WithDetailedLogging()` no longer writes to the console.** Before: `LogTo(Console.WriteLine, MinimumLevel)`
  always. Now: EF Core logs go to the application's `ILoggerFactory`; console output only with
  `DbContextLoggerOptions.LogToConsole = true`. Migration: set `LogToConsole = true` if you relied on console output.
- **Soft delete defers EF Core cascades to `SaveChanges`; nothing below a soft-deleted entity changes.** Before:
  EF Core's cascade on `Remove()` deleted loaded required dependents and set optional foreign keys to `NULL`, although
  the principal row was only flagged. Now, when soft delete conversion is configured (`WithSoftDelete()` or
  `WithAudit()`), every new context instance starts with `ChangeTracker.CascadeDeleteTiming` and
  `DeleteOrphansTiming` set to `CascadeTiming.OnSaveChanges` (EF Core's default is `Immediate`), and pooled contexts
  get them again on every lease (overriding a value set in the constructor). `Remove()` of an `ISoftDelete` entity then changes only that entity: its loaded dependents
  keep their state and keys until `SaveChanges`, where the entity is turned into an update before EF Core cascades.
  Consequences: loaded dependents, `ISoftDelete` ones included, stay as they are (10.x soft-deleted loaded
  `ISoftDelete` dependents with the principal, through the cascade); explicit changes made in the same save (another `Remove()`, a
  foreign key set to `null`, an edited property) are saved as made; real deletes and orphan removals still cascade at
  save time: orphaned `ISoftDelete` entities are soft-deleted, `ISoftDelete` dependents of a really deleted principal
  are deleted with it. Code that read `EntityState.Deleted` on dependents
  right after `Remove()` sees `Unchanged`/`Modified` now. Hard delete still cascades. A context whose application sets
  `Immediate` timing again (or replaces `IChangeTrackerFactory`) gets a fallback: direct `ISoftDelete` dependents
  are soft-deleted with the principal and other cascaded dependents are restored after the fact (explicit changes to
  them too, since they cannot be told apart from the cascade).
  Migration: delete dependents explicitly where they must go with a soft-deleted principal; call
  `ChangeTracker.CascadeChanges()` if you need EF Core's cascade states before saving.
- **`DateTime` filter values are UTC.** Before: `"...Z"` became a local `DateTime` in the server's time zone and a value
  without a designator was `Unspecified`, so results shifted by the machine offset (PostgreSQL `timestamptz` rejected
  them). Now values are parsed invariantly as UTC (`Kind = Utc`). Npgsql refuses UTC `DateTime` parameters for
  `timestamp without time zone` columns (legacy schemas, `Npgsql.EnableLegacyTimestampBehavior`), which accepted
  10.x's `Unspecified` values without designator. Migration: send UTC instants, or values with an offset; for
  `timestamp without time zone` columns set `FilterOptions.DateTimeKind = DateTimeKind.Unspecified` (new).
- **Transient entities are equal only by reference.** Before: two new entities with the default key were equal (a
  `HashSet` kept one of them) and `null` string keys threw `NullReferenceException` in `Equals`. Now `BaseEntity<TKey>`
  equality returns `false` when either key is `null`/default, unless both are the same instance.
- **`BaseSpecification<T>`: the last of `ApplyOrderBy`/`ApplyOrderByDescending` wins.** Before: when both were called,
  the descending key silently replaced the ascending one at query time. Use `DomainSpecification<T>` for multi-key
  ordering (`AddOrderBy`/`AddOrderByDescending` chain as `ThenBy`).
- **`EnableSplitQuery()` now splits.** Before: the reflection lookup of `AsSplitQuery` always failed, so it was a
  no-op. With a relational provider the query is now split into several SQL commands, and EF Core 11 can throw
  `DbQueryConcurrencyException` when data changes between them; the library does not catch it.
- **Interceptor subclasses.** The library forwards every `ISaveChangesInterceptor` member to the registered
  `AuditInterceptor`, `DomainEventInterceptor` and `IdGenerationInterceptor` (including subclasses). Other interceptor
  interfaces a subclass implements (for example `IDbCommandInterceptor`) are no longer active: register such an
  interceptor yourself with `AddInterceptors`.
- **`UnitOfWork.Dispose()` no longer disposes the `DbContext`.** Before: disposing the unit of work disposed the
  context it wraps, so every other service of the same scope got a disposed context, and a context created from a
  pooled factory went back to the pool while the scope still used it. Now the context belongs to whoever created it
  (the DI scope, a pool lease, or your code). `Dispose()` rolls back and disposes a transaction begun through the unit
  of work that is still open (recorded as a `rollback` transaction metric) and disposes only the repositories the unit
  of work created itself; repositories resolved from DI (`GetRepository<TRepository>()`, a registered
  `IRepository<TEntity, TKey>`) are left to the container, which used to dispose them a second time.
  `DomainUnitOfWork.Dispose()` no longer disposes the injected `IUnitOfWork`. Migration: if you
  create a context with `new` and hand it to `new UnitOfWork(context, sp)`, dispose the context yourself.
- **`IUnitOfWork` and `IDomainUnitOfWork` now extend `IAsyncDisposable`.** Custom implementations must add
  `DisposeAsync()` in addition to `Dispose()`; built-in implementations already supported asynchronous disposal.
- **`WithSoftDelete()` converts deletes without `WithAudit()`.** Before: the delete → soft delete conversion ran only
  in the audit interceptor, so with `WithSoftDelete()` alone `Remove()`/`DeleteAsync()` of an `ISoftDelete` entity
  deleted the row physically. Now `WithSoftDelete()` converts it (`IsDeleted`, `DeletedAt` from `TimeProvider`;
  `DeletedBy` stays `null` unless audit or an application `IAuditUserAccessor` provides the user). Audit only, both, and neither are unchanged. Migration: use
  `HardDeleteAsync` where a physical delete is intended.
- **`WithInterceptor<T>()` attaches the interceptor, and `T` must be an `IInterceptor`.** Before: it only registered
  `T` in DI and the interceptor never ran. Now scoped/transient save changes interceptors run through the library's
  bridge after the library's interceptors, and singletons of any kind are added to the options; a scoped or transient
  `T` that is not only an `ISaveChangesInterceptor` throws `ArgumentException`. A library type (`AuditInterceptor`,
  `SoftDeleteInterceptor`, `DomainEventInterceptor`, `IdGenerationInterceptor` or an internal type) throws
  `ArgumentException` naming `WithAudit()`/`WithSoftDelete()`/`WithDomainEvents()`/`WithIdGeneration()`; earlier
  registrations of `T` (for example your own factory) are kept and only attached, with their lifetime (10.x only
  appended). Migration: register command, connection and transaction
  interceptors with `ServiceLifetime.Singleton`; replace `WithInterceptor<AuditInterceptor>()` and the like with the
  library's methods.
- **Domain event handlers of contexts without a DI scope run, in a separate scope.** Contexts created by
  `IDbContextFactory<T>`, with `new` from container options, or registered as singletons dispatched no events in
  10.x; in 11.0 their handlers run, in a short-lived scope created for the save. A handler there gets its own scoped
  services, including a different `DbContext`: what it adds through an injected context is not saved. Migration:
  review handlers that can run for such contexts (e-mails, outbox rows).
- **`AddDbContextPool` pools.** 10.x's `Build()` replaced the registration with a factory, so every request got a new
  instance. Now instances are reused: state you keep on the context (a tenant id set per request) carries over into
  the next lease. Migration: reset such state on every resolve, or use `AddDbContext`.
- **`Build()` wraps the last registration of `TContext`** (10.x the first) when it is registered more than once.
- **`AuditInterceptor` overrides `SavedChanges`/`SavedChangesAsync`.** A subclass that overrides them must call `base`,
  or a hard delete request stays pending and the next `Remove()` on that context becomes a hard delete.
- **`WithAutoTransactions()`, `WithTransactionTimeout()` and `TransactionOptions` are removed.** They only filled
  `IOptions<TransactionOptions>`, which nothing read. Migration: delete the calls; use `ExecuteInTransactionAsync` /
  `BeginTransactionAsync` (or `Database.BeginTransactionAsync(isolationLevel)`) and the provider's command timeout
  option.
- **Binary compatibility.** Constructors gained trailing optional parameters: `TimeProvider? timeProvider = null`
  (`AuditInterceptor`, `BaseRepository<TEntity, TKey>`), `bool? tracingEnabled = null` (`BaseRepository<TEntity, TKey>`),
  and `FSEntityFrameworkMetrics()` became `FSEntityFrameworkMetrics(IMeterFactory? meterFactory = null)`. Recompile
  against 11.0.0; source is unchanged.

### Deprecated

- `IAuditConfigurationBuilder.UsingUserProvider(getCurrentUser, getCurrentTime)` and
  `AddGenericUnitOfWorkWithAudit<TContext>(services, getCurrentUser, getCurrentTime)`: register a `TimeProvider` instead.
  Calls with one argument bind to the new overloads without a warning.
- `BulkUpdate` is obsolete; use `BulkUpdateAsync` (same tracked update).
- `IUnitOfWork.ExecuteInTransactionAsync(Func<Task<TKey>>)`: use the overloads with a cancellation token.

### Removed

- The `FS.EntityFramework.Library.GuidV7` package (merged into core), `TimestampedGuidV7Generator`,
  `TimestampedUlidGenerator` and the `WithGuidV7(Func...)` / `WithUlid(Func...)` overloads (see Breaking changes).
- The `net10.0` target. 10.x stays available on nuget.org; the `release/10.x` branch receives security fixes only.
- `IAuditConfigurationBuilder.UsingHttpContext(string)` from the core package (now an extension method in
  `FS.EntityFramework.Library.AspNetCore`).
- Package dependencies `Microsoft.AspNetCore.Http` and `Microsoft.AspNetCore.Http.Abstractions`.
- `TransactionOptions`, `TransactionConfigurationExtensions.WithAutoTransactions(isolationLevel)` and
  `WithTransactionTimeout(timeout)`: they never had an effect (see Breaking changes).
- The Information log line "Domain events configured with dispatcher: X" written by `Complete()`; use
  `IDomainEventsConfigurationInfo` at runtime.

### Fixed

Defects present in 10.x, each found by the new test suites (main suite on SQLite, integration suite on PostgreSQL and
SQL Server) and covered by a regression test:

- Entities that domain event handlers added, changed or removed during `SaveChangesAsync()` were not audit-stamped, and
  an `ISoftDelete` entity a handler removed was deleted physically: audit stamping and soft delete conversion ran only
  before the dispatch. They now run again after the handlers, with the save's single timestamp and user (the clock is
  read once per save); entities stamped or soft-deleted before the handlers are not touched again.
- `AddFSEntityFramework<T>().Build()` replaced the context registration with its own factory, which silently turned
  `AddDbContextPool` into an unpooled context.
- With `AddDbContextPool<TContext, TImplementation>()` the library was never applied (soft deletes became physical
  deletes, no audit); `AddDbContext<TContext, TImplementation>()` threw a misleading "options did not come from the
  service container" error.
- `IDbContextFactory<T>`-created and singleton contexts got no audit, no domain events and no library key generation
  (Ulid keys could not be inserted); a singleton context under `ValidateScopes` failed with "Cannot resolve scoped
  service from root provider".
- `WithGuidV7()` had no effect on `Guid` keys unless they were configured `ValueGeneratedNever()` (EF Core assigned a v4
  Guid first); two added entities with default `string`/`Ulid` keys collided in the change tracker.
- `UlidEntityConfigurationExtensions.ConfigureUlidEntities()` could not work: EF Core cannot map `Ulid`, so no key was
  found and model validation failed, and when one was found the converter was passed as a comparer type. It now maps
  every `Ulid`/`Ulid?` property as a 26-character string and configures single-column `Ulid` keys (no extra index).
- `EnableSplitQuery()` was a no-op (see Breaking changes).
- `IncludeDeleted()`, `OnlyDeleted()` and `RestoreAsync(id)` crossed tenant filters (see Breaking changes).
- An anonymous application query filter and the soft delete filter on the same entity silently overwrote each other.
- Soft-deleting an entity also wrote every other pending change of that entity, nulled owned (table-split) values, and
  physically deleted loaded dependents or set their foreign keys to `NULL`.
- `HardDeleteAsync` without `saveChanges`, followed by a failed save, was forgotten; on a pooled context it could leak
  into the next lease and turn an unrelated `Remove()` into a hard delete.
- **Data loss:** a pending hard delete request (`HardDeleteAsync` without `saveChanges`) was one flag per context, so
  every other delete saved with it (`DeleteAsync(b)`, `Remove(b)`) was physical too. The request now covers only the
  requested entity instances and what their delete cascades to; other deletes of the same save are soft deletes
  (also with immediate cascade timing).
- Cursor paging inlined the cursor value as a SQL constant (a new query plan per page, the value in the SQL text and
  logs); it is bound as a parameter, like filter values. The entity overloads no longer compile the cursor selector on
  every call: the cursor values are read by the query, so a cursor over a navigation that is not loaded works.
  `pageSize = int.MaxValue` no longer overflows the look-ahead row. A cursor or projection selector with a nested
  lambda (`c => c.Products.Count(p => p.Id > 0)`) threw `ArgumentException` (every parameter, also the nested
  lambda's, was replaced).
- Paging validated nothing: a zero `size` made `Pages` `int.MaxValue`, negative values reached the database and a
  large index overflowed into a negative offset. `ToPaginate`/`ToPaginateAsync`, `GetPaged*`, `GetCursorPagedAsync`
  and `ApplyPaging` throw `ArgumentOutOfRangeException` before querying. `DomainSpecification.ApplyPagingByIndex`
  overflowed into a negative `Skip` (now `ArgumentOutOfRangeException`, was `ArgumentException` for the other
  checks), `BaseSpecification.ApplyPaging` accepted a negative skip or a take of 0, and `DomainRepository.FindPagedAsync`
  divided by zero for a custom specification with `Take = 0`.
- `DomainUnitOfWork.BeginTransactionAsync`/`CommitTransactionAsync`/`RollbackTransactionAsync` dropped their
  `CancellationToken`.
- `DomainRepository` search inlined the search term as a SQL constant (a new query plan per term, the term in the SQL
  text and logs); it is bound as a parameter, like filter values and cursors.
- `DomainRepository` search: a `SearchProperties` selector with a nested lambda
  (`o => o.Notes.Select(n => n.Text).FirstOrDefault()`) threw `ArgumentException` (the parameter replacer replaced
  every parameter, also the nested lambda's).
- `UnitOfWork.CommitTransactionAsync`: when the rollback after a failed commit failed too, its exception replaced the
  commit's; the rollback failure is logged and the original exception is rethrown.
- `DomainEventDispatcher` wrote handler failures to `Debug.WriteLine` only (invisible in Release builds); they are
  logged as errors through `ILogger<DomainEventDispatcher>`. Handlers are called through a delegate cached per event
  type instead of `MethodInfo.Invoke`, so a synchronous throw is logged as itself, not as a
  `TargetInvocationException`. `UnitOfWork` logs the errors it swallows during disposal through `ILogger` as well.
- The per-context DI scope table locked on the `ConditionalWeakTable` itself (one process-wide lock per context
  resolve); it is lock free now (a slot per context, compare-and-swap on scope end).
- Documentation: `AggregateRoot.Version` mapped by hand advances only when a domain event is raised, so as a
  concurrency token it does not detect concurrent changes that raise no event; `WithOptimisticConcurrency()` changes it
  on every write (docs/domain-modeling.md).
- `DomainUnitOfWork` dispatched each domain event twice when `DomainEventInterceptor` was configured.
- `WithAutoHandlerDiscovery()` and `WithAutoRepositoryDiscovery()` scanned the library assembly instead of the calling
  application assembly.
- `DomainEventsConfigurationBuilder.Complete()` built a second service provider (duplicate singletons) to log one line.
- `BaseRepository`: `disableTracking: false` was ignored by the include and paged queries.
- Cursor paging: string cursors did not work; `beforeCursor` did not return the items right before the cursor;
  `HasNext`/`HasPrevious` were wrong; a value-type `afterCursor` of 0 always won over `beforeCursor`; a descending
  `orderBy` was ignored, so pages skipped or repeated rows.
- `GroupBy` specifications produced an untranslatable `GroupBy().SelectMany()`; they now order by the group key and
  then by the specification's ordering.
- `UnitOfWork.ExecuteInTransactionAsync` reported "No transaction in progress" instead of the real commit failure.
- `DomainRepository` search failed on value-type properties and used culture-sensitive lowercasing (`tr-TR`: "INV" did
  not match "inv").
- `FilterExpressionBuilder` and `ApplySort` never resolved nested paths such as `Category.Name` (always `false`); with
  the opt-in they now translate to joins.
- `DateTimeOffset` filter values were never parsed (every value became `MinValue`); `TimeOnly` values all became
  midnight; `DateTime` values were read as local time.
- The field-name rule was ASCII-only (`Ürün`, `_x` rejected) and accepted `..` or a trailing dot; fields are now
  validated per segment as Unicode identifiers (max 256 characters), case-insensitively, and ambiguous names are rejected.
- `ValueObject.GetHashCode()` threw "Sequence contains no elements" for a value object without components (now 0).
- `FSDbContext` applied the soft delete configuration twice per model build.
- `WithSoftDelete()` without `WithAudit()` physically deleted `ISoftDelete` rows (see Breaking changes).
- `WithInterceptor<T>()` never attached the interceptor to the context (see Breaking changes).
- `And`/`Or` dropped the operands' `AdditionalCriteria`, which silently widened the filter.
- Every `DomainEvent.EventId` timestamp differed from `OccurredOn` by a few ticks.
- `ApplySoftDeleteQueryFilters(null)` threw `NullReferenceException` (now `ArgumentNullException`).
- Cursor paging with a value-type cursor had no first page: `afterCursor: 0` is "after 0", so `HasPrevious` was
  `true` on the first page and a descending first page was empty (use the new nullable overloads).
- A computed or `[NotMapped]` string property made every `SearchTerm` query on the entity throw.
- Search, filters and sorts on a projection built through a constructor (positional records) threw a translation
  exception with type names; constructor-only members are now unknown fields, also after EF Core operators such as
  `AsNoTracking()`/`TagWith()`, and every field of an unrecognised projection (a conditional `Select`) or of an
  unmapped type from another source (`Database.SqlQuery<Dto>()`) is unknown: filters match nothing, sorts are
  ignored (fails closed; see the filtering docs).
- `gt`/`lt` on an enum, string or bool threw an exception naming the types.
- `WithAudit().WithInterceptor<AuditInterceptor>()` replaced the audit registration and broke every save.
- `ApplyFSEntityFrameworkConfigurations()`, `ApplyFSEntityFrameworkLogging()` and `FluentConfigurationApplier` created
  service scopes they never disposed (scoped disposable services leaked); the scopes are disposed after use.
- A singleton `WithInterceptor<T>()` registered for a base context type did not apply to derived contexts (scoped
  ones did).
- Assembly scanning (`WithAutoHandlerDiscovery*`, `WithCustomHandlerDiscovery`, `AddDomainEventHandlersFrom*`,
  `AddDomainEventHandlers`) with an open generic handler in the assembly registered it with an open service type, so
  building the container threw. Open generic handlers whose type parameter is the event are now registered as open
  generics; other open generic shapes are skipped. Decorators (types taking the handler interface they implement) are
  no longer registered as handlers.
- `AddDomainEventHandlersWithDecorator`: an open generic decorator could not be constructed, and a closed decorator was
  applied to the handlers of every event, so those failed to resolve. An open generic decorator is now closed per event
  (events its constraints exclude stay undecorated), a closed one wraps only the interfaces it implements, and an
  unusable decorator throws `ArgumentException` at registration.
- Handlers registered through `AddDomainEventHandlersWithDecorator` lost their `[DomainEventHandler(Order)]` group and
  their `OrderHandlersByTypeName` position: the dispatcher read the decorator's type. It reads the decorated handler's.
- Domain repositories (`AddDomainRepository`, `AddDomainRepositoriesFromAssembly`, `WithDomainDrivenDesign()`) took
  their context from the registered `DbContext` and their unit of work from `IUnitOfWork`, which could be two different
  contexts. They take the context of their unit of work now.
- `IUnitOfWork.ExecuteInTransactionAsync` failed with a retrying execution strategy (`EnableRetryOnFailure()`): "does
  not support user-initiated transactions". It runs through `Database.CreateExecutionStrategy()`; a transient failure
  rolls back and runs the operation again (see Breaking changes).
- A handler registered twice (two modules, or `WithHandler` plus assembly discovery) ran twice per event. Every handler
  registration method skips a handler already registered for the event.
- `WithAttributeBasedDiscovery`/`AddAttributedDomainEventHandlers` ignored `[DomainEventHandler]` post-save handlers.
- `HardDeleteAsync(id)` did nothing for a soft-deleted row (it loaded through the soft delete filter). It now ignores
  only the `"FS.SoftDelete"` filter, like `RestoreAsync(id)`; the tenant filter and other named filters still apply.
- XML docs of `WithSoftDelete()` said `DeletedBy` needs `WithAudit()` and that the library adds the query filter; a
  registered `IAuditUserAccessor` fills `DeletedBy`, and the filter comes from `FSDbContext` or
  `ApplySoftDeleteQueryFilters()`.
- XML docs: `GetPagedAsync` `pageIndex` was documented as one-based; it is, and always was, zero-based.
  `QueryableExtensions.ApplyPaging` is one-based (runtime unchanged in both).

### Security

- **Filter allow-lists and limits for untrusted dynamic filter input** (opt-in): `FilterOptions.FilterableProperties`
  and `SortableProperties`, limits for filter items, sort items, `in` values and page size, and the
  `ExcludeFromFiltering()` model configuration. Excluded properties are omitted from filtering, sorting and search,
  including the default all-fields behavior; a query with a projection (or raw SQL) that touches such a property
  anywhere cannot be filtered, sorted or searched. Defaults preserve the existing behavior (see
  [filtering](docs/configuration/filtering.md)).
- **`SearchTerm` is limited to mapped string properties** (and to `FilterOptions.SearchableProperties` when set; see
  Breaking changes). Before, a search term from a request was matched against every public string property, unmapped
  ones included, which gave a substring oracle over columns such as password hashes or tokens. List the searchable
  properties explicitly for entities with sensitive columns.
- Nested filter paths, new in 11.0, are off by default and limited to mapped reference navigations, so a
  `FilterModel` from a request cannot reach unmapped members or collections. Rejected or unknown fields, and
  comparisons a type does not support, never throw and never return type names.
- **Vulnerable dependency removed.** The core package no longer references `Microsoft.AspNetCore.Http` /
  `Microsoft.AspNetCore.Http.Abstractions` 2.3.9, which pulled in `Microsoft.AspNetCore.WebUtilities` 2.3.0
  (GHSA-6527-9fp8-r4x6). ASP.NET Core support comes from the shared framework through the new AspNetCore package.
- Filter and search values are bound as SQL parameters and no longer appear in SQL text or logs.
- **`UsingHttpContext()` reads the audit user only from authenticated identities.** Before: the claim was taken from
  any identity of `HttpContext.User`, also one without an authentication type, so a claim on an unauthenticated
  identity (for example added by middleware from request data) became `CreatedBy`/`UpdatedBy`/`DeletedBy`. The tenant
  source `UsingClaim()` already refused such identities.

## [10.0.5] - 2026-04-02

### Changed

- Dependency `Microsoft.EntityFrameworkCore` 10.0.3 → 10.0.5; `FS.EntityFramework.Library.GuidV7` and
  `.UlidGenerator` reference core 10.0.5. No source changes since 10.0.3.

## [10.0.4]

No 10.0.4 was built from this repository: the version went from 10.0.3 straight to 10.0.5. The entry exists so the
gap is explained.

## [10.0.3] - 2026-02-12

### Security
- **FilterExpressionBuilder**: Field names are now validated with regex (`^[a-zA-Z][a-zA-Z0-9.]*$`) to prevent property traversal attacks
- **FilterExpressionBuilder**: Unknown properties now return `false` (safe default) instead of `true` (filter bypass)
- **FilterExpressionBuilder**: Invalid operators throw `ArgumentException` instead of silently returning `true`
- **DbContextSoftDeleteExtensions**: `EnableBypassSoftDelete()`, `DisableBypassSoftDelete()`, and `IsBypassSoftDeleteEnabled()` changed from `public` to `internal` to prevent unauthorized soft delete bypass
- **UnitOfWork**: Registered service list in error messages is now only shown in DEBUG builds to prevent information leakage

### Performance
- **UnitOfWork**: Fixed memory leak - removed `CreateScope()` call that was never disposed; uses `serviceProvider.GetService<>()` directly since UnitOfWork is already scoped
- **AuditInterceptor**: PropertyInfo lookups cached in `ConcurrentDictionary<(Type, string), PropertyInfo?>` to avoid repeated reflection per save
- **IdGenerationInterceptor**: `GetBaseEntityType` results cached in `ConcurrentDictionary<Type, Type?>`
- **IdGenerationInterceptor**: `GetProperty("Id")` results cached in `ConcurrentDictionary<Type, PropertyInfo?>`
- **IdGenerationInterceptor**: Optimized default value checks for common types (int, long, Guid, string) to avoid boxing via `Activator.CreateInstance`
- **DomainEventDispatcher**: `DispatchAsync(IEnumerable)` now dispatches events sequentially to preserve ordering (handlers within each event remain parallel)
- **UnitOfWork**: Removed unused `PerformCacheMaintenance()` dead code

### Bug Fixes
- **BaseRepository**: `SingleOrDefaultAsync<TResult>` now correctly calls `SingleOrDefaultAsync` instead of `SingleAsync`, which was throwing when no entity was found despite the "OrDefault" contract
- **BaseRepository**: `BulkDeleteAsync` now uses `typeof(ISoftDelete).IsAssignableFrom(typeof(TEntity))` instead of fragile `GetProperty("IsDeleted")` reflection check
- **IRepository**: Updated `SingleOrDefaultAsync<TResult>` return type to `Task<TResult?>` to match OrDefault semantics
- **UnitOfWork**: Fixed `CommitTransactionAsync` NullReferenceException in finally block after rollback (transaction was already disposed and nulled by `RollbackTransactionAsync`)
- **DomainEventDispatcher**: Async handler exceptions are now caught individually per handler via `WrapHandlerTask`, preventing a single faulted handler from crashing the entire dispatch and losing error context
- **FilterExpressionBuilder**: Operator matching now uses `ToLowerInvariant()` instead of culture-sensitive `ToLower()` for consistent behavior across locales
- **AuditInterceptor**: Soft delete bypass check now runs before materializing change tracker entries to avoid unnecessary work
- **GuidV7 csproj**: Fixed release notes referencing v9.0.7 instead of current version
- **UlidGenerator csproj**: Fixed release notes referencing v9.0.7 instead of current version
- **GuidV7 csproj**: Fixed XML comment referencing .NET 9 instead of .NET 10
- **DomainRepository**: Fixed `ApplyIncludeChain` using element type instead of expression return type for `MakeGenericMethod`, causing `ArgumentException` when `IncludeCollection().ThenInclude()` chains were used (e.g., `IncludeCollection(o => o.Items).ThenInclude(i => i.Product)`)
- **DomainRepository**: Fixed `ApplyThenIncludeChain` using element type instead of expression return type for the third generic argument, causing `ArgumentException` when `ThenIncludeCollection()` chains were used
- **README.md**: Removed undocumented filter operators (`isnull`, `isnotnull`, `isempty`, `isnotempty`) that were never implemented

### Added
- **FilterOperator**: Type-safe enum with 15 operators and full IntelliSense support — eliminates string-based operator errors at compile time
- **FilterBuilder**: Non-generic fluent API for constructing filters (`FilterBuilder.Create().WhereEquals(...).WhereIsNull(...).Build()`)
- **FilterBuilder\<T\>**: Strongly-typed generic fluent builder with lambda-based field selection — compile-time validated field names, IntelliSense for properties, navigation property support (`p => p.Category.Name`)
- **FilterItem constructor**: New `FilterItem(string field, FilterOperator op, string? value)` constructor for type-safe filter creation
- **New filter operators**: `IsNull`, `IsNotNull`, `IsEmpty`, `IsNotEmpty`, `In`, `NotIn` — all fully implemented in FilterExpressionBuilder
- **Operator aliases**: Short aliases for all operators (`eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `sw`, `ew`)
- **WhereIf**: Conditional filter method in FilterBuilder for building dynamic filters from optional parameters
- **WhereBetween / WhereDateRange**: Convenience methods for inclusive range filters (adds `>=` and `<=` in one call)
- **OR / AND Groups**: `OrGroup()` and `AndGroup()` methods for complex logical composition (`WHERE x AND (A OR B)`)
- **FilterGroup / FilterLogic**: New model classes for grouped filter expressions with configurable AND/OR logic
- **Dynamic Sorting**: `SortItem` / `SortDirection` model classes, `OrderBy()` / `OrderByDescending()` methods in FilterBuilder, automatic `ApplySort` from `FilterModel.Sorts` in repository (falls back when no explicit `orderBy` parameter is provided)
- **IFilterScope\<T\>**: Interface for reusable, composable filter scopes — encapsulate common filter combinations (`ActiveProductScope`, `SoftDeleteScope`, etc.) and apply via `FilterBuilder<T>.ApplyScope()`
- **FilterExpressionHelper**: Internal utility for extracting property paths from lambda expressions and culture-safe value conversion
- **FSEntityFrameworkMetrics**: New opt-in OpenTelemetry-compatible metrics system using `System.Diagnostics.Metrics`
  - Repository operation counters, error counters, and duration histograms
  - UnitOfWork save/transaction/cache metrics
  - AuditInterceptor entity counters by state
  - IdGenerationInterceptor generation counters by key type
  - DomainEventDispatcher dispatch counters and duration histograms
- **WithMetrics()**: New fluent configuration extension to enable metrics (default: OFF)
- **DomainEventDispatcher**: Added null checks and try-catch for individual handler invocations

### Changed
- Version bumped to 10.0.3 across all packages
- Extension packages (GuidV7, UlidGenerator) reference FS.EntityFramework.Library 10.0.3

## [10.0.2] - Previous Release

Comprehensive Projection Support & New Features (see package release notes for details).
