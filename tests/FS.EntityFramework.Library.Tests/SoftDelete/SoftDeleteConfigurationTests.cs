using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.SoftDelete;

/// <summary>
/// What a Remove() of an ISoftDelete entity does for each combination of WithSoftDelete() and WithAudit().
/// ISoftDelete owns IsDeleted, DeletedAt and DeletedBy; DeletedBy needs the audit user.
/// </summary>
public sealed class SoftDeleteConfigurationTests
{
    public enum Setup { Neither, SoftDeleteOnly, AuditOnly, Both }

    private static TestHarness Host(Setup setup) => TestHost.Build(b =>
    {
        if (setup is Setup.AuditOnly or Setup.Both) b.WithAudit().UsingStaticUser("auditor");
        if (setup is Setup.SoftDeleteOnly or Setup.Both) b.WithSoftDelete();
    });

    private static async Task<int> AddProduct(TestHarness host, string name)
    {
        var db = host.FreshContext();
        var product = new Product { Name = name };
        db.Products.Add(product);
        await db.SaveChangesAsync(Ct);
        return product.Id;
    }

    [Theory]
    [InlineData(Setup.SoftDeleteOnly, false, null)]
    [InlineData(Setup.Both, false, "auditor")]
    [InlineData(Setup.AuditOnly, false, "auditor")]
    [InlineData(Setup.SoftDeleteOnly, true, null)]
    [InlineData(Setup.Both, true, "auditor")]
    [InlineData(Setup.AuditOnly, true, "auditor")]
    public async Task Removing_a_soft_deletable_entity_soft_deletes_it_whenever_soft_delete_or_audit_is_configured(
        Setup setup, bool synchronous, string? deletedBy)
    {
        // Regression: the conversion lived only in the audit interceptor, so WithSoftDelete() without WithAudit()
        // deleted ISoftDelete rows physically (the query filter only hid rows nobody marked)
        using var host = Host(setup);
        var id = await AddProduct(host, "p");
        var db = host.Db;

        db.Products.Remove(await db.Products.IgnoreQueryFilters().SingleAsync(p => p.Id == id, Ct));
        if (synchronous) db.SaveChanges();
        else await db.SaveChangesAsync(Ct);

        var stored = await host.FreshContext().Products.IgnoreQueryFilters().SingleAsync(p => p.Id == id, Ct);
        Assert.Equal((true, TestHost.Start.UtcDateTime, deletedBy), (stored.IsDeleted, stored.DeletedAt, stored.DeletedBy));
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(p => p.Id == id, Ct)); // TestDbContext's own filter
    }

    [Fact]
    public async Task Without_soft_delete_and_audit_a_remove_is_a_physical_delete()
    {
        using var host = Host(Setup.Neither);
        var id = await AddProduct(host, "p");
        var db = host.Db;

        db.Products.Remove(await db.Products.SingleAsync(p => p.Id == id, Ct));
        await db.SaveChangesAsync(Ct);

        Assert.Equal(0, await host.FreshContext().Products.IgnoreQueryFilters().CountAsync(Ct));
    }

    [Theory]
    [InlineData(Setup.SoftDeleteOnly)]
    [InlineData(Setup.Both)]
    [InlineData(Setup.AuditOnly)]
    public async Task HardDeleteAsync_deletes_physically_once_and_the_next_delete_is_soft_again(Setup setup)
    {
        using var host = Host(setup);
        var hard = await AddProduct(host, "hard");
        var soft = await AddProduct(host, "soft");
        var repository = new BaseRepository<Product, int>(host.Db);

        await repository.HardDeleteAsync(hard, saveChanges: true, Ct);
        await repository.DeleteAsync(soft, saveChanges: true, Ct);

        var stored = await host.FreshContext().Products.IgnoreQueryFilters().ToListAsync(Ct);
        var remaining = Assert.Single(stored);
        Assert.Equal((soft, true), (remaining.Id, remaining.IsDeleted));
    }

    [Fact]
    public async Task Soft_delete_without_audit_works_for_pooled_contexts_across_leases()
    {
        // The hard delete request is per context and reset when the lease ends, also without the audit interceptor
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestHost.Start));
        services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(connection), poolSize: 1);
        services.AddFSEntityFramework<TestDbContext>().WithSoftDelete().Build();
        await using var provider = services.BuildServiceProvider();

        TestDbContext leased;
        await using (var scope = provider.CreateAsyncScope())
        {
            leased = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await leased.Database.EnsureCreatedAsync(Ct);
            leased.Products.AddRange(new Product { Name = "a" }, new Product { Name = "b" });
            await leased.SaveChangesAsync(Ct);
            // A hard delete requested and never saved
            await new BaseRepository<Product, int>(leased).HardDeleteAsync(1, saveChanges: false, Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Same(leased, db);
            db.Products.Remove(await db.Products.FirstAsync(Ct));
            await db.SaveChangesAsync(Ct);
            Assert.Equal(2, await db.Products.IgnoreQueryFilters().CountAsync(Ct));
            Assert.Equal(1, await db.Products.CountAsync(Ct));
        }
    }

    [Fact]
    public async Task A_pending_hard_delete_request_does_not_reach_the_next_lease_for_the_same_instance()
    {
        // The request is kept per entity instance; the pool reset must drop it, or an instance the application kept and
        // attaches to the next lease would be hard deleted by a plain Remove()
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestHost.Start));
        services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(connection), poolSize: 1);
        services.AddFSEntityFramework<TestDbContext>().WithSoftDelete().Build();
        await using var provider = services.BuildServiceProvider();

        TestDbContext leased;
        Product kept;
        await using (var scope = provider.CreateAsyncScope())
        {
            leased = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await leased.Database.EnsureCreatedAsync(Ct);
            leased.Products.Add(new Product { Name = "a" });
            await leased.SaveChangesAsync(Ct);
            kept = await leased.Products.SingleAsync(Ct);
            await new BaseRepository<Product, int>(leased).HardDeleteAsync(kept, saveChanges: false, Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Same(leased, db);
            db.Products.Attach(kept);
            db.Products.Remove(kept);
            await db.SaveChangesAsync(Ct);

            Assert.True(await db.Products.IgnoreQueryFilters().Where(p => p.Id == kept.Id).Select(p => p.IsDeleted).SingleAsync(Ct));
        }
    }
}
