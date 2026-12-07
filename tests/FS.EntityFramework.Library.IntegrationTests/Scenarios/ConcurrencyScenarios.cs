using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// Optimistic concurrency. The library has no concurrency token of its own; it must work with the ones applications
/// map: the provider's native row version (SQL Server <c>rowversion</c>, PostgreSQL <c>xmin</c>) and
/// <see cref="FS.EntityFramework.Library.Common.AggregateRoot{TKey}.Version"/> mapped as a concurrency token.
/// </summary>
public abstract class ConcurrencyScenarios(DatabaseServer server) : ProviderTest(server)
{
    [Fact]
    public async Task Native_row_version_detects_a_lost_update_through_the_repository()
    {
        await SeedAsync(db => db.Tickets.Add(new Ticket { Id = 1, Title = "original" }));

        // Two requests (own scopes, own connections) read the same row without tracking, then both write it back
        var first = Host().UnitOfWork.GetRepository<Ticket, int>();
        var second = Host().UnitOfWork.GetRepository<Ticket, int>();
        var fresh = (await first.GetByIdAsync(1, cancellationToken: Ct))!;
        var stale = (await second.GetByIdAsync(1, cancellationToken: Ct))!;

        fresh.Title = "first wins";
        await first.UpdateAsync(fresh, saveChanges: true, Ct);

        stale.Title = "second loses";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.UpdateAsync(stale, saveChanges: true, Ct));

        await using var db = NewContext();
        Assert.Equal("first wins", (await db.Tickets.SingleAsync(Ct)).Title);
    }

    [Fact]
    public async Task AggregateRoot_version_as_concurrency_token_detects_a_concurrent_change()
    {
        var id = Guid.Parse("0190d000-0000-7000-8000-00000000000d");
        await SeedAsync(db => db.Orders.Add(new Order(id) { Number = "V-1" }));

        var a = Host().Db;
        var b = Host().Db;
        var orderA = await a.Orders.SingleAsync(Ct);
        var orderB = await b.Orders.SingleAsync(Ct);

        orderA.Place(); // raises an event: Version 1 -> 2
        await a.SaveChangesAsync(Ct);

        orderB.Place(); // also 1 -> 2, but the stored version is 2 now
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync(Ct));

        await using var db = NewContext();
        Assert.Equal(2, (await db.Orders.SingleAsync(Ct)).Version);
    }

    [Fact]
    public async Task WithOptimisticConcurrency_versions_plain_writes_and_translates_the_conflict()
    {
        var id = Guid.Parse("0190d000-0000-7000-8000-00000000000e");
        await SeedAsync(db => db.Orders.Add(new Order(id) { Number = "V-1" }));

        var a = Host(b => b.WithOptimisticConcurrency()).Db;
        var b = Host(b => b.WithOptimisticConcurrency()).Db;
        var orderA = await a.Orders.SingleAsync(Ct);
        var orderB = await b.Orders.SingleAsync(Ct);

        orderA.Number = "V-2"; // no domain event: the library sets Version 1 -> 2
        await a.SaveChangesAsync(Ct);
        Assert.Equal(2, orderA.Version);

        orderB.Number = "V-stale";
        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => b.SaveChangesAsync(Ct));
        Assert.Equal(id, conflict.Id);
        Assert.IsType<DbUpdateConcurrencyException>(conflict.InnerException);

        await using var db = NewContext();
        var stored = await db.Orders.SingleAsync(Ct);
        Assert.Equal(("V-2", 2L), (stored.Number, stored.Version));
    }

    [Fact]
    public async Task Set_based_update_increments_aggregate_version_so_stale_saves_conflict()
    {
        var id = Guid.Parse("0190d000-0000-7000-8000-00000000000f");
        await SeedAsync(db => db.Orders.Add(new Order(id) { Number = "V-1" }));
        var staleDb = Host(b => b.WithOptimisticConcurrency()).Db;
        var stale = await staleDb.Orders.SingleAsync(Ct);

        var repository = Host().UnitOfWork.GetRepository<Order, Guid>();
        Assert.Equal(1, await repository.ExecuteUpdateWhereAsync(o => o.Id == id,
            setters => setters.SetProperty(o => o.Number, "V-bulk"), cancellationToken: Ct));

        stale.Number = "stale";
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => staleDb.SaveChangesAsync(Ct));
        await using var fresh = NewContext();
        Assert.Equal(2L, (await fresh.Orders.SingleAsync(Ct)).Version);
    }
}

public sealed class PostgresConcurrencyTests(DatabaseServers servers) : ConcurrencyScenarios(servers.Postgres);

public sealed class SqlServerConcurrencyTests(DatabaseServers servers) : ConcurrencyScenarios(servers.SqlServer);
