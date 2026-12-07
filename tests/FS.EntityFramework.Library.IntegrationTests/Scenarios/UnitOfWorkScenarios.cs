using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// UnitOfWork transactions (commit, rollback, ExecuteInTransactionAsync) and domain event dispatch on a real server.
/// Rows written inside an open transaction are never read from another connection: under SQL Server's default
/// READ COMMITTED (locking) such a read blocks until the transaction ends.
/// </summary>
public abstract class UnitOfWorkScenarios(DatabaseServer server) : ProviderTest(server)
{
    [Fact]
    public async Task Commit_makes_the_transaction_writes_visible()
    {
        var host = Host();
        var uow = host.UnitOfWork;
        var logs = uow.GetRepository<LogEntry, int>();

        await uow.BeginTransactionAsync(Ct);
        await logs.AddAsync(new LogEntry { Id = 1, Level = "a" }, saveChanges: true, Ct);
        await logs.AddAsync(new LogEntry { Id = 2, Level = "b" }, saveChanges: true, Ct);
        await uow.CommitTransactionAsync(Ct);

        AssertIds([1, 2], await host.FreshContext().LogEntries.OrderBy(l => l.Id).Select(l => l.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task Rollback_discards_saved_writes()
    {
        var host = Host();
        var uow = host.UnitOfWork;

        await uow.BeginTransactionAsync(Ct);
        await uow.GetRepository<LogEntry, int>().AddAsync(new LogEntry { Id = 1, Level = "a" }, saveChanges: true, Ct);
        await uow.RollbackTransactionAsync(Ct);

        Assert.False(await host.FreshContext().LogEntries.AnyAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransaction_commits_on_success_and_rolls_back_on_failure()
    {
        var host = Host();
        var uow = host.UnitOfWork;
        var logs = uow.GetRepository<LogEntry, int>();

        var id = await uow.ExecuteInTransactionAsync(async () =>
        {
            await logs.AddAsync(new LogEntry { Id = 1, Level = "kept" }, saveChanges: true, Ct);
            return 1;
        });
        Assert.Equal(1, id);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync<int>(async () =>
        {
            await logs.AddAsync(new LogEntry { Id = 2, Level = "discarded" }, saveChanges: true, Ct);
            throw new InvalidOperationException("business failure");
        }));
        Assert.Equal("business failure", failure.Message);

        AssertIds([1], await host.FreshContext().LogEntries.Select(l => l.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_failed_statement_inside_a_transaction_rolls_everything_back()
    {
        var host = Host();
        var uow = host.UnitOfWork;
        var logs = uow.GetRepository<LogEntry, int>();

        await uow.BeginTransactionAsync(Ct);
        await logs.AddAsync(new LogEntry { Id = 1, Level = "a" }, saveChanges: true, Ct);
        uow.DetachAllEntities();
        await Assert.ThrowsAsync<DbUpdateException>(() => logs.AddAsync(new LogEntry { Id = 1, Level = "duplicate" }, saveChanges: true, Ct));
        uow.DetachAllEntities();
        await uow.RollbackTransactionAsync(Ct);

        Assert.False(await host.FreshContext().LogEntries.AnyAsync(Ct));
    }

    [Fact]
    public async Task Domain_events_are_dispatched_during_the_save_before_the_rows_are_written()
    {
        await SeedAsync(Seed.Items);
        var host = Host(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<OrderPlaced, OrderPlacedHandler>()
            .WithHandler<OrderLineAdded, OrderLineAddedHandler>()
            .Complete());

        var order = new Order { Number = "E-1" };
        order.Place();
        order.AddLine(1, 2);
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        // The library dispatches in SavingChanges (documented): another connection does not see the order yet
        Assert.Equal(["placed:E-1:row-visible=False", "line:1x2"], host.Events.Entries);
        Assert.Empty(order.DomainEvents);
        var stored = await host.FreshContext().Orders.Include(o => o.Lines).SingleAsync(Ct);
        Assert.Equal(2, stored.Lines.Single().Quantity);
    }

    [Fact]
    public async Task A_failing_handler_is_isolated_and_the_save_still_writes()
    {
        var host = Host(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<OrderPlaced, FailingOrderPlacedHandler>()
            .WithHandler<OrderPlaced, OrderPlacedHandler>()
            .Complete());

        var order = new Order { Number = "F-1" };
        order.Place();
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct); // the library isolates handler exceptions (documented)

        Assert.Equal(["placed:F-1:row-visible=False"], host.Events.Entries);
        Assert.Equal("F-1", (await host.FreshContext().Orders.SingleAsync(Ct)).Number);
    }
}

public sealed class PostgresUnitOfWorkTests(DatabaseServers servers) : UnitOfWorkScenarios(servers.Postgres);

public sealed class SqlServerUnitOfWorkTests(DatabaseServers servers) : UnitOfWorkScenarios(servers.SqlServer);
