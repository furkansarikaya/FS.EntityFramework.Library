using System.Text.Json;
using System.Text.Json.Serialization;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Outbox;

/// <summary>Dispatcher that throws on its first call (a custom dispatcher that propagates handler failures).</summary>
public sealed class FailingOnceDispatcher(FailOnce state) : IDomainEventDispatcher
{
    public Task DispatchAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) =>
        Interlocked.Increment(ref state.Calls) == 1
            ? throw new InvalidOperationException("handler failed (propagating dispatcher)")
            : Task.CompletedTask;
}

public sealed class FailOnce
{
    public int Calls;
}

public sealed class SourceGeneratedEvent(Guid accountId) : DomainEvent(TestHost.Start.UtcDateTime), IIntegrationEvent
{
    public Guid AccountId { get; } = accountId;
}

[JsonSerializable(typeof(SourceGeneratedEvent))]
public partial class OutboxJsonContext : JsonSerializerContext;

/// <summary>Failed saves and dispatches, retries, backoff, claims without result, requeue.</summary>
public sealed class OutboxRetryTests
{
    // ===== write side: failures and retries =====

    [Fact]
    public async Task A_dispatch_that_throws_does_not_lose_the_event_and_the_retry_writes_it_once()
    {
        // Regression: the event interceptor clears the events before dispatching; the outbox took them only after the
        // dispatch, so the retried save committed the business data without its outbox row
        using var host = OutboxTestHost.Build(
            b => b.WithDomainEvents().UsingCustomDispatcher<FailingOnceDispatcher>().Complete(),
            s => s.AddSingleton<FailOnce>());
        var account = new Account { Name = "r1" };
        account.Open();
        host.Db.Accounts.Add(account);

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(1, await host.FreshContext().Accounts.CountAsync(Ct));
        Assert.Equal([OutboxTestHost.OpenedKey], (await host.MessagesAsync()).Select(m => m.Type));
    }

