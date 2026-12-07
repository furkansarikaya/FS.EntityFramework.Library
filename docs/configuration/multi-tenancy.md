# Multi-tenancy

Opt-in row-level isolation for entities that implement `ITenantEntity`: every query sees only the current tenant's
rows, and a save cannot write another tenant's rows. One database, one schema, one `TenantId` column per tenant table.

```csharp
using FS.EntityFramework.Library.Common;

public class Invoice : BaseAuditableEntity<int>, ITenantEntity
{
    public string Number { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
}
```

## Configuration

Choose where the current tenant comes from:

```csharp
// your own scoped ITenantProvider (for example filled by middleware)
services.AddFSEntityFramework<AppDbContext>()
    .WithMultiTenancy().UsingTenantProvider<RequestTenant>()          // or WithMultiTenancy<RequestTenant>()
    .Build();

// a resolver, called with the services of the context's scope
services.AddFSEntityFramework<AppDbContext>()
    .WithMultiTenancy(sp => sp.GetRequiredService<ICurrentOrganization>().Id)   // or .WithMultiTenancy().UsingTenantResolver(sp => ...)
    .Build();

// ASP.NET Core (FS.EntityFramework.Library.AspNetCore)
services.AddFSEntityFramework<AppDbContext>()
    .WithMultiTenancy().UsingClaim("tenant_id")                       // or .UsingHeader("X-Tenant"), see below
    .Build();
```

