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

    [Fact]
    public async Task Set_based_soft_delete_and_purge_work_on_provider_sql()
    {
        var host = AuditedHost();
        var items = host.UnitOfWork.GetRepository<Item, int>();

        Assert.Equal(2, await items.SoftDeleteWhereAsync(i => i.Id <= 2, Ct));
        Assert.Equal(3, await items.PurgeDeletedAsync(cancellationToken: Ct)); // rows 1, 2 and the seeded deleted row 4

        var remaining = host.FreshContext().Items.IgnoreQueryFilters();
        Assert.False(await remaining.AnyAsync(i => i.Id == 1 || i.Id == 2, Ct));
        Assert.False(await remaining.AnyAsync(i => i.Id == 4, Ct));
        Assert.True(await remaining.AnyAsync(i => i.Id == 5, Ct)); // tenant filter remains active during purge
    }
    [Fact]
    public async Task Purge_with_a_local_cutoff_converts_it_to_utc_and_keeps_the_boundary_row()
    {
        var host = AuditedHost();
        var items = host.UnitOfWork.GetRepository<Item, int>();
        var deletedAt = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await host.Db.Items.IgnoreQueryFilters().Where(i => i.Id == 4).ExecuteUpdateAsync(s => s.SetProperty(i => i.DeletedAt, deletedAt), Ct);

        var boundary = deletedAt.ToLocalTime();
        Assert.Equal(DateTimeKind.Local, boundary.Kind);
        Assert.Equal(0, await items.PurgeDeletedAsync(boundary, Ct)); // exclusive
        Assert.Equal(1, await items.PurgeDeletedAsync(boundary.AddTicks(10), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            items.PurgeDeletedAsync(DateTime.SpecifyKind(deletedAt, DateTimeKind.Unspecified), Ct));
    }

    [Fact]
    public async Task Two_setters_for_one_property_fail_on_this_provider_so_stamp_audit_false_is_needed()
    {
        var host = AuditedHost();
        var items = host.UnitOfWork.GetRepository<Item, int>();
        var custom = new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => items.ExecuteUpdateWhereAsync(i => i.Id == 1,
            s => s.SetProperty(i => i.UpdatedAt, custom), cancellationToken: Ct));

        Assert.Equal(1, await items.ExecuteUpdateWhereAsync(i => i.Id == 1,
            s => s.SetProperty(i => i.UpdatedAt, custom), stampAudit: false, cancellationToken: Ct));
        Assert.Equal(custom, (await host.FreshContext().Items.AsNoTracking().SingleAsync(i => i.Id == 1, Ct)).UpdatedAt);
    }
}

public sealed class PostgresSoftDeleteTests(DatabaseServers servers) : SoftDeleteScenarios(servers.Postgres);

public sealed class SqlServerSoftDeleteTests(DatabaseServers servers) : SoftDeleteScenarios(servers.SqlServer);

/// <summary>
/// Soft delete next to EF Core cascades on real SQL: the library defers cascades to SaveChanges and converts the soft
/// delete first, so nothing below a soft-deleted Binder changes and explicit changes are saved as made.
/// Seed: Binder 1 with Sheets 10 (Comment 100) and 11 (Comment 110), Bookmarks 20 and 21.
/// </summary>
public abstract class SoftDeleteCascadeScenarios(DatabaseServer server) : ProviderTest(server)
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await SeedAsync(db => db.Binders.Add(new Binder
        {
            Id = 1, Name = "binder",
            Sheets =
            [
                new Sheet { Id = 10, Title = "a", Comments = [new SheetComment { Id = 100, Text = "x" }] },
                new Sheet { Id = 11, Title = "b", Comments = [new SheetComment { Id = 110, Text = "y" }] }
            ],
            Bookmarks = [new Bookmark { Id = 20, Label = "p" }, new Bookmark { Id = 21, Label = "q" }]
        }));
    }

    private IntegrationHost SoftDeleteHost() => Host(b => b.WithAudit().UsingStaticUser("alice").WithSoftDelete());

    private static Task<Binder> LoadAll(IntegrationDbContext db) =>
        db.Binders.Include(b => b.Sheets).ThenInclude(s => s.Comments).Include(b => b.Bookmarks).SingleAsync(b => b.Id == 1, Ct);

    /// <summary>"binder soft-deleted | sheets | live comments | bookmark keys", e.g. "True | 10,11 | 100,110 | 1,1".</summary>
    private static async Task<string> Stored(IntegrationDbContext db)
    {
        var binder = await db.Binders.IgnoreQueryFilters().SingleOrDefaultAsync(b => b.Id == 1, Ct);
        var sheets = await db.Sheets.OrderBy(s => s.Id).Select(s => s.Id).ToArrayAsync(Ct);
        var comments = await db.SheetComments.OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync(Ct);
        var bookmarks = await db.Bookmarks.OrderBy(k => k.Id).Select(k => k.BinderId).ToArrayAsync(Ct);
        return $"{(binder == null ? "gone" : binder.IsDeleted.ToString())} | {string.Join(",", sheets)} | {string.Join(",", comments)} | " +
               string.Join(",", bookmarks.Select(k => k?.ToString() ?? "null"));
    }

    [Fact]
    public async Task Nothing_below_a_soft_deleted_principal_changes()
    {
        var host = SoftDeleteHost();
        var db = host.Db;
        db.Binders.Remove(await LoadAll(db));
        await db.SaveChangesAsync(Ct);

        Assert.Equal("True | 10,11 | 100,110 | 1,1", await Stored(host.FreshContext()));
    }

    [Fact]
    public async Task Explicit_deletes_and_detaches_in_the_same_save_are_honored()
    {
        var host = SoftDeleteHost();
        var db = host.Db;
        var binder = await db.Binders.Include(b => b.Sheets).Include(b => b.Bookmarks).SingleAsync(b => b.Id == 1, Ct);

        db.Sheets.Remove(binder.Sheets.Single(s => s.Id == 10));     // its comment goes with it (database cascade)
        binder.Bookmarks.Single(k => k.Id == 21).BinderId = null;   // explicit detach
        db.Binders.Remove(binder);
        await db.SaveChangesAsync(Ct);

        Assert.Equal("True | 11 | 110 | 1,null", await Stored(host.FreshContext()));
    }

    [Fact]
    public async Task A_hard_delete_still_cascades_per_model()
    {
        var host = SoftDeleteHost();
        var db = host.Db;
        var binder = await LoadAll(db);

        await new FS.EntityFramework.Library.Repositories.BaseRepository<Binder, int>(db).HardDeleteAsync(binder, saveChanges: true, Ct);

        // required dependents (and theirs) deleted, optional ones detached (ClientSetNull)
        Assert.Equal("gone |  |  | null,null", await Stored(host.FreshContext()));
        Assert.Equal(0, await host.FreshContext().SheetComments.IgnoreQueryFilters().CountAsync(Ct));
    }
}

public sealed class PostgresSoftDeleteCascadeTests(DatabaseServers servers) : SoftDeleteCascadeScenarios(servers.Postgres);

public sealed class SqlServerSoftDeleteCascadeTests(DatabaseServers servers) : SoftDeleteCascadeScenarios(servers.SqlServer);
