using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

// Small DbContext types for models that differ from TestDbContext. EF Core caches a model per context type, so each
// model variant needs its own type; none of them depends on per-test state.

public class TenantNote : BaseEntity<int>, ISoftDelete
{
    public int Tenant { get; set; }
    public string Text { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class Vehicle : BaseEntity<int>
{
    public string Plate { get; set; } = string.Empty;
}

public class Car : Vehicle, ISoftDelete
{
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

/// <summary>ISoftDelete owned type: skipped (owned types are filtered with their owner).</summary>
public class Stamp : ISoftDelete
{
    public string Value { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class Letter : BaseEntity<int>
{
    public Stamp Stamp { get; set; } = new();
}

/// <summary>ISoftDelete entity whose IsDeleted is not mapped: no filter can be built, so it is skipped.</summary>
public class Draft : BaseEntity<int>, ISoftDelete
{
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

/// <summary>The user's anonymous filter comes before the library's named one: the library throws with a fix hint.</summary>
public class AnonymousFilterFirstContext(DbContextOptions<AnonymousFilterFirstContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantNote>().HasQueryFilter(n => n.Tenant == 1);
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}

/// <summary>The user's anonymous filter comes after the library's named one: EF Core itself throws.</summary>
public class AnonymousFilterAfterContext(DbContextOptions<AnonymousFilterAfterContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantNote>();
        modelBuilder.ApplySoftDeleteQueryFilters();
        modelBuilder.Entity<TenantNote>().HasQueryFilter(n => n.Tenant == 1);
    }
}

/// <summary>An ISoftDelete entity whose hierarchy root is not ISoftDelete.</summary>
public class BadHierarchyContext(DbContextOptions<BadHierarchyContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Vehicle>();
        modelBuilder.Entity<Car>();
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}

/// <summary>Owned ISoftDelete types and unmapped IsDeleted properties are skipped without error.</summary>
public class SkippedSoftDeleteContext(DbContextOptions<SkippedSoftDeleteContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Letter>().OwnsOne(l => l.Stamp);
        modelBuilder.Entity<Draft>().Ignore(d => d.IsDeleted);
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}

/// <summary>FSDbContext resolved from DI: applies WithSoftDelete() from the container.</summary>
public class FsTestDbContext(DbContextOptions<FsTestDbContext> options, IServiceProvider serviceProvider)
    : FSDbContext(options, serviceProvider)
{
    public DbSet<TenantNote> Notes => Set<TenantNote>();
}

/// <summary>FSDbContext created without a service provider: no library configuration is applied.</summary>
public class PlainFsDbContext(DbContextOptions<PlainFsDbContext> options) : FSDbContext(options)
{
    public DbSet<TenantNote> Notes => Set<TenantNote>();
}

/// <summary>An ISoftDelete entity without the soft delete query filter.</summary>
public class NoSoftDeleteFilterContext(DbContextOptions<NoSoftDeleteFilterContext> options) : DbContext(options)
{
    public DbSet<TenantNote> Notes => Set<TenantNote>();
}
