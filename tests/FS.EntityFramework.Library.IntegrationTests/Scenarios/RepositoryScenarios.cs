using FS.EntityFramework.Library.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>BaseRepository against a real server: CRUD, bulk operations, offset paging, ordering and cursor paging.</summary>
public abstract class RepositoryScenarios(DatabaseServer server) : ProviderTest(server)
{
    [Fact]
    public async Task Add_get_update_and_delete_round_trip()
    {
        var host = Host();
        var logs = host.UnitOfWork.GetRepository<LogEntry, int>();

        await logs.AddAsync(new LogEntry { Id = 1, Level = "info" }, saveChanges: true, Ct);
        host.UnitOfWork.DetachAllEntities();
        await logs.UpdateAsync(new LogEntry { Id = 1, Level = "warn" }, saveChanges: true, Ct); // detached update

        var stored = await host.FreshContext().LogEntries.SingleAsync(Ct);
        Assert.Equal("warn", stored.Level);
        Assert.Equal("warn", (await logs.GetByIdAsync(1, cancellationToken: Ct))!.Level);

        host.UnitOfWork.DetachAllEntities();
        await logs.DeleteAsync(1, saveChanges: true, Ct); // not soft-deletable: the row is removed
        Assert.False(await host.FreshContext().LogEntries.AnyAsync(Ct));
        Assert.Null(await logs.GetByIdAsync(1, cancellationToken: Ct));
    }

    [Fact]
    public async Task Bulk_insert_and_bulk_delete_of_a_non_soft_deletable_entity()
    {
        var host = Host();
        var logs = host.UnitOfWork.GetRepository<LogEntry, int>();

        await logs.BulkInsertAsync(
        [
            new LogEntry { Id = 1, Level = "debug" }, new LogEntry { Id = 2, Level = "info" },
            new LogEntry { Id = 3, Level = "debug" }, new LogEntry { Id = 4, Level = "error" }
        ], saveChanges: true, Ct);
        await logs.BulkDeleteAsync(l => l.Level == "debug", saveChanges: true, Ct);

        var remaining = await host.FreshContext().LogEntries.OrderBy(l => l.Id).Select(l => l.Id).ToListAsync(Ct);
        AssertIds([2, 4], remaining);
        Assert.Equal(2, await logs.CountAsync(cancellationToken: Ct));
        Assert.True(await logs.ExistsAsync(l => l.Level == "error", Ct));
    }