    [Fact]
    public async Task A_missing_type_key_with_domain_events_leaves_entities_and_events_untouched()
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<AccountOpened, AccountOpenedHandler>()
            .Complete());
        var account = new Account { Name = "r2" };
        account.Open();
        account.Raise(new UnregisteredEvent(1));
        host.Db.Accounts.Add(account);

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal(2, account.DomainEvents.Count); // nothing dispatched, nothing cleared
        Assert.Empty(host.Events.Entries);
        Assert.Empty(host.Db.ChangeTracker.Entries<OutboxMessage>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_database_save_keeps_the_rows_and_the_retry_writes_them_once(bool async)
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher().Complete());
        var account = new Account { Name = null! }; // NOT NULL violation
        account.Open();
        account.Deposit(1);
        host.Db.Accounts.Add(account);

        if (async)
            await Assert.ThrowsAsync<DbUpdateException>(() => host.Db.SaveChangesAsync(Ct));
        else
            Assert.Throws<DbUpdateException>(() => host.Db.SaveChanges());
        account.Name = "fixed";
        if (async)
            await host.Db.SaveChangesAsync(Ct);
        else
            host.Db.SaveChanges();

        Assert.Equal([OutboxTestHost.OpenedKey, OutboxTestHost.DepositedKey], (await host.MessagesAsync()).Select(m => m.Type));
    }

    [Fact]
    public async Task An_event_whose_row_left_the_change_tracker_is_written_again()
    {
        // Regression: the failed save's row was remembered (or the event removed), so re-adding lost the event
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = null! }; // NOT NULL: the database rejects the save
        account.Open();
        host.Db.Accounts.Add(account);
        await Assert.ThrowsAsync<DbUpdateException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.Single(account.DomainEvents); // removed only after a successful save

        host.Db.ChangeTracker.Clear(); // drops the row (and the account)
        account.Name = "cleared";
        host.Db.Accounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Single(await host.MessagesAsync());
        Assert.Empty(account.DomainEvents);
    }

    [Fact]
    public async Task A_pooled_lease_does_not_carry_written_events_into_the_next_lease()
    {
        using var host = OutboxTestHost.Build(
            b => b.WithDomainEvents().UsingCustomDispatcher<FailingOnceDispatcher>().Complete(),
            s => s.AddSingleton<FailOnce>(), pooled: true);
        var account = new Account { Name = "pooled" };
        account.Open();
        using (var scope = host.Root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            db.Accounts.Add(account);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct)); // row Added, not saved
            Assert.Single(db.ChangeTracker.Entries<OutboxMessage>());
        }

        using (var scope = host.Root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            account.Raise(new AccountOpened(account.Id, account.Name)); // the failed dispatch cleared the events
            db.Accounts.Add(account);
            await db.SaveChangesAsync(Ct);
        }

        Assert.Single(await host.MessagesAsync());
    }

    [Fact]
    public async Task A_refused_synchronous_save_adds_no_row_and_dropping_the_aggregate_leaves_no_phantom()
    {
        // Regression: the refused sync save left an Added row; the app dropped the aggregate, the next save committed
        // a message without its business data
        using var host = OutboxTestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<AccountOpened, AccountOpenedHandler>().Complete());
        var account = new Account { Name = "phantom" };
        account.Open();
        host.Db.Accounts.Add(account);
        Assert.Throws<InvalidOperationException>(() => host.Db.SaveChanges());
        Assert.Empty(host.Db.ChangeTracker.Entries<OutboxMessage>()); // the guard refuses with nothing changed

        host.Db.Entry(account).State = EntityState.Detached;
        host.Db.LedgerEntries.Add(new LedgerEntry { Text = "other work" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(0, await host.FreshContext().Accounts.CountAsync(Ct));
        Assert.Empty(await host.MessagesAsync());
    }

    [Fact]
    public async Task A_row_left_by_a_failed_dispatch_is_dropped_with_its_aggregate()
    {
        using var host = OutboxTestHost.Build(
            b => b.WithDomainEvents().UsingCustomDispatcher<FailingOnceDispatcher>().Complete(),
            s => s.AddSingleton<FailOnce>());
        var account = new Account { Name = "dropped" };
        account.Open();
        host.Db.Accounts.Add(account);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.Single(host.Db.ChangeTracker.Entries<OutboxMessage>()); // kept for a retry
        // Regression: the dispatch cleared the event from the entity; with weakly held events a collection dropped the
        // entry and the row was never pruned (intermittent phantom). Collect deterministically.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        host.Db.Entry(account).State = EntityState.Detached;
        host.Db.LedgerEntries.Add(new LedgerEntry { Text = "other work" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Empty(await host.MessagesAsync());
        Assert.Empty(host.Db.ChangeTracker.Entries<OutboxMessage>());
    }

    [Fact]
    public async Task A_row_of_a_deleted_aggregate_is_still_written()
    {
        using var host = OutboxTestHost.Build();
        var account = await host.OpenAccountAsync("closing");
        account.Raise(new FundsDeposited(account.Id, 0, null));
        host.Db.Accounts.Remove(account); // still tracked (Deleted): its event is legitimate

        await host.Db.SaveChangesAsync(Ct);

        Assert.Contains(await host.MessagesAsync(), m => m.Type == OutboxTestHost.DepositedKey);
    }

    [Fact]
    public async Task SaveChanges_without_accepting_changes_behaves_like_the_business_rows()
    {
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = "unaccepted" };
        account.Open();
        host.Db.Accounts.Add(account);

        await host.Db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
        Assert.Single(host.Db.ChangeTracker.Entries<OutboxMessage>(), e => e.State == EntityState.Added);
        host.Db.ChangeTracker.AcceptAllChanges();
        await host.Db.SaveChangesAsync(Ct);

        Assert.Single(await host.MessagesAsync());
        Assert.Empty(account.DomainEvents);
    }

    [Fact]
    public async Task Unaccepted_rows_rolled_back_then_cleared_and_readded_write_the_event_once()
    {
        // SaveChanges(false) keeps the events on their entities while the rows are still Added: a rolled-back
        // transaction followed by Clear() and re-adding the aggregate must not lose the event
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = "rolled-back" };
        account.Open();
        host.Db.Accounts.Add(account);

        await using (var transaction = await host.Db.Database.BeginTransactionAsync(Ct))
        {
            await host.Db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
            await transaction.RollbackAsync(Ct);
        }

        Assert.Single(account.DomainEvents);
        host.Db.ChangeTracker.Clear();
        host.Db.Accounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(1, await host.FreshContext().Accounts.CountAsync(Ct));
        Assert.Single(await host.MessagesAsync());
        Assert.Empty(account.DomainEvents);
    }

    [Fact]
    public void DomainEvent_identity_round_trips_through_a_source_generated_context()
    {
        var raised = new SourceGeneratedEvent(Guid.CreateVersion7(TestHost.Start));
        var json = JsonSerializer.Serialize(raised, OutboxJsonContext.Default.SourceGeneratedEvent);
        var back = JsonSerializer.Deserialize(json, OutboxJsonContext.Default.SourceGeneratedEvent)!;

        Assert.Equal((raised.EventId, raised.OccurredOn, raised.AccountId), (back.EventId, back.OccurredOn, back.AccountId));
    }

    [Fact]
    public void ApplyOutbox_without_schema_uses_the_default_schema()
    {
        var builder = new ModelBuilder();
        builder.HasDefaultSchema("app");
        builder.ApplyOutbox();
        var entity = builder.FinalizeModel().FindEntityType(typeof(OutboxMessage))!;
        Assert.Equal(("OutboxMessages", "app"), (entity.GetTableName(), entity.GetSchema()));
    }

    // ===== processor: backoff, claims, requeue =====

    [Fact]
    public void The_default_retry_delay_doubles_up_to_five_minutes()
    {
        Assert.Equal(
            [2, 4, 8, 16, 32, 64, 128, 256, 300, 300],
            Enumerable.Range(1, 10).Select(n => OutboxOptions.DefaultRetryDelay(n).TotalSeconds));
        Assert.Equal(TimeSpan.FromMinutes(5), OutboxOptions.DefaultRetryDelay(int.MaxValue));
    }

    [Fact]
    public async Task A_broker_outage_does_not_burn_the_attempts_while_no_time_passes()
    {
        using var host = OutboxTestHost.Build();
        await host.OpenAccountAsync("outage");
        var calls = 0;
        host.Publisher.OnPublish = (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("broker down");
        };

        for (var i = 0; i < 10; i++)
            await host.Processor.ProcessPendingAsync(10, Ct);

        Assert.Equal(1, calls);
        var message = Assert.Single(await host.MessagesAsync());
        Assert.Null(message.DeadLetteredAt);
        Assert.Equal(1, message.Attempts);

        host.Time.Advance(TimeSpan.FromSeconds(2));
        await host.Processor.ProcessPendingAsync(10, Ct);
        Assert.Equal(TestHost.Start.UtcDateTime.AddSeconds(2 + 4), (await host.MessagesAsync())[0].LockedUntil);
    }

    [Fact]
    public async Task A_custom_retry_delay_is_used_and_zero_retries_on_the_next_run()
    {
        var seen = new List<int>();
        using var host = OutboxTestHost.Build(outbox: o =>
        {
            OutboxTestHost.DefaultTypes(o);
            o.RetryDelay = attempts =>
            {
                seen.Add(attempts);
                return TimeSpan.Zero;
            };
        });
        await host.OpenAccountAsync("zero");
        host.Publisher.OnPublish = (_, _) => throw new InvalidOperationException("down");

        await host.Processor.ProcessPendingAsync(10, Ct);
        await host.Processor.ProcessPendingAsync(10, Ct);

        Assert.Equal([1, 2], seen);
        Assert.Null((await host.MessagesAsync())[0].LockedUntil);
    }

    [Fact]
    public async Task Claims_without_a_recorded_result_count_towards_MaxAttempts()
    {
        using var host = OutboxTestHost.Build(outbox: o =>
        {
            OutboxTestHost.DefaultTypes(o);
            o.MaxAttempts = 2;
        });
        await host.OpenAccountAsync("crashing");
        var calls = 0;
        CancellationTokenSource? cts = null;
        host.Publisher.OnPublish = (_, token) =>
        {
            calls++;
            cts!.Cancel(); // stands for a process that stops during the publish: no result is recorded
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        for (var i = 0; i < 2; i++)
        {
            using (cts = CancellationTokenSource.CreateLinkedTokenSource(Ct))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Processor.ProcessPendingAsync(10, cts.Token));
            host.Time.Advance(TimeSpan.FromMinutes(1)); // the lease expires
        }

        Assert.Equal(0, await host.Processor.ProcessPendingAsync(10, Ct));

        Assert.Equal(2, calls); // not published a third time
        var dead = Assert.Single(await host.MessagesAsync());
        Assert.Equal((0, 3), (dead.Attempts, dead.ClaimCount));
        Assert.Equal(TestHost.Start.UtcDateTime.AddMinutes(2), dead.DeadLetteredAt);
        Assert.StartsWith("Claimed 2 times without a recorded result", dead.LastError);
    }

    [Fact]
    public async Task RequeueDeadLetteredAsync_makes_the_selected_dead_letters_pending_again()
    {
        using var host = OutboxTestHost.Build(outbox: o =>
        {
            OutboxTestHost.DefaultTypes(o);
            o.MaxAttempts = 1;
        });
        await host.OpenAccountAsync("requeued");
        var db = host.FreshContext();
        db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(TestHost.Start), Type = "accounts.unknown.v1", Payload = "{}",
            OccurredAt = TestHost.Start.UtcDateTime.AddSeconds(1)
        });
        await db.SaveChangesAsync(Ct);
        host.Publisher.OnPublish = (_, _) => throw new InvalidOperationException("consumer bug");
        await host.Processor.ProcessPendingAsync(10, Ct); // both dead-lettered
        var before = (await host.MessagesAsync())[0];

        Assert.Equal(1, await host.Processor.RequeueDeadLetteredAsync(m => m.Type == OutboxTestHost.OpenedKey, Ct));

        var requeued = (await host.MessagesAsync())[0];
        Assert.Null(requeued.DeadLetteredAt);
        Assert.Equal((0, 0), (requeued.Attempts, requeued.ClaimCount));
        Assert.Null(requeued.LockedUntil);
        Assert.NotEqual(before.LockId, requeued.LockId); // stale copies cannot write it
        Assert.Equal("System.InvalidOperationException: consumer bug", requeued.LastError); // history kept
        Assert.NotNull((await host.MessagesAsync())[1].DeadLetteredAt);

        host.Publisher.OnPublish = null;
        Assert.Equal(1, await host.Processor.ProcessPendingAsync(10, Ct));
        Assert.Equal(1, await host.Processor.RequeueDeadLetteredAsync(cancellationToken: Ct)); // all remaining
    }

    [Fact]
    public async Task A_retry_delay_beyond_one_day_is_limited_and_the_failure_is_recorded()
    {
        // Regression: TimeSpan.MaxValue overflowed the date, the run threw and the failure was not recorded
        using var host = OutboxTestHost.Build(outbox: o => { OutboxTestHost.DefaultTypes(o); o.RetryDelay = _ => TimeSpan.MaxValue; });
        await host.OpenAccountAsync("huge");
        host.Publisher.OnPublish = (_, _) => throw new InvalidOperationException("down");

        await host.Processor.ProcessPendingAsync(10, Ct);

        var message = Assert.Single(await host.MessagesAsync());
        Assert.Equal((1, TestHost.Start.UtcDateTime.AddDays(1)), (message.Attempts, message.LockedUntil));
    }

    [Fact]
    public async Task A_negative_retry_delay_retries_on_the_next_run()
    {
        using var host = OutboxTestHost.Build(outbox: o => { OutboxTestHost.DefaultTypes(o); o.RetryDelay = _ => TimeSpan.FromHours(-1); });
        await host.OpenAccountAsync("negative");
        host.Publisher.OnPublish = (_, _) => throw new InvalidOperationException("down");

        await host.Processor.ProcessPendingAsync(10, Ct);

        Assert.Null(Assert.Single(await host.MessagesAsync()).LockedUntil);
    }

    [Fact]
    public async Task A_retry_delay_that_throws_falls_back_to_the_default()
    {
        using var host = OutboxTestHost.Build(outbox: o => { OutboxTestHost.DefaultTypes(o); o.RetryDelay = _ => throw new InvalidOperationException("bad policy"); });
        await host.OpenAccountAsync("throwing");
        host.Publisher.OnPublish = (_, _) => throw new InvalidOperationException("down");

        await host.Processor.ProcessPendingAsync(10, Ct);

        var message = Assert.Single(await host.MessagesAsync());
        Assert.Equal((1, TestHost.Start.UtcDateTime.AddSeconds(2)), (message.Attempts, message.LockedUntil));
    }

    [Fact]
    public void OccurredOn_set_through_init_is_normalized_to_utc()
    {
        var local = new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Local);
        var unspecified = new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Unspecified);

        Assert.Equal(local.ToUniversalTime(), new SourceGeneratedEvent(Guid.Empty) { OccurredOn = local }.OccurredOn);
        var fromUnspecified = new SourceGeneratedEvent(Guid.Empty) { OccurredOn = unspecified }.OccurredOn;
        Assert.Equal((DateTimeKind.Utc, unspecified.Ticks), (fromUnspecified.Kind, fromUnspecified.Ticks));
    }

    [Fact]
    public void WithOutbox_rejects_a_null_retry_delay()
    {
        var services = new ServiceCollection();
        services.AddDbContext<OutboxDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        var builder = services.AddFSEntityFramework<OutboxDbContext>();
        Assert.Throws<ArgumentNullException>(() => builder.WithOutbox(o => o.RetryDelay = null!));
    }
}
