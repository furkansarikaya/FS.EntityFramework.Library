# Soft delete

With soft delete configured, an entity that implements `ISoftDelete` is never physically deleted by `Remove()` or
`repository.DeleteAsync()`. Instead the row is flagged and hidden from queries.

```csharp
using FS.EntityFramework.Library.Common;

public class Invoice : BaseAuditableEntity<int>, ISoftDelete
{
    public string Number { get; set; } = string.Empty;
    public int TenantId { get; set; }

    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}
```

Two parts work together:

| Part | What it does | How to turn it on |
|---|---|---|
| Query filter | Hides rows with `IsDeleted = true` from every query | `modelBuilder.ApplySoftDeleteQueryFilters()`, or `FSDbContext` + `WithSoftDelete()` |
| Delete conversion | Turns a `Deleted` entity into an update of `IsDeleted`, `DeletedAt`, `DeletedBy` | `WithSoftDelete()`, or `WithAudit().Using…()` |

The three columns belong to `ISoftDelete`. `DeletedAt` comes from the registered `TimeProvider` (UTC). `DeletedBy` is
the user of the registered `IAuditUserAccessor` (every audit `Using…()` registers one), so without audit it is filled
only when the application registers an `IAuditUserAccessor` itself:

| Configuration | `Remove()` of an `ISoftDelete` entity | `DeletedBy` | Query filter added by the library |
|---|---|---|---|
| `WithSoftDelete()` and `WithAudit()` | soft delete | the audit user | yes (`FSDbContext`) |
| `WithSoftDelete()` only | soft delete | `null` (or your `IAuditUserAccessor`'s user) | yes (`FSDbContext`) |
| `WithAudit()` only | soft delete (as in 10.x) | the audit user | no: call `ApplySoftDeleteQueryFilters()` |
| neither | physical delete | — | no |

In every combination that converts deletes, nothing below a soft-deleted entity changes (see below), `HardDeleteAsync` still deletes
physically, and the conversion runs once (audit converts first when both are configured). In 10.x the conversion lived
only in the audit interceptor, so `WithSoftDelete()` without `WithAudit()` deleted `ISoftDelete` rows physically.

## Applying the filter

### Explicitly (works with every registration style, including pooling)

```csharp
using FS.EntityFramework.Library.Extensions;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        // ... your configuration, including your own named filters
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}
```

### Through `FSDbContext`

```csharp
public class AppDbContext(DbContextOptions<AppDbContext> options, IServiceProvider services)
    : FSDbContext(options, services);

services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingHttpContext()
    .WithSoftDelete()          // FSDbContext applies the registered soft delete configuration in OnModelCreating
    .Build();
```

With `AddDbContextPool` prefer the explicit `ApplySoftDeleteQueryFilters()` call: a pooled `FSDbContext` keeps the
service provider it was created with for every later lease, and the model is built once anyway. `FSDbContext` also applies `WithDetailedLogging()` in `OnConfiguring`. The alternative
`modelBuilder.ApplyFSEntityFrameworkConfigurations(serviceProvider)` does the same from a plain `DbContext`.

## The named filter `"FS.SoftDelete"`

The filter is an EF Core **named** query filter, `SoftDeleteQueryFilter.Name` (`"FS.SoftDelete"`), applied to the
root type of each hierarchy (derived types are covered through the root; owned types are skipped).

EF Core 11 cannot combine an anonymous filter with a named one on the same entity type, so **name your own filters**:

```csharp
modelBuilder.Entity<Invoice>().HasQueryFilter("Tenant", i => i.TenantId == CurrentTenant);   // ✔ named
modelBuilder.Entity<Invoice>().HasQueryFilter(i => i.TenantId == CurrentTenant);             // ✘ InvalidOperationException
```

An `ISoftDelete` entity whose hierarchy root is not `ISoftDelete` throws as well: implement `ISoftDelete` on the root.

## Querying deleted rows

| API | Ignores | Other named filters (tenants) |
|---|---|---|
| `query.IncludeDeleted()` | `"FS.SoftDelete"` | stay active |
| `query.OnlyDeleted()` | `"FS.SoftDelete"`, then `IsDeleted = true` | stay active |
| specification `ApplyIgnoreSoftDeleteFilter()` | `"FS.SoftDelete"` | stay active |
| `repository.RestoreAsync(id)` (lookup) | `"FS.SoftDelete"` | stay active |
| specification `ApplyIgnoreQueryFilters()` | every filter | ignored |
| EF Core `IgnoreQueryFilters()` | every filter | ignored |
| EF Core `IgnoreQueryFilters([SoftDeleteQueryFilter.Name])` | `"FS.SoftDelete"` | stay active |

```csharp
var all     = await db.Invoices.IncludeDeleted().ToListAsync();   // current tenant, deleted or not
var deleted = await db.Invoices.OnlyDeleted().ToListAsync();      // current tenant, deleted only
```

## Delete, restore, hard delete

```csharp
var invoices = uow.GetRepository<Invoice, int>();

await invoices.DeleteAsync(id, saveChanges: true);        // soft delete: IsDeleted/DeletedAt/DeletedBy
await invoices.RestoreAsync(id, saveChanges: true);       // clears the three columns
await invoices.HardDeleteAsync(id, saveChanges: true);    // DELETE, bypassing the conversion
await invoices.BulkDeleteAsync(i => i.Number.StartsWith("TMP"), saveChanges: true);   // soft for ISoftDelete
```

- A soft delete writes only the three soft delete columns. Other pending changes of the same entity are not written.
- `HardDeleteAsync` without `saveChanges: true` records a hard delete request for **that entity instance** on the
  context. Only it (and what its delete cascades to) is deleted physically; every other delete saved with it is still a
  soft delete. The request ends with the next **successful** save (a failed or canceled save keeps it, so a retry still
  hard deletes). It is cleared when a pooled context goes back to the pool and whenever the container hands out a
  context. A hard delete you back out of before saving (for example by setting the entry back to `Unchanged`) stays
  requested for that same instance until the next successful save: a later `DeleteAsync`/`Remove()` of that instance
  in the same context is a hard delete.
- `RestoreAsync(entity)` throws `InvalidOperationException` for entities that are not `ISoftDelete`.

## Dependents of a soft-deleted principal

By default EF Core cascades `Remove()` to **loaded** dependents immediately. A soft-deleted principal is only flagged,
so a cascade would delete or detach dependents of a row that still exists. When soft delete conversion is configured
(`WithSoftDelete()` or `WithAudit()`), the library therefore sets `ChangeTracker.CascadeDeleteTiming` and
`DeleteOrphansTiming` to `CascadeTiming.OnSaveChanges`: on every new context instance (when its change tracker is
created; an assignment in your constructor runs later and wins), and again on every lease of a pooled context
(`AddDbContextPool`, `AddPooledDbContextFactory`), because EF Core restores the pool's own snapshot (`Immediate`) on
each lease. On pooled contexts this per-lease setting therefore overrides a value set in the constructor; to use
another timing on a pooled context, set it after resolving the context (or after `CreateDbContext()`). At the start
of `SaveChanges` the removed `ISoftDelete` entity becomes an update, before EF Core cascades:

- nothing below a soft-deleted entity changes: loaded required and optional dependents keep their state and keys,
  loaded `ISoftDelete` dependents stay live, at any depth;
- explicit changes made in the same save are kept: a dependent you `Remove()` is deleted, a foreign key you set to
  `null` stays `null`, edited properties are written;
- real deletes and orphan removals (`order.Lines.Remove(line)`) still cascade at save time. An orphaned `ISoftDelete`
  entity (its principal lives on) is soft-deleted. An `ISoftDelete` entity whose principal is really deleted (a
  plain entity you `Remove()`, or a hard delete) is deleted with it: the database would delete it with its principal
  anyway, or its foreign key would reject the principal's delete;
- dependents that are not loaded are untouched (no `DELETE` is issued, so the database does not cascade either).

Right after `Remove(principal)`, `db.Entry(dependent).State` is therefore `Unchanged` (not `Deleted`); call
`ChangeTracker.CascadeChanges()` if you need EF Core's cascade states before saving. To delete soft-deletable
dependents with their principal, remove them explicitly.

The deferral is not in effect when your code sets `CascadeDeleteTiming = CascadeTiming.Immediate` (for that lease,
on pooled contexts), when the context does not get the library's options extension (`UseInternalServiceProvider`),
or when you replace EF Core's `IChangeTrackerFactory` yourself (`ReplaceService<IChangeTrackerFactory, ...>`: your
factory wins, so new instances start with `Immediate`; pooled leases still get the deferral per lease). EF Core has
then already cascaded at `Remove()`, and the library repairs what the cascade did below each soft-deleted entity:

