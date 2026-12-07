using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Specifications;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static FS.EntityFramework.Library.Tests.MultiTenancy.TenantHost;

namespace FS.EntityFramework.Library.Tests.MultiTenancy;

/// <summary>
/// <c>WithMultiTenancy()</c> registration and model building, pooled contexts and factories (the tenant of each lease),
/// and the library's query paths (repositories, specifications, dynamic filters).
/// </summary>
public sealed class TenantConfigurationTests
{
    // ===== pooling =====

    [Fact]
    public async Task A_pooled_context_reads_the_tenant_of_each_lease_and_drops_the_bypass()
    {
        using var host = TenantHost.Build<TenantDbContext>(registration: Registration.Pool);
        SeedInvoices(host.Context(null));

        TenantDbContext first;
        using (var scope = host.Scope(A))
        {
            first = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
            Assert.Equal(2, await first.Invoices.CountAsync(Ct));
            _ = first.BypassTenantChecks(); // never disposed by this request
        }

        using (var scope = host.Scope(B))
        {
            var second = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
            Assert.Same(first, second); // the pool lease
            Assert.Equal(["B-1"], await second.Invoices.Select(i => i.Number).ToListAsync(Ct));
            second.Add(new Invoice { Number = "A-3", TenantId = A });
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.SaveChangesAsync(Ct)); // bypass gone
            second.ChangeTracker.Clear();
            second.Add(new Invoice { Number = "B-2" });
            second.SaveChanges();
        }

