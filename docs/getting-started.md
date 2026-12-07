# Getting started

This page builds a small ASP.NET Core API with an auditable, soft-deletable entity, a repository and a paged query.
It takes a few minutes.

## Requirements

- .NET 11 SDK; the project targets `net11.0`.
- EF Core 11 and the provider package for your database (`Npgsql.EntityFrameworkCore.PostgreSQL`,
  `Microsoft.EntityFrameworkCore.SqlServer`, `Microsoft.EntityFrameworkCore.Sqlite`, …). The library itself references
  only `Microsoft.EntityFrameworkCore` and works with any provider; see [Database providers](providers.md).

## 1. Install

```bash
dotnet new web -n Shop && cd Shop
dotnet add package FS.EntityFramework.Library
dotnet add package FS.EntityFramework.Library.AspNetCore     # UsingHttpContext() for the audit user
dotnet add package Npgsql.EntityFrameworkCore.PostgreSQL     # or your provider
```

| Package | Add it when |
|---|---|
| `FS.EntityFramework.Library` | Always: repositories, unit of work, specifications, filtering, paging, audit, soft delete, domain events, metrics |
| `FS.EntityFramework.Library.AspNetCore` | The audit user comes from `HttpContext.User` (`UsingHttpContext()`) |
| `FS.EntityFramework.Library.GuidV7` | `Guid` keys should be time-ordered GUID v7 (`WithGuidV7()`) |
| `FS.EntityFramework.Library.UlidGenerator` | Keys are ULIDs (`WithUlid()`, `ConfigureUlidEntities()`) |

## 2. Define an entity

```csharp
using FS.EntityFramework.Library.Common;

public class Product : BaseAuditableEntity<int>, ISoftDelete
{
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }

    // ISoftDelete
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}
```

`BaseAuditableEntity<TKey>` gives the entity an `Id`, domain event support and the audit columns `CreatedAt`,
`CreatedBy`, `UpdatedAt`, `UpdatedBy`. `ISoftDelete` makes `Remove()` a soft delete once `WithSoftDelete()` or `WithAudit()` is configured (step 4). See
[Domain modeling](domain-modeling.md) for the other base types.

## 3. Define the context

```csharp
using FS.EntityFramework.Library.Extensions;
using Microsoft.EntityFrameworkCore;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Product>().Property(p => p.Price).HasPrecision(18, 2);

        // Hides soft-deleted rows: the named query filter "FS.SoftDelete" on every ISoftDelete entity
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}
```

Your own query filters on `ISoftDelete` entities must be **named** (`HasQueryFilter("Tenant", e => …)`): EF Core 11
cannot combine an anonymous filter with the library's named one. Deriving from `FSDbContext` is an alternative to the
explicit call; see [Soft delete](configuration/soft-delete.md#applying-the-filter).

## 4. Register

```csharp
using FS.EntityFramework.Library.FluentConfiguration;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("Shop")));

builder.Services.AddFSEntityFramework<AppDbContext>()
    .WithAudit()
        .UsingHttpContext()       // audit user = NameIdentifier claim (FS.EntityFramework.Library.AspNetCore)
    .WithSoftDelete()
    .Build();                     // always last: wires the library into the AppDbContext registration
```

Register the context first (`AddDbContext`, `AddDbContextPool` or `AddDbContextFactory`), then the library.
`Build()` adds the library's interceptor to that registration; it does not create or replace your context.
[Fluent configuration](configuration/fluent-configuration.md) lists every option.

## 5. Use it

```csharp
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.UnitOfWorks;

var app = builder.Build();

app.MapPost("/products", async (Product product, IUnitOfWork uow, CancellationToken ct) =>
{
    var products = uow.GetRepository<Product, int>();
    await products.AddAsync(product, cancellationToken: ct);
    await uow.SaveChangesAsync(ct);                  // CreatedAt/CreatedBy are set here
    return Results.Created($"/products/{product.Id}", product);
});

app.MapGet("/products", async (int page, string? search, IUnitOfWork uow, CancellationToken ct) =>
{
    var filter = FilterBuilder<Product>.Create()
        .Search(search)
        .OrderBy(p => p.Name)
        .Build();

    // pageIndex is zero-based: the first page is 0
    return await uow.GetRepository<Product, int>()
        .GetPagedWithFilterAsync(filter, pageIndex: page - 1, pageSize: 20, cancellationToken: ct);
});

app.MapDelete("/products/{id:int}", async (int id, IUnitOfWork uow, CancellationToken ct) =>
{
    await uow.GetRepository<Product, int>().DeleteAsync(id, saveChanges: true, ct);   // soft delete
    return Results.NoContent();
});

app.Run();
```

`DeleteAsync` on an `ISoftDelete` entity sets `IsDeleted`, `DeletedAt` and `DeletedBy` instead of deleting the row,
and the query filter hides it from then on. `WithSoftDelete()` (or `WithAudit()`) does the conversion; `DeletedBy`
is filled only when audit is configured.

## Next steps

- [Repositories and unit of work](configuration/repositories.md): every repository method, transactions, projections
- [Filtering and sorting](configuration/filtering.md) and [paging](configuration/paging.md)
- [Specifications](configuration/specifications.md) and [domain modeling](domain-modeling.md)
- [ID generation](configuration/id-generation.md): GUID v7 and ULID keys assigned on `Add()`
- [Testing](testing.md): control the audit clock with `FakeTimeProvider`
