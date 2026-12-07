# FS.EntityFramework.Library

[![NuGet Version](https://img.shields.io/nuget/v/FS.EntityFramework.Library.svg)](https://www.nuget.org/packages/FS.EntityFramework.Library/)
[![NuGet Downloads](https://img.shields.io/nuget/dt/FS.EntityFramework.Library.svg)](https://www.nuget.org/packages/FS.EntityFramework.Library/)
[![Build](https://github.com/furkansarikaya/FS.EntityFramework.Library/actions/workflows/build.yml/badge.svg)](https://github.com/furkansarikaya/FS.EntityFramework.Library/actions/workflows/build.yml)
[![GitHub License](https://img.shields.io/github/license/furkansarikaya/FS.EntityFramework.Library)](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/LICENSE)

A data access layer for EF Core: repositories and unit of work, specifications, dynamic filtering, offset, cursor and
keyset paging, audit columns and change history, soft delete, multi-tenancy, domain events, a transactional outbox, DDD
building blocks, time-ordered ID generation, metrics and tracing, configured with one fluent call. Every feature is
opt-in.

- **.NET 11 and EF Core 11.** Version 11.x targets `net11.0`. For .NET 10 use the 10.x packages; see the
  [version table](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/migration/upgrading.md#version-compatibility).
- **Any EF Core provider.** The core package depends only on `Microsoft.EntityFrameworkCore`. Behavior is verified on
  SQLite, PostgreSQL and SQL Server.
- **Deterministic.** Every timestamp the library produces comes from the `TimeProvider` in your container.

## Packages

| Package | Purpose | Install |
|---|---|---|
| [FS.EntityFramework.Library](https://www.nuget.org/packages/FS.EntityFramework.Library/) | Core: repositories, unit of work, specifications, filtering, paging, audit and change history, soft delete, multi-tenancy, domain events, outbox, GUID v7 generation, metrics and tracing | `dotnet add package FS.EntityFramework.Library` |
| [FS.EntityFramework.Library.AspNetCore](https://www.nuget.org/packages/FS.EntityFramework.Library.AspNetCore/) | `UsingHttpContext()`: audit user from the request's claims; `UsingClaim()`/`UsingHeader()`: current tenant | `dotnet add package FS.EntityFramework.Library.AspNetCore` |
| [FS.EntityFramework.Library.UlidGenerator](https://www.nuget.org/packages/FS.EntityFramework.Library.UlidGenerator/) | ULID keys (`WithUlid()`) | `dotnet add package FS.EntityFramework.Library.UlidGenerator` |

## Quick start

```csharp
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Paging;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore;

public class Product : BaseAuditableEntity<int>, ISoftDelete
{
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplySoftDeleteQueryFilters();    // hide soft-deleted rows
    }
}

// Program.cs
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));   // any provider
builder.Services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingHttpContext()                // CreatedBy/UpdatedBy/DeletedBy from the user's claims
    .WithSoftDelete()
    .Build();

// Anywhere in a request
public sealed class ProductService(IUnitOfWork uow)
{
    public async Task<IPaginate<Product>> SearchAsync(string? term, CancellationToken ct) =>
        await uow.GetRepository<Product, int>().GetPagedWithFilterAsync(
            FilterBuilder<Product>.Create().Search(term).OrderBy(p => p.Name).Build(),
            pageIndex: 0, pageSize: 20, cancellationToken: ct);

    public async Task RemoveAsync(int id, CancellationToken ct)
    {
        await uow.GetRepository<Product, int>().DeleteAsync(id, cancellationToken: ct);   // soft delete
        await uow.SaveChangesAsync(ct);
    }
}
```

The [getting started guide](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/getting-started.md)
walks through this step by step.

## Features

| Feature | Docs |
|---|---|
| Fluent configuration and how `Build()` wires the context (`AddDbContext`, pooling, factories) | [Fluent configuration](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/fluent-configuration.md) |
| Generic and custom repositories, unit of work, transactions, projections, batch reads | [Repositories](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/repositories.md) |
| Dynamic filters and sorts from code or requests, safe for untrusted input | [Filtering](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/filtering.md) |
| Offset, cursor and composite keyset paging, streaming | [Paging](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/paging.md) |
| Specifications with includes, ordering, paging, composition | [Specifications](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/specifications.md) |
| Audit columns from claims, a provider or a static user; change history (audit trail) | [Audit](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/audit.md) |
| Soft delete with a named query filter, restore, hard delete, set-based operations | [Soft delete](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/soft-delete.md) |
| Opt-in tenant query isolation and write checks | [Multi-tenancy](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/multi-tenancy.md) |
| GUID v7, ULID and custom key generators | [ID generation](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/id-generation.md) |
| Domain events dispatched during the save, dispatch options, post-save handlers | [Domain events](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/domain-events.md) |
| Transactional outbox for integration events | [Transactional outbox](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/outbox.md) |
| Aggregate roots, optimistic concurrency, value objects, business rules, domain repositories | [Domain modeling](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/domain-modeling.md) |
| `System.Diagnostics.Metrics` instruments, `ActivitySource` tracing and EF Core logging | [Metrics, tracing and logging](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/configuration/metrics.md) |
| PostgreSQL vs. SQL Server differences (collation, precision, GUID order) | [Database providers](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/providers.md) |
| Testing with `FakeTimeProvider` | [Testing](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/testing.md) |

All documentation: [docs/](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/README.md).

## Upgrading

11.0 is a major release with breaking changes. Read the
[upgrade guide](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/docs/migration/upgrading.md)
and the [changelog](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/CHANGELOG.md).

## Contributing and security

See [CONTRIBUTING.md](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/CONTRIBUTING.md) and
[SECURITY.md](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/SECURITY.md).

## License

[MIT](https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/LICENSE)
