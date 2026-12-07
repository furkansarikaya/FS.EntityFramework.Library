# FS.EntityFramework.Library

[![NuGet](https://img.shields.io/nuget/v/FS.EntityFramework.Library.svg)](https://www.nuget.org/packages/FS.EntityFramework.Library/)
[![Downloads](https://img.shields.io/nuget/dt/FS.EntityFramework.Library.svg)](https://www.nuget.org/packages/FS.EntityFramework.Library/)
[![Build](https://github.com/furkansarikaya/FS.EntityFramework.Library/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/furkansarikaya/FS.EntityFramework.Library/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](https://dotnet.microsoft.com/)

The data layer you write for every EF Core project, written once: repositories, specifications, dynamic filtering,
keyset paging, audit history, soft delete, multi-tenancy, domain events and a transactional outbox. Each feature is
switched on in the fluent call and is off until you ask for it.

```bash
dotnet add package FS.EntityFramework.Library
```

## Before and after

Audit columns and soft delete by hand usually end up as an override like this, copied from project to project:

```csharp
public override Task<int> SaveChangesAsync(CancellationToken ct = default)
{
    foreach (var entry in ChangeTracker.Entries<IAuditable>())
    {
        if (entry.State == EntityState.Added) entry.Entity.CreatedAt = DateTime.UtcNow;
        if (entry.State == EntityState.Modified) entry.Entity.UpdatedAt = DateTime.UtcNow;
    }
    foreach (var entry in ChangeTracker.Entries<ISoftDelete>().Where(e => e.State == EntityState.Deleted))
    {
        entry.State = EntityState.Modified;
        entry.Entity.IsDeleted = true;
    }
    return base.SaveChangesAsync(ct);   // plus a HasQueryFilter per entity, the user, cascades, tests for each
}
```

With the library it is a registration, and the context keeps no library code:

```csharp
services.AddFSEntityFramework<ShopContext>()
    .WithAudit().UsingHttpContext()
    .WithSoftDelete()
    .Build();
```

What you get beyond the hand-written version:

- **The features know about each other.** Rows written by a domain event handler are audited, soft-deleted and
  tenant-checked like your own; change history records the final state of the save; outbox messages commit in the
  same transaction as the data.
- **Safe with untrusted input.** Filter and sort fields from a request are checked against the EF model and their
  values bound as SQL parameters; the tenant filter is added by a model convention, so a forgotten `HasQueryFilter`
  cannot return another tenant's rows.
- **Verified on real databases, any provider.** The core package depends on `Microsoft.EntityFrameworkCore` only. An
  integration suite runs on PostgreSQL and SQL Server containers in CI, and every timestamp comes from the
  `TimeProvider` in your container, so tests can use `FakeTimeProvider`.

## Quick start

A complete ASP.NET Core application (`dotnet new web`, then add `FS.EntityFramework.Library`,
`FS.EntityFramework.Library.AspNetCore` and your EF Core provider):

```csharp
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<ShopContext>(o => o.UseSqlite("Data Source=shop.db"));   // any provider
builder.Services.AddFSEntityFramework<ShopContext>()
    .WithAudit().UsingHttpContext()      // CreatedBy/UpdatedBy/DeletedBy from the user's claims
    .WithSoftDelete()                    // Remove() sets IsDeleted instead of deleting the row
    .WithGuidV7()                        // time-ordered Guid keys, assigned on Add()
    .Build();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<ShopContext>().Database.EnsureCreated();   // demo only; use migrations

app.MapPost("/products", async (CreateProduct input, IUnitOfWork uow, CancellationToken ct) =>
{
    var product = new Product { Name = input.Name, Price = input.Price };
    await uow.GetRepository<Product, Guid>().AddAsync(product, saveChanges: true, ct);   // Id, CreatedAt, CreatedBy set
    return Results.Created($"/products/{product.Id}", product);
});

app.MapGet("/products", (string? search, int page, IUnitOfWork uow, CancellationToken ct) =>
    uow.GetRepository<Product, Guid>().GetPagedWithFilterAsync(
        FilterBuilder<Product>.Create().Search(search).OrderBy(p => p.Name).Build(),
        pageIndex: page, pageSize: 20, cancellationToken: ct));          // pageIndex is zero-based

app.MapDelete("/products/{id:guid}", async (Guid id, IUnitOfWork uow, CancellationToken ct) =>
{
    await uow.GetRepository<Product, Guid>().DeleteAsync(id, saveChanges: true, ct);   // a soft delete
    return Results.NoContent();
});

app.Run();

public record CreateProduct(string Name, decimal Price);

public class Product : BaseAuditableEntity<Guid>, ISoftDelete
{
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplySoftDeleteQueryFilters();                      // hide soft-deleted rows
}
```

Next: the [getting started guide](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/getting-started.md).

## Feature tour

### Repositories and unit of work

```csharp
public sealed class ProductService(IUnitOfWork uow)
{
    public Task<IPaginate<ProductRow>> ListAsync(FilterModel filter, int page, CancellationToken ct) =>
        uow.GetRepository<Product, Guid>().GetPagedWithFilterAsync(
            p => new ProductRow(p.Id, p.Name, p.Price),      // projection: only these columns are read
            filter, pageIndex: page, pageSize: 20, cancellationToken: ct);

    public async Task ReplaceAsync(Guid oldId, string name, decimal price, CancellationToken ct)
    {
        var products = uow.GetRepository<Product, Guid>();
        await products.AddAsync(new Product { Name = name, Price = price }, cancellationToken: ct);
        await products.DeleteAsync(oldId, cancellationToken: ct);
        await uow.SaveChangesAsync(ct);   // one save: the new row is stamped, the old one is soft-deleted
    }
}

public record ProductRow(Guid Id, string Name, decimal Price);
```

### Specifications

```csharp
public sealed class OpenOrdersOf : DomainSpecification<Order>
{
    private readonly Guid _customerId;

    public OpenOrdersOf(Guid customerId)
    {
        _customerId = customerId;
        IncludeCollection(o => o.Lines).ThenInclude(l => l.Product);
        AddOrderByDescending(o => o.PlacedAt);
        ApplyPagingByIndex(pageIndex: 0, pageSize: 50);
    }

    public override Expression<Func<Order, bool>> ToExpression() => o => o.CustomerId == _customerId && o.IsOpen;
    public override bool IsSatisfiedBy(Order o) => o.CustomerId == _customerId && o.IsOpen;   // same rule in memory
}

var page = await domainOrders.FindPagedAsync(new OpenOrdersOf(customerId).And(new PlacedAfter(since)));
```

The same specification means the same query through `IDomainRepository` and `IRepository`.

### Dynamic filtering

Build filters in code, or bind a `FilterModel` straight from a request. Unknown, unmapped or excluded fields are
dropped, never turned into SQL.

```csharp
var filter = FilterBuilder<Product>.Create()
    .WhereBetween(p => p.Price, 100m, 999m)
    .WhereIn(p => p.Status, Status.Draft, Status.Live)
    .OrGroup(g => g.WhereGreaterThan(p => p.Price, 1000m).WhereEquals(p => p.IsFeatured, true))
    .OrderByDescending(p => p.CreatedAt)
    .Build();

services.AddFSEntityFramework<ShopContext>()
    .WithFilterOptions(new FilterOptions { SortableProperties = ["Name", "Price", "CreatedAt"] })   // allow-list
    .Build();
```

### Paging: offset, cursor, keyset, streaming

```csharp
// Composite keyset paging: stable under inserts, no OFFSET scans. The cursor carries a checksum that catches
// edited or mismatched cursors; it is not signed, and its values are bound as query parameters.
var first = await products.GetKeysetPagedAsync(20, afterCursor: null, beforeCursor: null,
    keys => keys.Descending(p => p.CreatedAt).Ascending(p => p.Name));
var next  = await products.GetKeysetPagedAsync(20, first.LastCursor, null,
    keys => keys.Descending(p => p.CreatedAt).Ascending(p => p.Name));

// Stream a large result row by row
await foreach (var p in products.StreamAsync(p => p.Price > 0, q => q.OrderBy(p => p.Id), ct))
    await writer.WriteAsync(p);
```

### Audit and change history

```csharp
services.AddFSEntityFramework<ShopContext>()
    .WithAudit()
        .WithChangeHistory(o => o.Mask(p => p.Name == "PasswordHash"))
        .UsingHttpContext()
    .Build();

modelBuilder.ApplyAuditTrail();   // one AuditTrailEntry per changed aggregate: who, when, old and new values as JSON
```

### Soft delete and set-based operations

```csharp
await products.DeleteAsync(product, saveChanges: true, ct);              // IsDeleted, DeletedAt, DeletedBy
var archived = await products.GetQueryable().OnlyDeleted().ToListAsync(ct);
await products.RestoreAsync(product, saveChanges: true, ct);

await products.SoftDeleteWhereAsync(p => p.Discontinued, ct);           // one UPDATE statement
await products.PurgeDeletedAsync(deletedBefore: retentionCutoff, ct);   // physical delete, set-based
```

### Multi-tenancy

```csharp
public class Invoice : BaseEntity<Guid>, ITenantEntity
{
    public string TenantId { get; set; } = string.Empty;   // stamped on insert, checked on every write
}

services.AddFSEntityFramework<ShopContext>()
    .WithMultiTenancy().UsingClaim("tenant_id")             // or UsingHeader(), UsingTenantProvider<T>()
    .Build();
```

Every query on an `ITenantEntity` is filtered to the current tenant, and a save that touches another tenant's row
throws. Cross-tenant work is explicit: `IgnoreTenantFilter()` for reads, `BypassTenantChecks()` for writes.

### Domain events

```csharp
public sealed class OrderPlaced(Guid orderId) : DomainEvent
{
    public Guid OrderId { get; } = orderId;
}

public sealed class ReserveStock(Inventory inventory) : IDomainEventHandler<OrderPlaced>    // inside the save
{
    public Task Handle(OrderPlaced e, CancellationToken ct) => inventory.ReserveAsync(e.OrderId, ct);
}

public sealed class SendConfirmation(IEmailSender email) : IDomainEventPostSaveHandler<OrderPlaced>   // after commit
{
    public Task HandleAfterSave(OrderPlaced e, CancellationToken ct) => email.SendAsync(e.OrderId, ct);
}

services.AddFSEntityFramework<ShopContext>()
    .WithDomainEvents().UsingDefaultDispatcher().WithAutoHandlerDiscovery().Complete()
    .Build();
```

`[DomainEventHandler(Order = n)]` runs the handlers of an event in groups, lowest `Order` first.

### Domain validation

```csharp
public class Order : AggregateRoot<Guid>, IValidatableEntity
{
    public IEnumerable<IBusinessRule> GetInvariants() => [new OrderLineLimitRule(Lines.Count)];
}

public sealed class CreditLimitValidator(ICreditService credit) : IDomainValidator<Order>   // rules that need services
{
    public IEnumerable<IBusinessRule> Validate(Order order) => [new CreditLimitRule(credit.LimitOf(order.CustomerId), order.Total)];
}

services.AddFSEntityFramework<ShopContext>()
    .WithDomainDrivenDesign().WithDomainValidation().Complete()   // every save checks Added/Modified entities
    .Build();
services.AddScoped<IDomainValidator<Order>, CreditLimitValidator>();
// a broken rule fails the save with DomainValidationException (all broken rules); nothing is written
```

The save checks the Added and Modified entities, the owner of every changed owned entity and the tracked aggregate
root of every changed, added or removed child (through the root's navigation, e.g. `Order.Lines`), so
`OrderLineLimitRule` runs when a line is added to an unchanged, tracked order. See
[domain validation](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/domain-modeling.md#domain-validation)
for what is not checked (untracked roots, references to other aggregates).

### Transactional outbox

```csharp
public sealed class OrderShipped(Guid orderId) : DomainEvent, IIntegrationEvent
{
    public Guid OrderId { get; } = orderId;
}

services.AddSingleton<IOutboxPublisher, BrokerPublisher>();          // yours: sends to your broker
services.AddFSEntityFramework<ShopContext>()
    .WithOutbox(o => o.RegisterType<OrderShipped>("orders.shipped.v1"))
    .Build();

modelBuilder.ApplyOutbox();                                           // the OutboxMessages table

// in a hosted service: claims, publishes through your IOutboxPublisher, retries with backoff, dead-letters
await outboxProcessor.ProcessPendingAsync(batchSize: 100, ct);
```

The message row is written in the same transaction as the aggregate that raised the event. Delivery is at least once.

### Optimistic concurrency

```csharp
services.AddFSEntityFramework<ShopContext>()
    .WithOptimisticConcurrency()   // AggregateRoot.Version becomes a concurrency token, bumped once per save
    .Build();

try { await uow.SaveChangesAsync(ct); }
catch (ConcurrencyConflictException conflict) { /* conflict.AggregateType, conflict.Id */ }
```

### ID generation

```csharp
services.AddFSEntityFramework<ShopContext>()
    .WithGuidV7()     // Guid keys, time-ordered (core package)
    .WithUlid()       // Ulid keys (FS.EntityFramework.Library.UlidGenerator)
    .Build();

db.Orders.Add(order);   // order.Id is set here, before SaveChanges
```

### Metrics and tracing

```csharp
services.AddFSEntityFramework<ShopContext>().WithMetrics().WithTracing().Build();

services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter(FSEntityFrameworkMetrics.MeterName))
    .WithTracing(t => t.AddSource(FSEntityFrameworkTracing.ActivitySourceName));
```

Repository operations, saves, domain event dispatch, ID generation and outbox publishing are measured.

### Trimming and AOT analyzers

The trimming and AOT analyzers run on every package. APIs that scan assemblies or build expressions over runtime
types carry `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`, so your build warns at the call site instead of
failing at run time. The packages are not declared trimmable, because EF Core itself is not.

## Limits

- The outbox delivers **at least once**: consumers deduplicate on the message id.
- Set-based operations (`SoftDeleteWhereAsync`, `ExecuteUpdateWhereAsync`, …) are single SQL statements: they skip the
  save interceptors, so no domain events, change history or tenant write checks run for them. Query filters still
  apply, and an update that writes `TenantId` is rejected.
- The packages are not declared trimmable or AOT compatible, because EF Core is not.
- EF Core 11 cannot build a compiled model (`dotnet ef dbcontext optimize`) for a model with query filters, so soft
  delete and multi-tenancy rule compiled models out.

## Packages

| Package | Contents |
|---|---|
| [FS.EntityFramework.Library](https://www.nuget.org/packages/FS.EntityFramework.Library/) | Everything above, GUID v7 included. Depends only on `Microsoft.EntityFrameworkCore`. |
| [FS.EntityFramework.Library.AspNetCore](https://www.nuget.org/packages/FS.EntityFramework.Library.AspNetCore/) | `UsingHttpContext()` for the audit user, `UsingClaim()`/`UsingHeader()` for the tenant. |
| [FS.EntityFramework.Library.UlidGenerator](https://www.nuget.org/packages/FS.EntityFramework.Library.UlidGenerator/) | ULID keys: `WithUlid()`, `ConfigureUlidEntities()`. |

## Supported frameworks

The package major version matches the .NET version it targets.

| FS.EntityFramework.Library | Target framework | EF Core | Branch | Status |
|---|---|---|---|---|
| 11.x | `net11.0` | 11.x | `main` | Active |
| 10.x | `net10.0` | 10.x | `release/10.x` | Security fixes only |
| 9.x | `net9.0` | 9.x | | Not maintained |

11.0 has breaking changes: read the
[upgrade guide](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/migration/upgrading.md)
and the [changelog](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/CHANGELOG.md).

## Documentation

- [Documentation index](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/README.md)
- [Getting started](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/getting-started.md) and [fluent configuration](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/fluent-configuration.md)
- [Repositories and unit of work](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/repositories.md), [specifications](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/specifications.md), [filtering](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/filtering.md), [paging](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/paging.md)
- [Audit and change history](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/audit.md), [soft delete](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/soft-delete.md), [multi-tenancy](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/multi-tenancy.md)
- [Domain events](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/domain-events.md), [transactional outbox](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/outbox.md), [optimistic concurrency](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/concurrency.md), [domain modeling](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/domain-modeling.md)
- [ID generation](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/id-generation.md), [metrics and tracing](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/metrics.md), [trimming and AOT](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/trimming.md)
- [Database providers](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/providers.md), [testing](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/testing.md), [troubleshooting](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/troubleshooting.md)

## Contributing, security, license

Contributions are welcome; see [CONTRIBUTING.md](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/CONTRIBUTING.md).
Report vulnerabilities as described in [SECURITY.md](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/SECURITY.md).
Released under the [MIT license](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/LICENSE).
