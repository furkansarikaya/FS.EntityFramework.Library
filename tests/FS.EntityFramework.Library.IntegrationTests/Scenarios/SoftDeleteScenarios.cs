using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// The named soft delete filter next to the application's named tenant filter, and the soft delete life cycle
/// (delete, restore, hard delete, bulk delete) through the audit interceptor, on real SQL.
/// Seed: tenant 1 live 1, 2, 3, 6, 7; tenant 1 deleted 4; tenant 2 live 5.
/// </summary>
public abstract class SoftDeleteScenarios(DatabaseServer server) : ProviderTest(server)
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await SeedAsync(Seed.Items);
    }

    private IntegrationHost AuditedHost() => Host(b => b.WithAudit().UsingStaticUser("alice"));

    private static async Task<int[]> Ids(IQueryable<Item> query) =>
        await query.OrderBy(i => i.Id).Select(i => i.Id).ToArrayAsync(Ct);

    [Fact]
    public async Task Soft_delete_and_tenant_filters_coexist()
    {
        var db = Host().Db;

        AssertIds([1, 2, 3, 6, 7], await Ids(db.Items));
        AssertIds([1, 2, 3, 4, 6, 7], await Ids(db.Items.IncludeDeleted())); // the tenant filter stays active
        AssertIds([4], await Ids(db.Items.OnlyDeleted()));
        AssertIds([1, 2, 3, 4, 5, 6, 7], await Ids(db.Items.IgnoreQueryFilters()));

        db.CurrentTenant = 2; // a query parameter, not part of the cached model
        AssertIds([5], await Ids(db.Items));
        AssertIds([], await Ids(db.Items.OnlyDeleted()));
    }

    [Fact]
    public async Task Delete_soft_deletes_with_audit_columns_and_hides_the_row()
    {
        var host = AuditedHost();
        var items = host.UnitOfWork.GetRepository<Item, int>();

        await items.DeleteAsync(1, saveChanges: true, Ct);

        var stored = await host.FreshContext().Items.IgnoreQueryFilters().SingleAsync(i => i.Id == 1, Ct);
        Assert.True(stored.IsDeleted);
        Assert.Equal(Server.RoundTrip(IntegrationHost.Start.UtcDateTime), stored.DeletedAt);
        Assert.Equal("alice", stored.DeletedBy);
        Assert.Equal("Alpha", stored.Name); // only the soft delete columns were written
        Assert.Null(await items.GetByIdAsync(1, cancellationToken: Ct));
        AssertIds([2, 3, 6, 7], await Ids(host.FreshContext().Items));
    }

    [Fact]
    public async Task Restore_by_id_finds_the_deleted_row_through_the_soft_delete_filter_only()
    {
        var host = AuditedHost();
        var items = host.UnitOfWork.GetRepository<Item, int>();

        await items.RestoreAsync(4, saveChanges: true, Ct);
        var restored = await host.FreshContext().Items.SingleAsync(i => i.Id == 4, Ct);
        Assert.False(restored.IsDeleted);
        Assert.Null(restored.DeletedAt);
        Assert.Null(restored.DeletedBy);

        // Another tenant's row is invisible to RestoreAsync (the tenant filter is not ignored)
        await using (var seed = NewContext())
        {
            await seed.Items.IgnoreQueryFilters().Where(i => i.Id == 5)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.IsDeleted, true), Ct);
        }

        await items.RestoreAsync(5, saveChanges: true, Ct);
        Assert.True((await host.FreshContext().Items.IgnoreQueryFilters().SingleAsync(i => i.Id == 5, Ct)).IsDeleted);
    }

    [Fact]
    public async Task Hard_delete_removes_the_row_and_the_next_delete_is_soft_again()
    {
        var host = AuditedHost();
        var items = host.UnitOfWork.GetRepository<Item, int>();

        await items.HardDeleteAsync(1, saveChanges: true, Ct);
        await items.DeleteAsync(2, saveChanges: true, Ct);

        var all = host.FreshContext().Items.IgnoreQueryFilters();
        Assert.False(await all.AnyAsync(i => i.Id == 1, Ct));
        Assert.True((await all.SingleAsync(i => i.Id == 2, Ct)).IsDeleted);
    }

    [Fact]
    public async Task Bulk_delete_soft_deletes_matching_rows_of_the_current_tenant_only()
    {
        var host = AuditedHost();
        var items = host.UnitOfWork.GetRepository<Item, int>();

        await items.BulkDeleteAsync(i => i.Price < 25m, saveChanges: true, Ct);

        var fresh = host.FreshContext();
        AssertIds([3], await Ids(fresh.Items));
        AssertIds([1, 2, 4, 6, 7], await Ids(fresh.Items.OnlyDeleted()));
        Assert.Equal(7, await fresh.Items.IgnoreQueryFilters().CountAsync(Ct)); // no row removed
        Assert.All(await fresh.Items.OnlyDeleted().Where(i => i.Id != 4).ToListAsync(Ct), i => Assert.Equal("alice", i.DeletedBy));
    }
}

public sealed class PostgresSoftDeleteTests(DatabaseServers servers) : SoftDeleteScenarios(servers.Postgres);

public sealed class SqlServerSoftDeleteTests(DatabaseServers servers) : SoftDeleteScenarios(servers.SqlServer);