- direct `ISoftDelete` dependents that the cascade deleted are soft-deleted with it (same user and time);
- other deleted dependents are restored to `Unchanged` (pending edits discarded), recursively; `ISoftDelete` entities
  below a restored dependent are restored too (they were reached only through it);
- optional dependents get back the foreign key EF Core set to `null`.

It cannot tell an explicit change to those dependents from the cascade, so such changes are discarded in that mode.

The deferral on new instances uses an internal EF Core API (a replacement `IChangeTrackerFactory`, EF1001), so the
core package accepts EF Core `[11.0.0, 12.0.0)` only. If an EF Core 11.x patch changes that API, contexts do not
fail: the library creates EF Core's own change tracker (`Immediate` timing, so the repair mode above applies; pooled
leases still get the deferral per lease) and logs one warning per process through your `ILoggerFactory` (category
`FS.EntityFramework.Library.SoftDelete`). Update the library when you see it.

Whether an `ISoftDelete` entity's principal is really deleted is decided by comparing key values with each key
property's EF Core key comparer (full `DateTime` precision, value converters and composite keys included).

Hard delete cascades as configured.

## Required relationships to soft-deleted principals

A query that navigates a required relationship (`Include(line => line.Order)`, `line.Order.Number`) is translated with
an `INNER JOIN`. The soft delete filter applies to the joined principal, so dependents of a soft-deleted principal
disappear from the results. EF Core 11's `IsConstrained(false)` makes queries treat the relationship as optional
(`LEFT JOIN`, the principal is `null`) while the foreign key stays non-nullable:

```csharp
modelBuilder.Entity<OrderLine>()
    .HasOne(line => line.Order)
    .WithMany(order => order.Lines)
    .HasForeignKey(line => line.OrderId)
    .IsRequired()
    .IsConstrained(false);
```

`IsConstrained(false)` also means no database foreign key constraint is created, so referential integrity (and
`ON DELETE CASCADE` for hard deletes) is up to your code. Change tracking, and with it the soft delete cascade handling
above, is not affected.
