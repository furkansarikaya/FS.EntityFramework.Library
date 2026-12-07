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

    [Fact]
    public async Task Composite_keyset_pages_use_mixed_directions_and_stable_tie_breakers()
    {
        await SeedAsync(db =>
        {
            for (var id = 1; id <= 6; id++)
                db.Items.Add(new Item { Id = id, Name = $"N{id:00}", Stock = id % 2, CreatedAt = Seed.CreatedAt });
        });
        var items = Host().UnitOfWork.GetRepository<Item, int>();

        var first = await items.GetKeysetPagedAsync(2, null, null, keys =>
        {
            keys.Ascending(item => item.Stock);
            keys.Descending(item => item.Id);
        }, cancellationToken: Ct);
        var next = await items.GetKeysetPagedAsync(2, first.LastCursor, null, keys =>
        {
            keys.Ascending(item => item.Stock);
            keys.Descending(item => item.Id);
        }, cancellationToken: Ct);
        var previous = await items.GetKeysetPagedAsync(2, null, next.FirstCursor, keys =>
        {
            keys.Ascending(item => item.Stock);
            keys.Descending(item => item.Id);
        }, cancellationToken: Ct);

        AssertIds([6, 4], first.Items.Select(item => item.Id));
        AssertIds([2, 5], next.Items.Select(item => item.Id));
        AssertIds([6, 4], previous.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task Composite_string_keyset_follows_each_servers_collation()
    {
        await SeedAsync(Seed.Items);
        var items = Host().UnitOfWork.GetRepository<Item, int>();
        var expected = await items.GetQueryable().OrderBy(item => item.Name).ThenBy(item => item.Id)
            .Select(item => item.Id).ToListAsync(Ct);
        var walked = new List<int>();
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < expected.Count; pageNumber++)
        {
            var page = await items.GetKeysetPagedAsync(2, cursor, null,
                keys => keys.Ascending(item => item.Name), cancellationToken: Ct);
            walked.AddRange(page.Items.Select(item => item.Id));
            if (!page.HasNext) break;
            cursor = page.LastCursor;
        }

        AssertIds(expected.ToArray(), walked);
    }

    [Fact]
    public async Task MaxBy_and_MinBy_skip_null_values_on_every_server()
    {
        // PostgreSQL sorts NULL last ascending, SQL Server first: without skipping NULL the answers would differ
        await SeedAsync(db =>
        {
            db.Items.Add(new Item { Id = 1, Name = "a", ReleasedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), CreatedAt = Seed.CreatedAt });
            db.Items.Add(new Item { Id = 2, Name = "b", ReleasedAt = null, Description = null, CreatedAt = Seed.CreatedAt });
            db.Items.Add(new Item { Id = 3, Name = "c", ReleasedAt = new DateTime(2030, 1, 3, 0, 0, 0, DateTimeKind.Utc), Description = "z", CreatedAt = Seed.CreatedAt });
        });
        var items = Host().UnitOfWork.GetRepository<Item, int>();

        Assert.Equal(3, (await items.MaxByAsync(i => i.ReleasedAt, cancellationToken: Ct))!.Id);
        Assert.Equal(1, (await items.MinByAsync(i => i.ReleasedAt, cancellationToken: Ct))!.Id);
        Assert.Equal(3, (await items.MinByAsync(i => i.Description, cancellationToken: Ct))!.Id);
        Assert.Equal(3, (await items.MaxByAsync(i => i.Description, cancellationToken: Ct))!.Id);
    }

    [Fact]
    public async Task Decimal_and_DateTime_keyset_walks_follow_the_server_order()
    {
        await SeedAsync(db =>
        {
            for (var id = 1; id <= 9; id++)
                db.Items.Add(new Item
                {
                    Id = id, Name = $"N{id}", Price = id % 3 * 10.25m,
                    CreatedAt = Seed.CreatedAt.AddTicks(id % 4 * 10), // sub-millisecond ticks: precision differences show
                });
        });
        var items = Host().UnitOfWork.GetRepository<Item, int>();
        var expected = await NewContext().Items.OrderByDescending(i => i.Price).ThenBy(i => i.CreatedAt).ThenBy(i => i.Id)
            .Select(i => i.Id).ToListAsync(Ct);

        var walked = new List<int>();
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < expected.Count; pageNumber++)
        {
            var page = await items.GetKeysetPagedAsync(2, cursor, null,
                keys => keys.Descending(i => i.Price).Ascending(i => i.CreatedAt), cancellationToken: Ct);
            walked.AddRange(page.Items.Select(i => i.Id));
            if (!page.HasNext) break;
            cursor = page.LastCursor;
        }

        AssertIds(expected.ToArray(), walked);
    }

    [Fact]
    public async Task Guid_keyset_follows_the_servers_uniqueidentifier_or_uuid_order()
    {
        // .NET (Guid.CompareTo) and PostgreSQL (uuid) compare from the first byte; SQL Server (uniqueidentifier)
        // compares the last group first. Keyset paging translates to the server's comparison, so a walk follows the
        // server's ORDER BY on both - which on SQL Server is not the .NET order.
        Guid[] ids =
        [
            Guid.Parse("01000000-0000-0000-0000-000000000000"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("02000000-0000-0000-0000-000000000003"),
            Guid.Parse("00000000-0000-0000-0100-000000000000")
        ];
        await SeedAsync(db =>
        {
            for (var i = 0; i < ids.Length; i++)
                db.Orders.Add(new Order(ids[i]) { Number = $"G-{i}" });
        });
        var orders = Host().UnitOfWork.GetRepository<Order, Guid>();

        var walked = new List<Guid>();
        string? cursor = null;
        for (var pageNumber = 0; pageNumber <= ids.Length; pageNumber++)
        {
            var page = await orders.GetKeysetPagedAsync(2, cursor, null, keys => keys.Ascending(o => o.Id), cancellationToken: Ct);
            walked.AddRange(page.Items.Select(o => o.Id));
            if (!page.HasNext) break;
            cursor = page.LastCursor;
        }

        var serverOrder = await NewContext().Orders.OrderBy(o => o.Id).Select(o => o.Id).ToListAsync(Ct);
        AssertIds(serverOrder.ToArray(), walked);
        AssertIds(Server.OrderAsServer(ids).ToArray(), walked);
        // pinned: whether the server order is the .NET order is a provider difference
        Assert.Equal(Server is PostgresServer, walked.SequenceEqual(ids.Order()));

        // backward from the fourth row: the two rows before it, in the server's order
        var firstFour = await orders.GetKeysetPagedAsync(4, null, null, keys => keys.Ascending(o => o.Id), cancellationToken: Ct);
        var back = await orders.GetKeysetPagedAsync(2, null, firstFour.LastCursor, keys => keys.Ascending(o => o.Id), cancellationToken: Ct);
        AssertIds(walked.Skip(1).Take(2).ToArray(), back.Items.Select(o => o.Id));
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