        Assert.Equal(B, host.All<Invoice>().Single(i => i.Number == "B-2").TenantId);
    }

    [Fact]
    public async Task A_lease_from_the_pool_does_not_keep_a_bypass_even_when_the_scope_was_not_disposed_cleanly()
    {
        using var host = TenantHost.Build<TenantDbContext>(registration: Registration.Pool);
        var scope = host.Scope(A);
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        var bypass = db.BypassTenantChecks();
        scope.Dispose(); // back to the pool with the bypass open

        var next = host.Context(A);
        Assert.Same(db, next);
        bypass.Dispose(); // the old request ends its bypass late: no effect on the new lease
        next.Add(new Invoice { Number = "B-1", TenantId = B });
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task A_pooled_factory_context_reads_the_ambient_tenant_of_each_lease()
    {
        using var host = TenantHost.Build<TenantDbContext>(
            b => b.WithMultiTenancy(_ => AmbientTenant.Current), Registration.PooledFactory);
        var factory = host.Root.GetRequiredService<IDbContextFactory<TenantDbContext>>();

        TenantDbContext first;
        AmbientTenant.Current = A;
        await using (first = await factory.CreateDbContextAsync(Ct))
        {
            first.Add(new Invoice { Number = "A-1" });
            await first.SaveChangesAsync(Ct);
            Assert.Equal(1, await first.Invoices.CountAsync(Ct));
        }

        AmbientTenant.Current = B;
        await using (var second = await factory.CreateDbContextAsync(Ct))
        {
            Assert.Same(first, second);
            Assert.Empty(await second.Invoices.ToListAsync(Ct));
            second.Add(new Invoice { Number = "B-1" });
            second.SaveChanges();
        }

        AmbientTenant.Current = null;
        Assert.Equal([(A, "A-1"), (B, "B-1")], host.All<Invoice>(q => q.OrderBy(i => i.Id)).Select(i => (i.TenantId, i.Number)));
    }

    [Fact]
    public async Task A_factory_context_has_no_request_scope_so_a_scoped_tenant_is_missing_not_taken_from_the_root()
    {
        // ValidateScopes is on: resolving the scoped provider from the root would throw a different exception
        using var host = TenantHost.Build<TenantDbContext>(registration: Registration.PooledFactory);
        await using var db = await host.Root.GetRequiredService<IDbContextFactory<TenantDbContext>>().CreateDbContextAsync(Ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Invoices.ToListAsync(Ct));
        Assert.Contains("no current tenant", ex.Message);
        db.Add(new Invoice { Number = "x" });
        Assert.Contains("no current tenant", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct))).Message);
    }

    [Fact]
    public void A_context_built_from_its_own_options_is_refused_when_multi_tenancy_is_configured()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        var services = new ServiceCollection();
        services.AddScoped(_ => new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connection).Options));
        services.AddFSEntityFramework<TenantDbContext>().WithMultiTenancy<TestTenant>().Build();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        var ex = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TenantDbContext>());
        Assert.Contains("tenant write checks", ex.Message);
    }

    // ===== registration =====

    [Fact]
    public void Build_requires_a_tenant_source()
    {
        var services = new ServiceCollection();
        services.AddDbContext<TenantDbContext>();
        var builder = services.AddFSEntityFramework<TenantDbContext>();
        var tenancy = builder.WithMultiTenancy();

        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("no tenant source", ex.Message);

        Assert.Same(builder, tenancy.Builder);
        Assert.Same(builder, tenancy.UsingTenantProvider<TestTenant>());
        builder.Build();
    }

    [Fact]
    public void The_last_configuration_wins_and_arguments_are_validated()
    {
        var services = new ServiceCollection();
        var builder = services.AddFSEntityFramework<TenantDbContext>();
        builder.WithMultiTenancy<TestTenant>(o => o.RequireTenant = false);
        builder.WithMultiTenancy(_ => "x", o => o.StampOnAdd = false);

        var options = Assert.Single(services, d => d.ServiceType == typeof(TenantOptions)).ImplementationInstance as TenantOptions;
        Assert.Equal((true, false, true), (options!.RequireTenant, options.StampOnAdd, options.BlockCrossTenantWrites));
        var provider = Assert.Single(services, d => d.ServiceType == typeof(ITenantProvider));
        Assert.Equal(ServiceLifetime.Scoped, provider.Lifetime);
        Assert.NotNull(provider.ImplementationFactory);

        Assert.Throws<ArgumentNullException>(() => ((IFSEntityFrameworkBuilder)null!).WithMultiTenancy());
        Assert.Throws<ArgumentNullException>(() => builder.WithMultiTenancy((Func<IServiceProvider, string?>)null!));
        Assert.Throws<ArgumentNullException>(() => builder.WithMultiTenancy().UsingTenantResolver(null!));

        var defaults = new TenantOptions();
        Assert.Equal((true, true, true), (defaults.RequireTenant, defaults.StampOnAdd, defaults.BlockCrossTenantWrites));
    }

    // ===== model =====

    private static void BuildModel<TContext>(Func<DbContextOptions<TContext>, TContext> create) where TContext : DbContext
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        using var db = create(new DbContextOptionsBuilder<TContext>().UseSqlite(connection).Options);
        _ = db.Model;
    }

    [Fact]
    public void The_named_filter_is_on_tenant_roots_only()
    {
        using var host = TenantHost.Build<TenantDbContext>();
        var model = host.Context(null).Model;

        Assert.Equal([TenantQueryFilter.Name, SoftDeleteQueryFilter.Name],
            model.FindEntityType(typeof(Invoice))!.GetDeclaredQueryFilters().Select(f => f.Key));
        Assert.Empty(model.FindEntityType(typeof(CreditNote))!.GetDeclaredQueryFilters());
        Assert.Equal([TenantQueryFilter.Name], model.FindEntityType(typeof(Ledger))!.GetDeclaredQueryFilters().Select(f => f.Key));
        Assert.Empty(model.FindEntityType(typeof(Currency))!.GetDeclaredQueryFilters());
        Assert.Equal("FS.Tenant", TenantQueryFilter.Name);
    }

    [Fact]
    public void Named_user_filters_combine_and_anonymous_ones_are_refused()
    {
        BuildModel<NamedUserFilterContext>(o => new NamedUserFilterContext(o));
        BuildModel<OwnedTenantContext>(o => new OwnedTenantContext(o)); // owned tenant types are skipped

        var anonymous = Assert.Throws<InvalidOperationException>(() => BuildModel<AnonymousTenantFilterContext>(o => new AnonymousTenantFilterContext(o)));
        Assert.Contains("anonymous query filter", anonymous.Message);
        var hierarchy = Assert.Throws<InvalidOperationException>(() => BuildModel<BadTenantHierarchyContext>(o => new BadTenantHierarchyContext(o)));
        Assert.Contains("root entity type 'Asset' does not", hierarchy.Message);
        var unmapped = Assert.Throws<InvalidOperationException>(() => BuildModel<UnmappedTenantIdContext>(o => new UnmappedTenantIdContext(o)));
        Assert.Contains("TenantId property is not mapped", unmapped.Message);

        Assert.Throws<ArgumentNullException>(() => ((ModelBuilder)null!).ApplyTenantQueryFilters(null!));
        Assert.Throws<ArgumentNullException>(() => new ModelBuilder().ApplyTenantQueryFilters(null!));
    }

    [Fact]
    public async Task A_named_user_filter_and_the_tenant_filter_both_apply()
    {
        using var host = TenantHost.Build<NamedUserFilterContext>();
        var db = host.Context(null);
        using (db.BypassTenantChecks())
        {
            db.AddRange(new Invoice { Number = "A-1", Amount = 1, TenantId = A }, new Invoice { Number = "A-big", Amount = 1000, TenantId = A },
                new Invoice { Number = "B-1", Amount = 1, TenantId = B });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(["A-1"], await host.Context(A).Set<Invoice>().Select(i => i.Number).ToListAsync(Ct));
        Assert.Equal(["A-1", "A-big"], await host.Context(A).Set<Invoice>().IgnoreQueryFilters(["Small"]).OrderBy(i => i.Number).Select(i => i.Number).ToListAsync(Ct));
        Assert.Equal(["A-1", "B-1"], await host.Context(A).Set<Invoice>().IgnoreTenantFilter().OrderBy(i => i.Number).Select(i => i.Number).ToListAsync(Ct));
    }

    // ===== library query paths =====

    [Fact]
    public async Task Repositories_specifications_and_dynamic_filters_respect_the_tenant_filter()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b
            .WithMultiTenancy<TestTenant>()
            .WithSoftDelete()
            .WithDomainDrivenDesign().WithRepository<Ledger, Guid>().Complete());
        SeedInvoices(host.Context(null));
        var seed = host.Context(B);
        seed.Add(new Ledger { Name = "b" });
        await seed.SaveChangesAsync(Ct);
        var bLedger = host.All<Ledger>().Single().Id;
        var bInvoice = host.All<Invoice>().Single(i => i.TenantId == B).Id;

        var scope = host.Scope(A);
        var invoices = scope.ServiceProvider.GetRequiredService<IUnitOfWork>().GetRepository<Invoice, int>();
        Assert.Equal(2, (await invoices.GetAllAsync(cancellationToken: Ct)).Count);
        Assert.Null(await invoices.GetByIdAsync(bInvoice, cancellationToken: Ct));
        Assert.Equal(2, await invoices.CountAsync(cancellationToken: Ct));
        Assert.False(await invoices.ExistsAsync(i => i.Number == "B-1", Ct));
        Assert.Equal(2, (await invoices.GetPagedAsync(0, 10, cancellationToken: Ct)).Count);

        var filter = FilterBuilder<Invoice>.Create().WhereGreaterThan(i => i.Amount, 0).Build();
        Assert.Equal(2, (await invoices.GetPagedWithFilterAsync(filter, 0, 10, cancellationToken: Ct)).Count);
        Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<TenantDbContext>().Invoices.ApplyFilter(filter).CountAsync(Ct));
        Assert.Equal(["A-1", "A-2"], (await invoices.GetAsync(new AllInvoices(), cancellationToken: Ct)).Select(i => i.Number).Order());

        var ledgers = scope.ServiceProvider.GetRequiredService<IDomainRepository<Ledger, Guid>>();
        Assert.Null(await ledgers.GetByIdAsync(bLedger, cancellationToken: Ct));
        Assert.Empty(await ledgers.FindAsync(new TestSpec<Ledger>(), Ct));
        Assert.Empty(await ledgers.FindAsync(new TestSpec<Ledger>().IgnoreSoftDelete(), Ct));
        Assert.Equal(0, await ledgers.CountAsync(new TestSpec<Ledger>(), Ct));
        // ApplyIgnoreQueryFilters() ignores every filter, the tenant filter included (documented)
        Assert.Single(await ledgers.FindAsync(new TestSpec<Ledger>().IgnoreAllFilters(), Ct));
    }

    private sealed class AllInvoices : BaseSpecification<Invoice>
    {
        public AllInvoices() => AddCriteria(i => i.Amount > 0);
    }
}

