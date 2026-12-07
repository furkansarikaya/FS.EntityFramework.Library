using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.Tests.Events;

/// <summary>DomainEventDispatchOptions: dispatch passes, post-save handlers and their transaction rules.</summary>
public sealed class DomainEventPolicyTests
{
    private static TestHarness Host(Action<IDomainEventsConfigurationBuilder> handlers,
        Action<DomainEventDispatchOptions>? options = null, Action<IServiceCollection>? services = null)
    {
        var host = TestHost.Build(b =>
        {
            var events = options == null ? b.WithDomainEvents() : b.WithDomainEvents(options);
            handlers(events.UsingDefaultDispatcher());
            events.Complete();
        }, services);
        Seed.Products(host.FreshContext()); // order lines reference products 1 and 2
        return host;
    }

    private static Order NewOrder(string number)
    {
        var order = new Order(Guid.Parse("00000000-0000-7000-8000-0000000000c1")) { Number = number };
        order.Place();
        return order;
    }

    [Fact]
    public void Defaults_run_handlers_one_after_another_and_isolate_failures()
    {
        var options = new DomainEventDispatchOptions();

        Assert.False(options.RunHandlersInParallel); // handlers share the scoped context: sequential by default
        Assert.Equal(DomainEventHandlerErrorBehavior.Isolate, options.OnHandlerError);
        Assert.False(options.OrderHandlersByTypeName);
        Assert.Equal(1, options.MaxDispatchPasses);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxDispatchPasses = 0);
    }

    [Fact]
    public async Task With_one_pass_events_raised_by_handlers_wait_for_the_next_save()
    {
        using var host = Host(e => e.WithHandler<OrderPlaced, ChainingOrderPlacedHandler>().WithHandler<OrderLineAdded, OrderLineAddedHandler>());
        var order = NewOrder("P-1");
        host.Db.Orders.Add(order);

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["placed:P-1"], host.Events.Entries);
        Assert.IsType<OrderLineAdded>(Assert.Single(order.DomainEvents));

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["placed:P-1", "line:1x7"], host.Events.Entries);
    }

    [Fact]
    public async Task More_passes_dispatch_events_raised_by_handlers_in_the_same_save()
    {
        using var host = Host(e => e.WithHandler<OrderPlaced, ChainingOrderPlacedHandler>().WithHandler<OrderLineAdded, OrderLineAddedHandler>(),
            o => o.MaxDispatchPasses = 2);
        var order = NewOrder("P-2");
        host.Db.Orders.Add(order);

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["placed:P-2", "line:1x7"], host.Events.Entries);
        Assert.Empty(order.DomainEvents);
        Assert.Equal(1, await host.FreshContext().OrderLines.CountAsync(Ct)); // the line the handler added was written too
    }

    [Fact]
    public async Task A_handler_cycle_fails_the_save_after_the_last_pass_and_writes_nothing()
    {
        using var host = Host(e => e.WithHandler<OrderPlaced, CyclingOrderPlacedHandler>(), o => o.MaxDispatchPasses = 3);
        var order = NewOrder("P-3");
        host.Db.Orders.Add(order);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Contains("after 3 dispatch passes", exception.Message);
        Assert.Contains(nameof(OrderPlaced), exception.Message);
        Assert.Equal(["cycle", "cycle", "cycle"], host.Events.Entries);
        Assert.IsType<OrderPlaced>(Assert.Single(order.DomainEvents));
        Assert.Equal(0, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Fact]
    public void Sync_save_still_refuses_handled_events_before_any_pass_changes_anything()
    {
        using var host = Host(e => e.WithHandler<OrderPlaced, ChainingOrderPlacedHandler>(), o => o.MaxDispatchPasses = 3);
        var order = NewOrder("P-4");
        host.Db.Orders.Add(order);

        Assert.Throws<InvalidOperationException>(() => host.Db.SaveChanges());

        Assert.Empty(host.Events.Entries);
        Assert.Single(order.DomainEvents);
        Assert.Empty(order.Lines);
    }

    [Fact]
    public void Sync_save_runs_the_passes_of_a_synchronous_dispatcher()
    {
        using var host = TestHost.Build(b => b.WithDomainEvents(o => o.MaxDispatchPasses = 2).UsingCustomDispatcher<ChainingSyncDispatcher>().Complete());
        Seed.Products(host.FreshContext());
        var order = NewOrder("P-5");
        host.Db.Orders.Add(order);

        host.Db.SaveChanges();

        Assert.Equal(["sync:OrderPlaced", "sync:OrderLineAdded"], host.Events.Entries);
        Assert.Empty(order.DomainEvents);
        Assert.Equal(1, host.FreshContext().OrderLines.Count());
    }

    [Fact]
    public async Task Post_save_handlers_run_after_the_rows_are_committed_for_every_pass()
    {
        using var host = Host(e => e.WithHandler<OrderPlaced, ChainingOrderPlacedHandler>()
                .WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>()
                .WithPostSaveHandler<OrderLineAdded, PostSaveOrderLineAddedHandler>(),
            o => o.MaxDispatchPasses = 2);
        host.Db.Orders.Add(NewOrder("S-1"));

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["placed:S-1", "after:S-1:1", "after-line:1x7"], host.Events.Entries);

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(3, host.Events.Entries.Count); // never twice
    }

    [Fact]
    public async Task Post_save_handlers_do_not_run_when_the_save_fails()
    {
        using var host = Host(e => e.WithHandler<OrderPlaced, FailingSyncOrderPlacedHandler>()
                .WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>(),
            o => o.OnHandlerError = DomainEventHandlerErrorBehavior.Propagate);
        host.Db.Orders.Add(NewOrder("S-2"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal(["failing-sync"], host.Events.Entries);
    }

    [Fact]
    public async Task Post_save_handlers_of_a_failed_save_are_not_run_by_the_next_one()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var order = NewOrder("S-3");
        await using (var conflict = host.FreshContext())
        {
            conflict.Orders.Add(new Order(order.Id) { Number = "first" });
            await conflict.SaveChangesAsync(Ct);
        }
        host.Db.Orders.Add(order);

        await Assert.ThrowsAsync<DbUpdateException>(() => host.Db.SaveChangesAsync(Ct)); // primary key violation
        host.Db.ChangeTracker.Clear();
        host.Db.Products.Add(new Product { Id = 77, Name = "unrelated" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Empty(host.Events.Entries);
    }

    [Fact]
    public async Task A_failing_post_save_handler_is_isolated_logged_and_counted()
    {
        var logs = new LogCapture();
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, FailingPostSaveOrderPlacedHandler>()
                .WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>(),
            o => o.OnHandlerError = DomainEventHandlerErrorBehavior.Propagate,
            s => s.AddSingleton<ILoggerProvider>(logs));
        host.Db.Orders.Add(NewOrder("S-4"));

        await host.Db.SaveChangesAsync(Ct); // committed: the failure does not reach the caller

        Assert.Contains("after:S-4:1", host.Events.Entries);
        Assert.Contains("after-failing", host.Events.Entries);
        var error = Assert.Single(logs.Errors<DomainEventDispatcher>());
        Assert.Equal("post-save failure", error.Exception!.Message);
    }

    [Fact]
    public async Task In_a_unit_of_work_transaction_post_save_handlers_wait_for_the_commit()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var uow = host.UnitOfWork;
        await uow.BeginTransactionAsync(Ct);
        host.Db.Orders.Add(NewOrder("T-1"));

        await host.Db.SaveChangesAsync(Ct);
        Assert.Empty(host.Events.Entries);

        await uow.CommitTransactionAsync(Ct);
        Assert.Equal(["after:T-1:1"], host.Events.Entries);
    }

    [Fact]
    public async Task A_rolled_back_transaction_discards_the_post_save_events()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var uow = host.UnitOfWork;
        await uow.BeginTransactionAsync(Ct);
        host.Db.Orders.Add(NewOrder("T-2"));
        await host.Db.SaveChangesAsync(Ct);

        await uow.RollbackTransactionAsync(Ct);
        await uow.BeginTransactionAsync(Ct);
        await uow.CommitTransactionAsync(Ct);

        Assert.Empty(host.Events.Entries);
        Assert.Equal(0, await host.FreshContext().Orders.CountAsync(Ct));
    }

    private static Order PlacedOrder(string number, int n)
    {
        var order = new Order(Guid.Parse($"00000000-0000-7000-8000-0000000001{n:x2}")) { Number = number };
        order.Place();
        return order;
    }

    [Fact]
    public async Task With_a_transaction_of_the_application_the_application_completes_the_post_save_events()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var db = host.Db;

        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            db.Orders.Add(PlacedOrder("T-3", 1));
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
            Assert.Empty(host.Events.Entries);

            await db.DispatchPostSaveDomainEventsAsync(transaction, Ct);
            await db.DispatchPostSaveDomainEventsAsync(transaction, Ct); // once
        }
        Assert.Equal(["after:T-3:1"], host.Events.Entries);

        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            db.Orders.Add(PlacedOrder("T-4", 2));
            await db.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct);
            Assert.Equal(1, db.DiscardPostSaveDomainEvents(transaction));
            await db.DispatchPostSaveDomainEventsAsync(transaction, Ct);
        }

        Assert.Single(host.Events.Entries);
    }

    [Fact]
    public async Task Two_saves_in_one_unit_of_work_transaction_run_their_post_save_handlers_after_the_commit()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        await host.UnitOfWork.BeginTransactionAsync(Ct);
        host.Db.Orders.Add(PlacedOrder("A", 3));
        await host.Db.SaveChangesAsync(Ct);
        host.Db.Orders.Add(PlacedOrder("B", 4));
        await host.Db.SaveChangesAsync(Ct);
        Assert.Empty(host.Events.Entries);

        await host.UnitOfWork.CommitTransactionAsync(Ct);

        Assert.Equal(["after:A:1", "after:B:1"], host.Events.Entries.Order());
    }

    [Fact]
    public async Task Events_of_a_rolled_back_application_transaction_never_run_on_a_later_commit()
    {
        // Regression: held events were not tied to their transaction; the next unit of work commit ran them
        var logs = new LogCapture();
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>(),
            services: s => s.AddSingleton<ILoggerProvider>(logs));
        var db = host.Db;
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            db.Orders.Add(PlacedOrder("ROLLED", 5));
            await db.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct); // no DiscardPostSaveDomainEvents
        }
        db.ChangeTracker.Clear();

        await host.UnitOfWork.BeginTransactionAsync(Ct);
        db.Orders.Add(PlacedOrder("OK", 6));
        await db.SaveChangesAsync(Ct);
        await host.UnitOfWork.CommitTransactionAsync(Ct);

        Assert.Equal(["after:OK:1"], host.Events.Entries);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Discarded 1 post-save"));
    }

    [Fact]
    public async Task Events_of_an_implicitly_rolled_back_transaction_never_run()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var db = host.Db;

        async Task Failing()
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            db.Orders.Add(PlacedOrder("LOST", 7));
            await db.SaveChangesAsync(Ct);
            throw new InvalidOperationException("business failure"); // disposed without commit: rolled back
        }

        await Assert.ThrowsAsync<InvalidOperationException>(Failing);
        db.ChangeTracker.Clear();
        db.Orders.Add(PlacedOrder("NEXT", 8));
        await db.SaveChangesAsync(Ct); // no transaction: its own handlers run, the held ones are dropped

        Assert.Equal(["after:NEXT:1"], host.Events.Entries);
        Assert.Equal(1, await host.FreshContext().Orders.CountAsync(Ct));
    }

    // ===== post-save events follow unaccepted changes (execution strategy retry pattern) =====

    private static async Task SaveUnacceptedAndRollBackAsync(TestDbContext db)
    {
        await using var attempt = await db.Database.BeginTransactionAsync(Ct);
        await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
        await attempt.RollbackAsync(Ct); // transient failure before the commit
    }

    [Fact]
    public async Task A_retry_in_a_new_transaction_runs_the_post_save_handlers_of_the_committed_attempt_once()
    {
        // Regression: the first attempt's events were held for its (rolled back) transaction and discarded; the
        // second attempt had no events left (dispatched by the first), so the committed order never reached a handler
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var db = host.Db;
        db.Orders.Add(PlacedOrder("RETRY", 20));

        await SaveUnacceptedAndRollBackAsync(db);
        await SaveUnacceptedAndRollBackAsync(db); // a second failed attempt
        await using (var final = await db.Database.BeginTransactionAsync(Ct))
        {
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
            await final.CommitAsync(Ct);
            db.ChangeTracker.AcceptAllChanges();
            await db.DispatchPostSaveDomainEventsAsync(final, Ct);
            await db.DispatchPostSaveDomainEventsAsync(final, Ct);
        }

        Assert.Equal(1, await host.FreshContext().Orders.CountAsync(Ct));
        Assert.Equal(["after:RETRY:1"], host.Events.Entries);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("accept")]
    public async Task Unaccepted_changes_given_up_after_a_rollback_drop_their_post_save_events(string giveUp)
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var db = host.Db;
        db.Orders.Add(PlacedOrder("GIVEN-UP", 21));
        await SaveUnacceptedAndRollBackAsync(db);

        if (giveUp == "clear")
            db.ChangeTracker.Clear();
        else
            db.ChangeTracker.AcceptAllChanges(); // claims the rows were written: they were not, nothing is retried

        db.Orders.Add(PlacedOrder("OTHER", 22));
        await db.SaveChangesAsync(Ct);

        Assert.Equal(["after:OTHER:1"], host.Events.Entries);
    }

    [Fact]
    public async Task Unaccepted_changes_written_by_a_different_save_take_their_post_save_events_along()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var db = host.Db;
        db.Orders.Add(PlacedOrder("PENDING", 23));
        await SaveUnacceptedAndRollBackAsync(db);

        db.Orders.Add(PlacedOrder("NEW", 24));
        await db.SaveChangesAsync(Ct); // no transaction: writes both orders and runs the handlers of both

        Assert.Equal(["after:NEW:1", "after:PENDING:1"], host.Events.Entries.Order());
        Assert.Equal(2, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Theory]
    [InlineData("detach")]
    [InlineData("unchanged")]
    public async Task Only_the_events_whose_entity_is_still_pending_are_taken_over(string giveUp)
    {
        // Regression: the carry decision was per group, so an order given up by the application still ran its handler
        // because another change of the same save was retried
        var logs = new LogCapture();
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>(),
            services: s => s.AddSingleton<ILoggerProvider>(logs));
        var db = host.Db;
        var givenUp = PlacedOrder("GHOST", 26);
        var kept = PlacedOrder("KEPT", 27);
        db.Orders.AddRange(givenUp, kept);
        await SaveUnacceptedAndRollBackAsync(db);

        db.Entry(givenUp).State = giveUp == "detach" ? EntityState.Detached : EntityState.Unchanged;
        await using (var retry = await db.Database.BeginTransactionAsync(Ct))
        {
            await db.SaveChangesAsync(Ct);
            await retry.CommitAsync(Ct);
            await db.DispatchPostSaveDomainEventsAsync(retry, Ct);
        }

        Assert.Equal(["KEPT"], await host.FreshContext().Orders.Select(o => o.Number).ToListAsync(Ct));
        Assert.Equal(["after:KEPT:1"], host.Events.Entries);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Discarded 1 post-save"));
    }

    [Fact]
    public async Task A_synchronous_save_refuses_to_take_over_post_save_events_and_changes_nothing()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var db = host.Db;
        db.Orders.Add(PlacedOrder("SYNC", 28));
        await SaveUnacceptedAndRollBackAsync(db);

        var exception = Assert.Throws<InvalidOperationException>(() => db.SaveChanges());

        Assert.Contains("SaveChangesAsync()", exception.Message);
        Assert.Equal(0, await host.FreshContext().Orders.CountAsync(Ct));
        await db.SaveChangesAsync(Ct); // the asynchronous retry takes them over
        Assert.Equal(["after:SYNC:1"], host.Events.Entries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ambient_events_are_marked_on_commit_and_dropped_on_abort(bool commit)
    {
        // The ambient path in isolation (SQLite cannot enlist in a TransactionScope; the integration suite covers it
        // end to end): the TransactionCompleted handler decides
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var db = host.Db;
        var order = PlacedOrder("AMBIENT", 25);
        PostSaveDomainEvents.TransactionKey key;
        using (var transaction = new System.Transactions.CommittableTransaction())
        {
            var previous = System.Transactions.Transaction.Current;
            System.Transactions.Transaction.Current = transaction;
            try
            {
                key = PostSaveDomainEvents.CurrentTransaction(db)!.Value;
                PostSaveDomainEvents.Defer(db, key, [.. order.DomainEvents]);
                Assert.Equal(transaction.TransactionInformation.LocalIdentifier, key.AmbientTransaction);
            }
            finally
            {
                System.Transactions.Transaction.Current = previous;
            }

            if (commit)
                transaction.Commit();
            else
                transaction.Rollback();
        }

        await db.DispatchPostSaveDomainEventsAsync(Ct);
        await db.DispatchPostSaveDomainEventsAsync(Ct);

        Assert.Equal(commit ? ["after:AMBIENT:0"] : [], host.Events.Entries);
        Assert.Null(PostSaveDomainEvents.Take(db, key));
    }

    [Fact]
    public async Task A_unit_of_work_commit_runs_only_the_events_of_its_own_transaction()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        var db = host.Db;
        var application = await db.Database.BeginTransactionAsync(Ct);
        db.Orders.Add(PlacedOrder("APP", 9));
        await db.SaveChangesAsync(Ct);
        await application.CommitAsync(Ct);

        // the application did not dispatch yet; a unit of work transaction of the same context starts: the held
        // events belong to a transaction that ended, so they are dropped, not run on this commit
        await host.UnitOfWork.BeginTransactionAsync(Ct);
        await host.UnitOfWork.CommitTransactionAsync(Ct);
        await db.DispatchPostSaveDomainEventsAsync(application, Ct);
        await application.DisposeAsync();

        Assert.Empty(host.Events.Entries);
    }

    [Fact]
    public async Task Sync_save_refuses_an_event_that_has_only_a_post_save_handler()
    {
        using var host = Host(e => e.WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>());
        host.Db.Orders.Add(NewOrder("Y-1"));

        var exception = Assert.Throws<InvalidOperationException>(() => host.Db.SaveChanges());

        Assert.Contains(nameof(PostSaveOrderPlacedHandler), exception.Message);
        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["after:Y-1:1"], host.Events.Entries);
    }

    [Fact]
    public async Task Propagated_failures_are_counted_but_not_logged()
    {
        var logs = new LogCapture();
        using var host = TestHost.Build(b => b
                .WithMetrics()
                .WithDomainEvents(o => o.OnHandlerError = DomainEventHandlerErrorBehavior.Propagate)
                .UsingDefaultDispatcher().WithHandler<OrderPlaced, FailingAsyncOrderPlacedHandler>().Complete(),
            s => s.AddSingleton<ILoggerProvider>(logs));
        using var metrics = new MetricsCollector(host.Root.GetRequiredService<FSEntityFrameworkMetrics>());
        host.Db.Orders.Add(NewOrder("M-1"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal("async handler failure", exception.Message);
        Assert.Equal(1, metrics.Sum("fs.efcore.domain_event.handler.errors"));
        Assert.Empty(logs.Errors<DomainEventDispatcher>());
    }

    [Fact]
    public async Task With_propagation_a_handler_that_cannot_be_resolved_fails_the_save()
    {
        var logs = new LogCapture();
        using var host = TestHost.Build(b => b
                .WithMetrics()
                .WithDomainEvents(o => o.OnHandlerError = DomainEventHandlerErrorBehavior.Propagate)
                .UsingDefaultDispatcher().Complete(),
            s => s.AddSingleton<ILoggerProvider>(logs)
                .AddScoped<IDomainEventHandler<OrderPlaced>>(_ => throw new InvalidOperationException("handler constructor failed")));
        using var metrics = new MetricsCollector(host.Root.GetRequiredService<FSEntityFrameworkMetrics>());
        host.Db.Orders.Add(NewOrder("M-3"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal("handler constructor failed", exception.GetBaseException().Message);
        Assert.Equal(1, metrics.Sum("fs.efcore.domain_event.handler.errors"));
        Assert.Empty(logs.Errors<DomainEventDispatcher>());
        Assert.Equal(0, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Fact]
    public async Task Parallel_propagation_lets_started_handlers_finish_before_throwing()
    {
        using var host = Host(e => e.WithHandler<OrderPlaced, OrderPlacedHandler>().WithHandler<OrderPlaced, FailingSyncOrderPlacedHandler>(),
            o =>
            {
                o.OnHandlerError = DomainEventHandlerErrorBehavior.Propagate;
                o.RunHandlersInParallel = true;
            });
        var gate = new DispatchGate();
        host.Root.GetRequiredService<GateHolder>().Gate = gate;
        host.Db.Orders.Add(NewOrder("M-2"));

        var save = host.Db.SaveChangesAsync(Ct);
        await gate.Started.Task;
        Assert.False(save.IsCompleted); // the failure waits for the started handler
        gate.Release.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => save);
        Assert.Equal(["placed-started", "failing-sync", "placed:M-2"], host.Events.Entries);
    }
}