    [Fact]
    public async Task Offset_paging_with_ordering_and_tie_breaker()
    {
        await SeedAsync(db => Seed.NumberedItems(db, 25));
        var items = Host().UnitOfWork.GetRepository<Item, int>();

        var page = await items.GetPagedAsync(1, 10, i => i.Id > 0, q => q.OrderByDescending(i => i.Stock), cancellationToken: Ct);
        Assert.Equal(25, page.Count);
        Assert.Equal(3, page.Pages);
        Assert.True(page.HasPrevious);
        Assert.True(page.HasNext);
        AssertIds([15, 14, 13, 12, 11, 10, 9, 8, 7, 6], page.Items.Select(i => i.Id));

        var last = await items.GetPagedAsync(2, 10, orderBy: q => q.OrderByDescending(i => i.Stock), cancellationToken: Ct);
        AssertIds([5, 4, 3, 2, 1], last.Items.Select(i => i.Id));
        Assert.False(last.HasNext);

        // Ties on Stock % 3 broken by Id: the order is total, so pages never overlap
        var tied = await items.GetPagedAsync(0, 4, orderBy: q => q.OrderBy(i => i.Stock % 3).ThenBy(i => i.Id), cancellationToken: Ct);
        AssertIds([3, 6, 9, 12], tied.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task String_ordering_follows_the_server_collation()
    {
        await SeedAsync(Seed.Items);
        var items = Host().UnitOfWork.GetRepository<Item, int>();

        var names = (await items.GetAllAsync(cancellationToken: Ct)).Select(i => i.Name).ToList();
        var ordered = await items.GetQueryable().OrderBy(i => i.Name).Select(i => i.Name).ToListAsync(Ct);

        Assert.Equal(5, names.Count);
        Assert.Equal(ExpectedNameOrder, ordered);
    }

    /// <summary>ORDER BY Name of the tenant 1 live items under the server's default collation.</summary>
    protected abstract string[] ExpectedNameOrder { get; }

    [Fact]
    public async Task Cursor_paging_forward_and_backward_with_an_int_cursor()
    {
        await SeedAsync(db => Seed.NumberedItems(db, 25));
        var items = Host().UnitOfWork.GetRepository<Item, int>();

        var first = await items.GetCursorPagedAsync<int>(10, 0, 0, i => i.Id, cancellationToken: Ct);
        AssertIds([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], first.Items.Select(i => i.Id));
        Assert.True(first.HasNext);
        Assert.Equal(10, first.LastCursor);

        var third = await items.GetCursorPagedAsync<int>(10, 20, 0, i => i.Id, cancellationToken: Ct);
        AssertIds([21, 22, 23, 24, 25], third.Items.Select(i => i.Id));
        Assert.False(third.HasNext);
        Assert.True(third.HasPrevious);

        var back = await items.GetCursorPagedAsync<int>(10, 0, 21, i => i.Id, cancellationToken: Ct);
        AssertIds([11, 12, 13, 14, 15, 16, 17, 18, 19, 20], back.Items.Select(i => i.Id));
        Assert.True(back.HasPrevious);
        Assert.True(back.HasNext);

        var projected = await items.GetCursorPagedAsync(i => i.Name, 3, 5, 0, i => i.Id, i => i.Stock > 0, cancellationToken: Ct);
        Assert.Equal(["N06", "N07", "N08"], projected.Items);
        Assert.Equal(8, projected.LastCursor);
    }

    [Fact]
    public async Task Cursor_paging_with_a_string_cursor_walks_the_server_order_without_gaps_or_repeats()
    {
        string[] names = ["alpha", "Bravo", "charlie", "Delta", "echo-1", "Echo 2", "foxtrot"];
        await SeedAsync(db =>
        {
            for (var i = 0; i < names.Length; i++)
                db.Items.Add(new Item { Id = i + 1, Name = names[i], CreatedAt = Seed.CreatedAt });
        });
        var items = Host().UnitOfWork.GetRepository<Item, int>();

        var walked = new List<string>();
        string? cursor = null;
        for (var guard = 0; guard < names.Length; guard++)
        {
            var page = await items.GetCursorPagedAsync<string>(2, cursor, null, i => i.Name, cancellationToken: Ct);
            walked.AddRange(page.Items.Select(i => i.Name));
            if (!page.HasNext)
                break;
            cursor = page.LastCursor;
        }

        var serverOrder = await items.GetQueryable().OrderBy(i => i.Name).Select(i => i.Name).ToListAsync(Ct);
        Assert.Equal(serverOrder, walked);
        Assert.Equal(names.Order(StringComparer.Ordinal), walked.Order(StringComparer.Ordinal));
    }
}

public sealed class PostgresRepositoryTests(DatabaseServers servers) : RepositoryScenarios(servers.Postgres)
{
    // en_US.utf8 (glibc): case is a secondary difference; punctuation and spaces are ignored at the first level
    protected override string[] ExpectedNameOrder => ["Alpha", "beta", "Gamma", "Sale 500 off", "Sale 50% off"];
}

public sealed class SqlServerRepositoryTests(DatabaseServers servers) : RepositoryScenarios(servers.SqlServer)
{
    // SQL_Latin1_General_CP1_CI_AS: case-insensitive, '%' sorts before digits
    protected override string[] ExpectedNameOrder => ["Alpha", "beta", "Gamma", "Sale 50% off", "Sale 500 off"];
}
