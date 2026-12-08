using System.Transactions;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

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

        var id = await uow.ExecuteInTransactionAsync(async token =>
        {
            await logs.AddAsync(new LogEntry { Id = 1, Level = "kept" }, saveChanges: true, token);
            return 1;
        }, Ct);
        Assert.Equal(1, id);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync<int>(async token =>
        {
            await logs.AddAsync(new LogEntry { Id = 2, Level = "discarded" }, saveChanges: true, token);
            throw new InvalidOperationException("business failure");
        }, Ct));
        Assert.Equal("business failure", failure.Message);

        AssertIds([1], await host.FreshContext().LogEntries.Select(l => l.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransaction_works_with_a_retrying_execution_strategy_and_retries_the_operation()
    {
        // Regression: a retrying strategy (EnableRetryOnFailure) refused the transaction that ExecuteInTransactionAsync
        // began. The strategy here retries a test exception without waiting; provider-agnostic (ReplaceService).
        var host = Host(services: s => s.ConfigureDbContext<IntegrationDbContext>((_, o) =>
            o.ReplaceService<IExecutionStrategyFactory, ProbeRetryingStrategyFactory>()));
        var uow = host.UnitOfWork;
        var attempts = 0;

        var id = await uow.ExecuteInTransactionAsync(async token =>
        {
            attempts++;
            await uow.GetRepository<LogEntry, int>().AddAsync(new LogEntry { Id = attempts, Level = "retry" }, saveChanges: true, token);
            if (attempts == 1)
                throw new ProbeTransientException(); // rolled back on the server, then the operation runs again
            return attempts;
        }, Ct);

        Assert.Equal(2, id);
        AssertIds([2], await host.FreshContext().LogEntries.Select(l => l.Id).ToListAsync(Ct));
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

    [Fact]
    public async Task Post_save_handlers_run_after_the_commit_of_a_unit_of_work_transaction()
    {
        var host = Host(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>()
            .Complete());
        await host.UnitOfWork.BeginTransactionAsync(Ct);
        var order = new Order { Number = "P-1" };
        order.Place();
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);
        Assert.Empty(host.Events.Entries);

        await host.UnitOfWork.CommitTransactionAsync(Ct);

        Assert.Equal(["after:P-1:row-visible=True"], host.Events.Entries); // another connection sees the row
    }

    [Fact]
    public async Task In_a_TransactionScope_post_save_events_follow_its_outcome()
    {
        var host = Host(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>()
            .Complete());
        var db = host.Db;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var aborted = new Order { Number = "P-ABORTED" };
            aborted.Place();
            db.Orders.Add(aborted);
            await db.SaveChangesAsync(Ct);
        } // not completed: rolled back, its events are dropped
        db.ChangeTracker.Clear();
        await db.DispatchPostSaveDomainEventsAsync(Ct);
        Assert.Empty(host.Events.Entries);

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var committed = new Order { Number = "P-SCOPED" };
            committed.Place();
            db.Orders.Add(committed);
            await db.SaveChangesAsync(Ct);
            scope.Complete();
        }
        Assert.Empty(host.Events.Entries); // held until the application dispatches

        await db.DispatchPostSaveDomainEventsAsync(Ct);
        await db.DispatchPostSaveDomainEventsAsync(Ct); // once
        Assert.Equal(["after:P-SCOPED:row-visible=True"], host.Events.Entries);
        Assert.Equal(["P-SCOPED"], await host.FreshContext().Orders.Select(o => o.Number).ToListAsync(Ct));
    }
}

public sealed class PostgresUnitOfWorkTests(DatabaseServers servers) : UnitOfWorkScenarios(servers.Postgres);

public sealed class SqlServerUnitOfWorkTests(DatabaseServers servers) : UnitOfWorkScenarios(servers.SqlServer);

public sealed class ProbeTransientException() : Exception("transient");

/// <summary>Retries <see cref="ProbeTransientException"/> up to three times, without waiting.</summary>
public sealed class ProbeRetryingStrategy(ExecutionStrategyDependencies dependencies)
    : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.Zero)
{
    protected override bool ShouldRetryOn(Exception exception) => exception is ProbeTransientException;

    protected override TimeSpan? GetNextDelay(Exception lastException) =>
        ExceptionsEncountered.Count <= MaxRetryCount ? TimeSpan.Zero : null;
}

public sealed class ProbeRetryingStrategyFactory(ExecutionStrategyDependencies dependencies) : IExecutionStrategyFactory
{
    public IExecutionStrategy Create() => new ProbeRetryingStrategy(dependencies);
}
