# FS.EntityFramework.Library

[![NuGet](https://img.shields.io/nuget/v/FS.EntityFramework.Library.svg)](https://www.nuget.org/packages/FS.EntityFramework.Library/)
[![Downloads](https://img.shields.io/nuget/dt/FS.EntityFramework.Library.svg)](https://www.nuget.org/packages/FS.EntityFramework.Library/)
[![Build](https://github.com/furkansarikaya/FS.EntityFramework.Library/actions/workflows/build.yml/badge.svg)](https://github.com/furkansarikaya/FS.EntityFramework.Library/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](https://dotnet.microsoft.com/)

The data layer you write for every EF Core project, written once: repositories, specifications, dynamic filtering,
keyset paging, audit history, soft delete, multi-tenancy, domain events and a transactional outbox. Each feature is
one line in a fluent call, and none of them is on until you ask for it.

```bash
dotnet add package FS.EntityFramework.Library
```

## Why FS.EntityFramework.Library

- **Your context stays yours.** No base class to inherit, no wrapper `DbContext`. The library plugs into the
  registration you already have (`AddDbContext`, `AddDbContextPool` or `AddDbContextFactory`) through EF Core
  interceptors and conventions.
- **Any database EF Core supports.** The core package depends on `Microsoft.EntityFrameworkCore` and nothing else.
  An integration suite runs against real PostgreSQL and SQL Server containers in CI, and provider differences are
  documented instead of papered over.
- **Safe with untrusted input.** Filter and sort fields from a request are checked against the EF model, values are
  bound as SQL parameters, and keyset cursors are validated. The tenant filter is added by a model convention, so a
  forgotten `HasQueryFilter` cannot leak another tenant's rows.
- **Features that know about each other.** Rows written by a domain event handler are audited, soft-deleted and
  tenant-checked like your own. Change history sees the final state of the save. Outbox messages commit in the same
  transaction as the data.
- **Testable time.** Every timestamp, from `CreatedAt` to outbox retry delays, comes from the `TimeProvider` in your
  container. Swap in `FakeTimeProvider` and your tests stop depending on the clock.
- **Observable.** A `Meter` and an `ActivitySource` named `FS.EntityFramework.Library`, picked up by OpenTelemetry
  with no extra package.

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

app.MapPost("/products", async (Product product, IUnitOfWork uow, CancellationToken ct) =>
{
    await uow.GetRepository<Product, Guid>().AddAsync(product, saveChanges: true, ct);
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
var orders = uow.GetRepository<Order, Guid>();

var order  = await orders.GetByIdAsync(id, cancellationToken: ct);
var recent = await orders.FindAsync(o => o.PlacedAt > since, cancellationToken: ct);
var totals = await orders.FindAsync(o => o.IsOpen, o => new { o.Id, o.Total }, cancellationToken: ct);  // projection

await uow.BeginTransactionAsync(cancellationToken: ct);
await orders.AddAsync(new Order(), cancellationToken: ct);
await uow.SaveChangesAsync(ct);
await uow.CommitTransactionAsync(ct);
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
// Composite keyset paging with an opaque cursor: stable under inserts, no OFFSET scans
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

### Transactional outbox

```csharp
public sealed class OrderShipped(Guid orderId) : DomainEvent, IIntegrationEvent
{
    public Guid OrderId { get; } = orderId;
}

services.AddFSEntityFramework<ShopContext>()
    .WithOutbox(o => o.RegisterType<OrderShipped>("orders.shipped.v1"))
    .Build();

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