// ===== model variants (EF Core caches one model per context type) =====

public class Asset : BaseEntity<int>
{
    public string Name { get; set; } = string.Empty;
}

public class TenantAsset : Asset, ITenantEntity
{
    public string TenantId { get; set; } = string.Empty;
}

public class TenantTag : ITenantEntity
{
    public string TenantId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

public class TaggedItem : BaseEntity<int>
{
    public TenantTag Tag { get; set; } = new();
}

public class NamedUserFilterContext(DbContextOptions<NamedUserFilterContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Invoice>().HasQueryFilter("Small", i => i.Amount < 100);
        modelBuilder.ApplyTenantQueryFilters(this);
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}

public class AnonymousTenantFilterContext(DbContextOptions<AnonymousTenantFilterContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Invoice>().HasQueryFilter(i => i.Amount < 100);
        modelBuilder.ApplyTenantQueryFilters(this);
    }
}

public class BadTenantHierarchyContext(DbContextOptions<BadTenantHierarchyContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Asset>();
        modelBuilder.Entity<TenantAsset>();
        modelBuilder.ApplyTenantQueryFilters(this);
    }
}

public class UnmappedTenantIdContext(DbContextOptions<UnmappedTenantIdContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Ledger>().Ignore(l => l.DomainEvents).Ignore(l => l.TenantId);
        modelBuilder.ApplyTenantQueryFilters(this);
    }
}

public class OwnedTenantContext(DbContextOptions<OwnedTenantContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TaggedItem>().OwnsOne(t => t.Tag);
        modelBuilder.ApplyTenantQueryFilters(this);
    }
}
