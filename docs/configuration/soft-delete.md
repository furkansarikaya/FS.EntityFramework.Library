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
the audit user, so it is filled only when audit is configured:

| Configuration | `Remove()` of an `ISoftDelete` entity | `DeletedBy` | Query filter added by the library |
|---|---|---|---|
| `WithSoftDelete()` and `WithAudit()` | soft delete | the audit user | yes (`FSDbContext`) |
| `WithSoftDelete()` only | soft delete | `null` | yes (`FSDbContext`) |
| `WithAudit()` only | soft delete (as in 10.x) | the audit user | no: call `ApplySoftDeleteQueryFilters()` |
| neither | physical delete | — | no |

In every combination that converts deletes, loaded dependents are kept (see below), `HardDeleteAsync` still deletes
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

`FSDbContext` needs the `IServiceProvider` constructor parameter, which `AddDbContextPool` cannot supply; use the
explicit call with pooling. `FSDbContext` also applies `WithDetailedLogging()` in `OnConfiguring`. The alternative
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
- `HardDeleteAsync` without `saveChanges: true` marks a hard delete request on the context. It ends with the next
  **successful** save (a failed or canceled save keeps it, so a retry still hard deletes). It is cleared when a pooled
  context goes back to the pool and whenever the container hands out a context.
- `RestoreAsync(entity)` throws `InvalidOperationException` for entities that are not `ISoftDelete`.

## Dependents of a soft-deleted principal

EF Core cascades `Remove()` to **loaded** dependents immediately. Because the principal row is only flagged, the
library undoes that cascade:

- loaded required dependents that are not `ISoftDelete` stay unchanged (recursively);
- loaded optional dependents keep their foreign key;
- loaded `ISoftDelete` dependents are soft-deleted with the principal (same user and time);
- dependents that are not loaded are untouched (no `DELETE` is issued, so the database does not cascade either).

Hard delete cascades as configured.
