# Troubleshooting

## Exceptions the library throws

| Message (start) | When | Fix |
|---|---|---|
| `DbContext of type X is not registered. Register it with AddDbContext<T>() …` | `Build()` found no registration of the context | Register the context before `AddFSEntityFramework<T>().Build()` |
| `The X instance was created with options that did not come from the service container …` | Resolving a context built from hand-made options (or configured only in `OnConfiguring`) while audit, domain events or ID generation is configured | Use `sp.GetRequiredService<DbContextOptions<X>>()`, or `AddDbContext`/`AddDbContextPool`/`AddDbContextFactory`; see [Fluent configuration](configuration/fluent-configuration.md#contexts-must-use-the-containers-options) |
| `Entity type 'X' already has an anonymous query filter …` | Model building: an `ISoftDelete` entity has `HasQueryFilter(e => …)` before the soft delete filter is applied | Name your filter: `HasQueryFilter("Tenant", e => …)` |
| `Both anonymous and named query filters cannot be applied simultaneously` (EF Core) | Same, with your anonymous filter configured after the soft delete filter | Same |
| `Entity type 'X' implements ISoftDelete, but its root entity type 'Y' does not …` | Model building: soft-deletable derived type of a non-soft-deletable root | Implement `ISoftDelete` on the root |
| `Domain event 'X' has an asynchronous handler … Call SaveChangesAsync() instead` | Synchronous `SaveChanges()` with pending events that have handlers | Use `SaveChangesAsync()`; see [Domain events](configuration/domain-events.md#synchronous-savechanges) |
| `X does not support synchronous dispatch of domain events …` | Same, with a custom dispatcher that does not implement `Dispatch` | Use `SaveChangesAsync()` or implement `IDomainEventDispatcher.Dispatch` |
| `Domain event dispatcher has not been configured …` / `Domain events configuration is incomplete …` | `WithDomainEvents()` without `UsingDefaultDispatcher()`/`UsingCustomDispatcher<T>()` | Choose a dispatcher first |
| `FS.EntityFramework.Library could not generate the 'X' key of type 'T' …` | `Add()` of an entity whose key the model generates, without a resolvable `IIdGenerator<T>` | Register the generator in the container the context comes from, or assign the key |
| `Unable to resolve service for type 'Microsoft.EntityFrameworkCore.DbContext'` | Resolving a domain repository without `AddFSEntityFramework<TContext>()` (which registers `DbContext`) | Call `AddFSEntityFramework<AppDbContext>()…Build()`, or `services.AddScoped<DbContext>(sp => sp.GetRequiredService<AppDbContext>())` |
| `Entity X does not implement ISoftDelete interface` | `RestoreAsync` on a non-soft-deletable entity | — |
| `ArgumentException` listing valid operators | A `FilterItem` with an unknown operator | Use a `FilterOperator` or a listed string/alias |
| `DbQueryConcurrencyException` (EF Core) | A split query (`EnableSplitQuery()`) saw data change between its commands | Retry, run inside a transaction, or remove `EnableSplitQuery()` |

## Common surprises

**`InvalidOperationException` after `RemoveDbContext<TContext>(removeConfigurationOnly: true)`.** That EF Core 11
method removes every `IDbContextOptionsConfiguration<TContext>` registration, including the one `Build()` added, so
audit, soft delete conversion, domain events and generated IDs would silently stop. When one of them is configured,
resolving the context from the container throws instead. Call `AddFSEntityFramework<TContext>()…Build()` again after
re-registering the context's options (or remove the whole registration with the default `removeConfigurationOnly:
false` and register and build it again). Contexts created by `IDbContextFactory<TContext>` are not checked.

**Soft-deleted rows are physically deleted.** Neither `WithSoftDelete()` nor `WithAudit()` is configured, so nothing
converts the delete into an update. `ApplySoftDeleteQueryFilters()` alone only hides rows. Configure
`WithSoftDelete()` (and `WithAudit()` if you need `DeletedBy`). See [Soft delete](configuration/soft-delete.md).

**Soft-deleted rows still appear in queries.** The query filter is not applied. Call
`modelBuilder.ApplySoftDeleteQueryFilters()` in `OnModelCreating`, or derive from `FSDbContext` and call
`WithSoftDelete()`. See [Soft delete](configuration/soft-delete.md#applying-the-filter).

**A filter on `"Category.Name"` returns nothing.** Nested paths are opt-in: `WithNestedFilterPaths()`. See
[Filtering](configuration/filtering.md#nested-paths).

**A filter on a field returns nothing and no error.** Unknown, unmapped or invalid fields are `false` by design.
Check the spelling and that the property is mapped in the EF Core model.

**The first page is missing.** `GetPagedAsync` is zero-based; `ApplyPaging` is one-based. See
[Paging](configuration/paging.md#index-bases).

**`CreatedBy` is null.** With `UsingHttpContext()` the user is `null` outside a request or for anonymous users, and the
claim type must match (`"sub"` vs `ClaimTypes.NameIdentifier` depending on JWT claim mapping).

**Audit values are not set.** `WithAudit()` needs a user source (`UsingHttpContext`, `UsingUserProvider`,
`UsingUserContext<T>`, `UsingStaticUser`), and `Build()` must be called after the context is registered.

**Domain event handlers do not run.** Configure a dispatcher and handlers (`WithDomainEvents().UsingDefaultDispatcher()
.WithAutoHandlerDiscovery().Complete()`); handlers in another assembly need `WithAutoHandlerDiscovery(assembly)`.
The default dispatcher isolates handler exceptions: a failing handler is logged as an error (category
`FS.EntityFramework.Library.Events.DomainEventDispatcher`), counted in `fs.efcore.domain_event.handler.errors` and does not surface.
Check your logs, or enable [metrics](configuration/metrics.md) to count them.

**`ORDER BY Id` is not chronological on SQL Server with GUID v7 keys.** That is how `uniqueidentifier` sorts; see
[Database providers](providers.md#guid-ordering).