`ITenantProvider` is resolved from the scope that resolved the context, never from the root provider, and read once
per query on a tenant entity and once per save. `context.GetCurrentTenantId()` (namespace
`FS.EntityFramework.Library.Extensions`) returns the tenant the context sees right now, with the same rules (it throws
when `RequireTenant` is on and there is none). An empty or white-space tenant is no tenant; an invalid one (see
[Tenant identifiers](#tenant-identifiers)) is treated as none. `Build()` throws when `WithMultiTenancy()` has no tenant
source.

The query filter and the tenant concurrency token are added **by model convention** to every context whose options
come from the container (`AddDbContext`, `AddDbContextPool`, `AddDbContextFactory`), whatever its base class or
constructor, so they cannot be forgotten. Calling `modelBuilder.ApplyTenantQueryFilters(this)` in `OnModelCreating`
is optional (it adds the same filter earlier, which the convention keeps). Before the first query and save of a model,
the library checks that every tenant root has the filter and throws otherwise (for example for a model passed to
`UseModel()` that was built without multi-tenancy), so a model without it never returns every tenant's rows.

### `TenantOptions`

```csharp
.WithMultiTenancy(o => o.RequireTenant = false).UsingTenantProvider<RequestTenant>()
```

| Option | Default | Effect |
|---|---|---|
| `RequireTenant` | `true` | A query on a tenant entity without a current tenant throws `InvalidOperationException`. When `false`, it returns **no rows** (never every tenant's rows, not even rows whose `TenantId` is `NULL`). |
| `StampOnAdd` | `true` | An added entity with an empty `TenantId` gets the current tenant on save. Without a current tenant the save throws. |
| `BlockCrossTenantWrites` | `true` | The save throws when an added, modified or deleted tenant entity does not belong to the current tenant, or its `TenantId` was changed. |
| `NormalizeTenantId` | `null` | `Func<string, string>` applied to the provider's value before validation, filtering and stamping (for example `id => id.ToLowerInvariant()`). |
| `ValidateTenantId` | `null` | `Func<string, bool>`; `false` makes the identifier invalid. |

Entities that do not implement `ITenantEntity` are never filtered or checked, and need no tenant.

### Tenant identifiers

An identifier is **invalid** when it is empty, has leading or trailing white space, contains control, format
(zero-width, bidirectional override, ...), line or paragraph separator characters or an unpaired surrogate, or when
`ValidateTenantId` rejects it. An invalid identifier is no tenant: with `RequireTenant` queries and saves throw (the
message does not contain the value), otherwise queries match no rows. Padding is rejected because SQL Server ignores
trailing blanks when comparing strings (`'acme '` equals `'acme'`). Anything else (case, Unicode normalization forms,
look-alike letters) is up to the application: restrict the identifiers you issue with `ValidateTenantId`, for example
`o.ValidateTenantId = id => id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')`.

A `TenantId` the application sets explicitly on an entity is **not normalized**: the write checks compare it
ordinally with the (normalized) current tenant, and it must be a valid identifier by the same rules, also under
`BypassTenantChecks()` (see [Writes](#writes)).

The filter and the `TenantId` concurrency token are SQL equality, so they follow the column collation. **SQL Server's
default collation is case-insensitive** (and ignores trailing blanks); PostgreSQL's default collation is
case-sensitive. On SQL Server, without normalization or a binary collation, a request whose tenant is `ACME`:

- **reads** the rows of `acme`;
- **writes** them through a disconnected `Update()`/`Remove()` (or the repository's `UpdateAsync`, `DeleteAsync(entity)`,
  ...) of an entity that claims `TenantId = "ACME"`: the write checks pass (that is the request's own tenant, compared
  ordinally) and `WHERE TenantId = 'ACME'` matches the `acme` row. The integration suite pins this.

Tenants that differ only by case are then not isolated, so on SQL Server one of these is **required**:

- normalize: `o.NormalizeTenantId = id => id.ToLowerInvariant()` (identifiers are then read, filtered and stamped in
  one spelling; existing rows must use it too). `ACME` is then the tenant `acme`, and an entity that claims
  `TenantId = "ACME"` is rejected by the ordinal write check;
- a binary collation for the column:
  `modelBuilder.Entity<Invoice>().Property(i => i.TenantId).UseCollation("Latin1_General_100_BIN2")`.

Identifiers without case (for example GUIDs in one format, enforced with `ValidateTenantId`) avoid the issue too. When
the provider is SQL Server, `NormalizeTenantId` is not set and a tenant root's `TenantId` has no explicit collation,
the library logs a warning (category `FS.EntityFramework.Library.MultiTenancy`) once per model.

**`NormalizeTenantId` must fold everything the column collation treats as equal.** The write checks compare
ordinally, the database compares with the collation; isolation holds only if two identifiers the collation calls equal
always normalize to the same string. `ToLowerInvariant()` covers ASCII case, but not every equality a collation applies:

- **Turkish `İ`/`ı`.** `ToLowerInvariant()` leaves `İ` (U+0130) and `ı` (U+0131) unchanged, while case-insensitive
  collations match them with `i`/`I` (Turkish collations: `İ` = `i`, `I` = `ı`). `"ACMİ"` and `"acmi"` stay two
  spellings that such a column treats as one tenant.
- **Accent-insensitive collations** (SQL Server `_AI`, PostgreSQL nondeterministic ICU collations with a
  `ks-level1` strength) match `é` with `e`; lowercasing does not remove accents.
- **Unicode normalization forms.** `é` can be one code point (NFC) or `e` + U+0301 (NFD). They differ ordinally, while
  linguistic collations treat them as equal. Normalize to NFC as part of the hook:
  `o.NormalizeTenantId = id => id.Normalize(NormalizationForm.FormC).ToLowerInvariant()`.

Safe choices, from strongest:

- a **binary collation** (`Latin1_General_100_BIN2`, `Latin1_General_100_BIN2_UTF8`; on PostgreSQL the deterministic
  default or `"C"`): the database compares code points, like the ordinal write checks, so no two spellings meet;
- **ASCII-only identifiers**, enforced with `ValidateTenantId` (lowercase letters, digits, `-`, as in the example
  above), together with `NormalizeTenantId = id => id.ToLowerInvariant()`: no two distinct valid identifiers are equal
  under any case- or accent-insensitive collation.

## The named filter `"FS.Tenant"`

The filter is the EF Core named query filter `TenantQueryFilter.Name` (`"FS.Tenant"`) on the root type of each
`ITenantEntity` hierarchy (derived types are covered through the root, owned types with their owner):

```sql
WHERE "TenantId" = @tenant      -- conceptually
```

It references the context whose model is built, which EF Core replaces with the context that executes the query, so
the tenant is a **query parameter**, read once per execution: one cached model and one cached query plan serve every
tenant (compiled queries from `EF.CompileQuery` included), the tenant value never appears in the SQL text, and a pooled
context reads the tenant of its current lease. Without a tenant (`RequireTenant` off) the parameter is a sentinel
that contains control characters, which no valid tenant identifier has, so it matches no row (rows whose `TenantId`
is `NULL` included). `FromSql` queries are filtered too (EF Core composes over them).

- It combines with `"FS.SoftDelete"` and your own **named** filters. EF Core 11 does not combine an anonymous filter
  with named ones on one entity type: model building throws for an `ITenantEntity` type with an anonymous filter (name
  it: `HasQueryFilter("MyFilter", e => ...)`).
- It throws for an `ITenantEntity` whose hierarchy root is not an `ITenantEntity`, and for an `ITenantEntity` whose
  `TenantId` is not mapped: such rows could not be isolated.
- The name `"FS.Tenant"` is **reserved**. The library marks its filter (entity type annotation `FS:TenantFilter`) and
  checks its expression; an application filter with that name (`HasQueryFilter("FS.Tenant", ...)`, also one that
  replaces the library's after `ApplyTenantQueryFilters`) would replace the tenant isolation, so model building throws,
  and so does the first query or save with a model supplied through `UseModel()` that has one.
- The comparison follows the column collation (see [Tenant identifiers](#tenant-identifiers) and
  [providers](../providers.md)).

### Reads across tenants

| API | Ignores | Soft delete filter |
|---|---|---|
| `query.IgnoreTenantFilter()` | `"FS.Tenant"` only | stays active |
| `query.IncludeDeleted()` / `OnlyDeleted()`, specification `ApplyIgnoreSoftDeleteFilter()` | `"FS.SoftDelete"` only | — (tenant filter stays active) |
| specification `ApplyIgnoreQueryFilters()`, EF Core `IgnoreQueryFilters()` | **every filter, the tenant filter included** | ignored |

`IgnoreTenantFilter()` works without a current tenant (administrative reads). Treat `ApplyIgnoreQueryFilters()` in
specifications as a cross-tenant read too, and note that it spreads: a specification combined with `And`/`Or`/`Not`
ignores every filter as soon as one of its operands does.

## Writes

The checks run in the library's save interceptor, for `SaveChanges()` and `SaveChangesAsync()`: right after audit
(before soft delete, so a rejected save has no side effects of later steps, such as domain event handlers), and once
more after domain events and ID generation, so entities that event handlers add or change are stamped and checked too.
A rejected save throws `InvalidOperationException` before anything is written; the message names the entity type,
never tenant values or keys.

| Change | Allowed when |
|---|---|
| Added | `TenantId` is the current tenant (stamped first when empty) |
| Modified, Deleted (soft or hard) | both the stored (original) and the current `TenantId` are the current tenant |
| `TenantId` changed | never (moving a row to another tenant), unless bypassed |

These checks see the values the application set. A **disconnected** entity (`Update()`, `Attach()`, `Remove()` of an
instance built by the caller, or the repository's `UpdateAsync`, `BulkUpdate`, `DeleteAsync(entity)`,
`HardDeleteAsync(entity)`, `RestoreAsync(entity)`) may claim the current tenant for another tenant's key. Therefore
`TenantId` is also a **concurrency token** by convention (explicit configuration wins): every `UPDATE` and `DELETE`
of a tenant entity has `WHERE ... AND TenantId = @original`. Such a write affects no row and the save throws
`DbUpdateConcurrencyException` (`ConcurrencyConflictException` for aggregate roots with
`WithOptimisticConcurrency()`); the other tenant's row is unchanged. Soft deletes and restores are updates, so they are
covered too.

For deliberate cross-tenant writes (administration, migrations), open a bypass on the context:

```csharp
using (db.BypassTenantChecks())
{
    var invoice = await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Id == id);
    invoice.TenantId = targetTenant;
    await db.SaveChangesAsync();
}
```

The bypass belongs to that context instance, nests, and only lifts the tenant comparisons: queries stay filtered (use
`IgnoreTenantFilter()`), added entities without a tenant are still stamped when there is a current tenant, and every
written `TenantId` (added entities, changed `TenantId`s) must still be a valid identifier (see
[Tenant identifiers](#tenant-identifiers)): an empty, padded or control-character value, or one `ValidateTenantId`
rejects, throws, so no row is written that no tenant owns or that a lenient collation matches for another spelling. A
pooled context drops it when it returns to the pool, so it never reaches another request.

The checks see the change tracker as the library finds it: once before and once after the domain event handlers (so
entities the handlers add or change are stamped and checked too). What interceptors that run after the library change
is not checked: scoped and transient `WithInterceptor<T>()` interceptors (they run after the library's steps, after
the second check), singleton `WithInterceptor<T>()` interceptors and interceptors added in `OnConfiguring`. Set-based
operations (`ExecuteUpdate`/`ExecuteDelete`) honor the query filter but not the save checks; a set-based update that
writes `TenantId` is always rejected when the query is compiled, under `BypassTenantChecks()` and with
`BlockCrossTenantWrites = false` too (see [set-based repository operations](soft-delete.md#set-based-repository-operations)). Raw SQL commands are
neither filtered nor checked.

## Change history

`AuditTrailEntry` is an `ITenantEntity`. With `WithAudit().WithChangeHistory()` each trail row gets the `TenantId` of
the recorded entity (for entities that are not tenant entities, the current tenant), so the trail is filtered like
any tenant entity: a tenant reads only its own history, and an administrator reads across tenants with
`IgnoreTenantFilter()`. The tenant checks run before the history is captured, so a save they reject records nothing.
A custom `IAuditTrailSink` receives `TenantId` on every entry and must keep tenants apart itself.

## Contexts without a request scope

A context from `AddDbContext` or `AddDbContextPool` reads the provider of the scope that resolved it. A context from
`IDbContextFactory<TContext>` (including `AddPooledDbContextFactory`) has no request scope: the provider is resolved
from a short-lived scope of the application service provider for each query and save. A scoped provider that a
request fills in is then empty, so queries throw (fail-closed). Use a source that does not depend on the request
scope, for example `UsingClaim()`/`UsingHeader()` (they read `IHttpContextAccessor`) or a resolver over an ambient
value.

## ASP.NET Core

`FS.EntityFramework.Library.AspNetCore` adds two sources (both register `IHttpContextAccessor`):

| Source | Tenant | No tenant when |
|---|---|---|
| `UsingClaim(claimType = "tenant_id")` | the claim of the user's authenticated identities (claims of unauthenticated identities are ignored) | no request, unauthenticated user, claim missing or empty, several different values |
| `UsingHeader(headerName = "X-Tenant")` | the request header | no request, header missing or empty, several values |

> **Security:** a header is sent by the client. With `UsingHeader()`, any caller can name any tenant and read and write
> its data. Use it only behind a gateway or proxy that removes the header from incoming requests and sets it itself
> after authenticating the caller. Prefer `UsingClaim()` with a claim issued by your identity provider.

## Compiled models

EF Core 11 does not generate a compiled model (`dotnet ef dbcontext optimize`) for a model with query filters: it
throws "query filters are not supported". This applies to `"FS.Tenant"` (and to `"FS.SoftDelete"`), so contexts with
tenant entities use the runtime model. The filter also references the context instance, which only a runtime model can
carry.

## Modeling rules and limits

- **Every entity that holds tenant data must implement `ITenantEntity`**, including the dependents, join entities and
  lookup rows of an aggregate. An entity without it is neither filtered nor checked: a dependent reached through a
  navigation of a filtered principal is filtered only by that join, and a query on its own `DbSet` returns every
  tenant's rows. Many-to-many join entities and stub entities (attached with a key only) follow the same rule.
- **Change the tenant only between scopes.** Entities that a context already tracks are returned by `Find()`/
  `FindAsync()` without a query, so after the provider's tenant changes inside one scope, a tracked entity of the
  previous tenant is still served from the change tracker. Write checks still apply on save.

## Not covered

- Multiple databases or schemas per tenant (choose the connection string per tenant yourself).
- Tenant keys other than `string`.
- Raw SQL and set-based updates bypass the write checks (see [Writes](#writes)).
