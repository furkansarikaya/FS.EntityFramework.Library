using System.Text.Json;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Outbox;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Outbox;

/// <summary>The write side: integration events become <see cref="OutboxMessage"/> rows in the save that raised them.</summary>
public sealed class OutboxWriteTests
{
    [Fact]
    public async Task Async_save_writes_the_event_with_its_type_key_payload_time_and_correlation()
    {
        using var host = OutboxTestHost.Build();
        var correlation = Guid.Parse("0190d000-0000-7000-8000-0000000000c1");
        var account = new Account { Name = "alice" };
        account.Deposit(12.5m, correlation);
        host.Db.Accounts.Add(account);

        await host.Db.SaveChangesAsync(Ct);

        var message = Assert.Single(await host.MessagesAsync());
        Assert.Equal(OutboxTestHost.DepositedKey, message.Type);
        Assert.Equal(TestHost.Start.UtcDateTime, message.OccurredAt);
        Assert.Equal(DateTimeKind.Utc, host.Db.OutboxMessages.Local.Single().OccurredAt.Kind);
        Assert.Equal(correlation, message.CorrelationId);
        Assert.Equal(7, message.Id.Version);
        Assert.Equal(0, message.Attempts);
        Assert.Null(message.LastError);
        Assert.Null(message.ProcessedAt);
        Assert.Null(message.DeadLetteredAt);
        Assert.Null(message.LockedUntil);
        Assert.Null(message.LockId);
        var payload = JsonSerializer.Deserialize<FundsDeposited>(message.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal((account.Id, 12.5m, correlation), (payload.AccountId, payload.Amount, payload.CorrelationId));
        Assert.DoesNotContain(typeof(FundsDeposited).Assembly.GetName().Name!, message.Payload + message.Type);
        Assert.Empty(account.DomainEvents); // written once: the next save writes nothing
        await host.Db.SaveChangesAsync(Ct);
        Assert.Single(await host.MessagesAsync());
    }

    [Fact]
    public async Task Sync_save_writes_the_event_too()
    {
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = "sync" };
        account.Open();
        host.Db.Accounts.Add(account);

        host.Db.SaveChanges();

        var message = Assert.Single(await host.MessagesAsync());
        Assert.Equal(OutboxTestHost.OpenedKey, message.Type);
        Assert.Empty(account.DomainEvents);
    }

    [Fact]
    public async Task A_failed_save_writes_no_row_and_no_business_data()
    {
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = null! }; // NOT NULL violation in the database
        account.Open();
        host.Db.Accounts.Add(account);

        await Assert.ThrowsAsync<DbUpdateException>(() => host.Db.SaveChangesAsync(Ct));

        var fresh = host.FreshContext();
        Assert.Equal(0, await fresh.OutboxMessages.CountAsync(Ct));
        Assert.Equal(0, await fresh.Accounts.CountAsync(Ct));
    }

    [Fact]
    public async Task An_integration_event_without_type_key_aborts_the_save_and_changes_nothing()
    {
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = "unknown" };
        var unregistered = new UnregisteredEvent(1);
        account.Open();
        account.Raise(unregistered);
        host.Db.Accounts.Add(account);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Contains(nameof(UnregisteredEvent), ex.Message);
        Assert.Contains("RegisterType", ex.Message);
        Assert.Equal(2, account.DomainEvents.Count); // nothing removed, nothing tracked
        Assert.Empty(host.Db.ChangeTracker.Entries<OutboxMessage>());
        Assert.Equal(0, await host.FreshContext().Accounts.CountAsync(Ct));
    }

    [Fact]
    public async Task A_context_without_ApplyOutbox_fails_clearly_only_when_it_saves_integration_events()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContext<UnmappedOutboxDbContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<UnmappedOutboxDbContext>().WithOutbox(OutboxTestHost.DefaultTypes).Build();
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UnmappedOutboxDbContext>();
        await db.Database.EnsureCreatedAsync(Ct);

        db.Add(new Account { Name = "plain" }); // no integration event: fine
        await db.SaveChangesAsync(Ct);

        var account = new Account { Name = "opened" };
        account.Open();
        db.Add(account);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        Assert.Contains("ApplyOutbox()", ex.Message);
        Assert.Contains(nameof(UnmappedOutboxDbContext), ex.Message);
    }

    [Fact]
    public async Task Messages_of_one_process_get_strictly_increasing_times_in_raise_order()
    {
        using var host = OutboxTestHost.Build();
        var first = new Account { Name = "first" };
        var second = new Account { Name = "second" };
        first.Open();
        first.Deposit(1);
        second.Open();
        host.Db.Accounts.AddRange(first, second);
        await host.Db.SaveChangesAsync(Ct); // the clock does not move

        first.Deposit(2);
        await host.Db.SaveChangesAsync(Ct);

        var messages = await host.MessagesAsync();
        var start = TestHost.Start.UtcDateTime;
        Assert.Equal([start, start.AddTicks(10), start.AddTicks(20), start.AddTicks(30)], messages.Select(m => m.OccurredAt));
        Assert.Equal([OutboxTestHost.OpenedKey, OutboxTestHost.DepositedKey, OutboxTestHost.OpenedKey, OutboxTestHost.DepositedKey],
            messages.Select(m => m.Type));
        Assert.Equal(messages.OrderBy(m => m.Id).Select(m => m.Id), messages.Select(m => m.Id)); // v7 ids in the same order
    }

    [Fact]
    public async Task Times_are_truncated_to_microseconds_and_never_go_back()
    {
        using var host = OutboxTestHost.Build();
        host.Time.Advance(TimeSpan.FromTicks(15)); // 1.5 microseconds
        var account = new Account { Name = "ticks" };
        account.Open();
        account.Deposit(1);
        host.Db.Accounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        var start = TestHost.Start.UtcDateTime;
        Assert.Equal([start.AddTicks(10), start.AddTicks(20)], (await host.MessagesAsync()).Select(m => m.OccurredAt));
    }

    [Fact]
    public async Task Integration_events_run_their_domain_event_handlers_and_are_written_async()
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<AccountOpened, AccountOpenedHandler>()
            .Complete());
        var account = new Account { Name = "bob" };
        account.Open();
        account.Note("plain");
        host.Db.Accounts.Add(account);

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["opened:bob"], host.Events.Entries); // the in-process handler ran
        var message = Assert.Single(await host.MessagesAsync()); // and the dispatch did not lose the event
        Assert.Equal(OutboxTestHost.OpenedKey, message.Type);
        Assert.Empty(account.DomainEvents); // plain domain events are not written
    }

    [Fact]
    public async Task Integration_events_raised_by_handlers_during_the_dispatch_are_written_in_the_same_save()
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<AccountNoted, AccountNotedHandler>()
            .Complete());
        var account = new Account { Name = "carol" };
        account.Note("deposit one");
        host.Db.Accounts.Add(account);

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["noted:deposit one"], host.Events.Entries);
        var message = Assert.Single(await host.MessagesAsync());
        Assert.Equal(OutboxTestHost.DepositedKey, message.Type);
        Assert.Equal(1, (await host.FreshContext().Accounts.SingleAsync(Ct)).Balance); // the handler's change too
    }

    [Fact]
    public async Task Integration_events_dispatched_in_a_later_pass_are_still_written()
    {
        // Regression: with MaxDispatchPasses > 1 the second pass dispatched and cleared the handler's integration event
        // before the outbox wrote the events raised during the dispatch, so its row was lost
        using var host = OutboxTestHost.Build(b => b.WithDomainEvents(o => o.MaxDispatchPasses = 2).UsingDefaultDispatcher()
            .WithHandler<AccountNoted, AccountNotedHandler>()
            .Complete());
        var account = new Account { Name = "dave" };
        account.Note("deposit one");
        host.Db.Accounts.Add(account);

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["noted:deposit one"], host.Events.Entries);
        var message = Assert.Single(await host.MessagesAsync());
        Assert.Equal(OutboxTestHost.DepositedKey, message.Type);
        Assert.Empty(account.DomainEvents); // dispatched in the second pass, written once
    }

    [Fact]
    public async Task Sync_save_with_domain_events_writes_unhandled_integration_events_and_refuses_handled_ones()
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<AccountOpened, AccountOpenedHandler>()
            .Complete());

        var depositing = new Account { Name = "unhandled" };
        depositing.Deposit(3); // no handler: the synchronous dispatch accepts it
        host.Db.Accounts.Add(depositing);
        host.Db.SaveChanges();
        Assert.Equal([OutboxTestHost.DepositedKey], (await host.MessagesAsync()).Select(m => m.Type));

        var opening = new Account { Name = "handled" };
        opening.Open(); // has a handler: the synchronous save is refused before anything is saved
        host.Db.Accounts.Add(opening);
        Assert.Throws<InvalidOperationException>(() => host.Db.SaveChanges());
        Assert.Single(opening.DomainEvents); // still pending for the asynchronous save
        // The guard refuses with nothing changed: no row was added
        Assert.DoesNotContain(host.Db.ChangeTracker.Entries<OutboxMessage>(), e => e.State == EntityState.Added);

        await host.Db.SaveChangesAsync(Ct); // handles it and saves its row once
        Assert.Equal(["opened:handled"], host.Events.Entries);
        Assert.Equal([OutboxTestHost.DepositedKey, OutboxTestHost.OpenedKey], (await host.MessagesAsync()).Select(m => m.Type));
    }

    [Fact]
    public async Task Without_domain_events_plain_events_stay_pending_and_integration_events_are_written()
    {
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = "dave" };
        account.Open();
        account.Note("stays");
        host.Db.Accounts.Add(account);

        await host.Db.SaveChangesAsync(Ct);

        Assert.IsType<AccountNoted>(Assert.Single(account.DomainEvents)); // unchanged behavior without WithDomainEvents()
        Assert.Single(await host.MessagesAsync());
    }

    [Fact]
    public async Task Audit_and_outbox_apply_to_the_same_save()
    {
        using var host = OutboxTestHost.Build(b => b.WithAudit().UsingStaticUser("auditor"));
        var account = new Account { Name = "erin" };
        account.Open();
        host.Db.Accounts.Add(account);
        host.Db.LedgerEntries.Add(new LedgerEntry { Text = "opened" });

        await host.Db.SaveChangesAsync(Ct);

        var entry = await host.FreshContext().LedgerEntries.SingleAsync(Ct);
        Assert.Equal(("auditor", TestHost.Start.UtcDateTime), (entry.CreatedBy, entry.CreatedAt));
        Assert.Single(await host.MessagesAsync());
    }

    [Fact]
    public async Task The_change_history_records_the_business_rows_but_never_outbox_rows()
    {
        using var host = OutboxTestHost.Build(b => b.WithAudit().WithChangeHistory().UsingStaticUser("auditor"));
        await host.OpenAccountAsync("grace");
        await host.Processor.ProcessPendingAsync(10, Ct); // claim and completion are updates of the message

        var rows = await host.FreshContext().Set<FS.EntityFramework.Library.Audit.AuditTrailEntry>().AsNoTracking().ToListAsync(Ct);
        Assert.Equal([typeof(Account).FullName], rows.Select(r => r.EntityType));
        Assert.NotNull(Assert.Single(await host.MessagesAsync()).ProcessedAt);
    }

    [Fact]
    public async Task A_concurrency_conflict_of_the_aggregate_writes_no_row()
    {
        using var host = OutboxTestHost.Build(b => b.WithOptimisticConcurrency());
        var seeded = await host.OpenAccountAsync("frank");
        var a = host.FreshContext();
        var b = host.FreshContext();
        var accountA = await a.Accounts.SingleAsync(Ct);
        var accountB = await b.Accounts.SingleAsync(Ct);

        accountA.Deposit(10);
        await a.SaveChangesAsync(Ct);
        accountB.Deposit(20);
        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => b.SaveChangesAsync(Ct));

        Assert.Equal(seeded.Id, conflict.Id);
        var messages = await host.MessagesAsync();
        Assert.Equal(2, messages.Count); // the seed's AccountOpened and A's deposit; B's deposit was rolled back
        Assert.Contains("\"amount\":10", messages[1].Payload);
    }

    [Fact]
    public async Task A_pooled_context_does_not_carry_messages_of_a_failed_lease_into_the_next()
    {
        using var host = OutboxTestHost.Build(pooled: true);
        OutboxDbContext first;
        using (var scope = host.Root.CreateScope())
        {
            first = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            var broken = new Account { Name = null! };
            broken.Open();
            first.Accounts.Add(broken);
            await Assert.ThrowsAsync<DbUpdateException>(() => first.SaveChangesAsync(Ct));
            Assert.Single(first.ChangeTracker.Entries<OutboxMessage>()); // pending in this lease
        }

        using (var scope = host.Root.CreateScope())
        {
            var second = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            Assert.Same(first, second); // the same pooled instance
            Assert.Empty(second.ChangeTracker.Entries());
            var account = new Account { Name = "pooled" };
            account.Deposit(5);
            second.Accounts.Add(account);
            await second.SaveChangesAsync(Ct);
        }

        Assert.Equal([OutboxTestHost.DepositedKey], (await host.MessagesAsync()).Select(m => m.Type));
    }

    [Fact]
    public void ApplyOutbox_maps_the_table_key_token_lengths_and_index()
    {
        using var host = OutboxTestHost.Build();
        var entity = host.Db.Model.FindEntityType(typeof(OutboxMessage))!;

        Assert.Equal("OutboxMessages", entity.GetTableName());
        Assert.Equal(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never, entity.FindProperty(nameof(OutboxMessage.Id))!.ValueGenerated);
        Assert.True(entity.FindProperty(nameof(OutboxMessage.LockId))!.IsConcurrencyToken);
        Assert.Equal(OutboxMessage.MaxTypeLength, entity.FindProperty(nameof(OutboxMessage.Type))!.GetMaxLength());
        Assert.Equal(OutboxMessage.MaxErrorLength, entity.FindProperty(nameof(OutboxMessage.LastError))!.GetMaxLength());
        Assert.Contains(entity.GetIndexes(), i => i.Properties.Select(p => p.Name).SequenceEqual(
            [nameof(OutboxMessage.ProcessedAt), nameof(OutboxMessage.OccurredAt)]));
    }

    [Fact]
    public void ApplyOutbox_takes_table_and_schema()
    {
        var builder = new ModelBuilder();
        builder.ApplyOutbox("Outgoing", "messaging");
        var entity = builder.Model.FindEntityType(typeof(OutboxMessage))!;
        Assert.Equal(("Outgoing", "messaging"), (entity.GetTableName(), entity.GetSchema()));
    }

    // ===== configuration =====

    [Fact]
    public void Type_keys_are_unique_both_ways_and_bounded()
    {
        var options = new OutboxOptions().RegisterType<AccountOpened>("a");
        Assert.Throws<ArgumentException>(() => options.RegisterType<FundsDeposited>("a"));
        Assert.Throws<ArgumentException>(() => options.RegisterType<AccountOpened>("b"));
        Assert.Throws<ArgumentException>(() => options.RegisterType<FundsDeposited>(" "));
        Assert.Throws<ArgumentException>(() => options.RegisterType<FundsDeposited>(new string('k', OutboxMessage.MaxTypeLength + 1)));
        options.RegisterType<FundsDeposited>(new string('k', OutboxMessage.MaxTypeLength));
    }

    [Fact]
    public void WithOutbox_rejects_non_positive_attempts_and_leases()
    {
        var services = new ServiceCollection();
        services.AddDbContext<OutboxDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        var builder = services.AddFSEntityFramework<OutboxDbContext>();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithOutbox(o => o.MaxAttempts = 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithOutbox(o => o.LeaseDuration = TimeSpan.Zero));
    }

    [Fact]
    public async Task A_second_WithOutbox_replaces_the_options_and_a_registered_resolver_is_kept()
    {
        var resolver = new PrefixResolver();
        using var host = OutboxTestHost.Build(
            b => b.WithOutbox(o => o.MaxAttempts = 3),
            services: s => s.AddSingleton<IOutboxTypeResolver>(resolver));

        Assert.Equal(3, host.Root.GetRequiredService<OutboxOptions>().MaxAttempts);
        Assert.Single(host.Root.GetServices<OutboxOptions>());
        var account = new Account { Name = "custom" };
        account.Open();
        host.Db.Accounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal("custom:" + nameof(AccountOpened), Assert.Single(await host.MessagesAsync()).Type);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData(257)]
    public async Task A_custom_resolver_key_must_fit_the_column(object? key)
    {
        var typeKey = key is int length ? new string('k', length) : (string?)key;
        using var host = OutboxTestHost.Build(services: s => s.AddSingleton<IOutboxTypeResolver>(new FixedResolver(typeKey!)));
        var account = new Account { Name = "bad key" };
        account.Open();
        host.Db.Accounts.Add(account);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.Contains("1 to 256 characters", ex.Message);
        Assert.Single(account.DomainEvents);
    }

    private sealed class FixedResolver(string key) : IOutboxTypeResolver
    {
        public string GetTypeKey(Type eventType) => key;
        public Type ResolveType(string typeKey) => typeof(AccountOpened);
    }

    private sealed class PrefixResolver : IOutboxTypeResolver
    {
        public string GetTypeKey(Type eventType) => "custom:" + eventType.Name;

        public Type ResolveType(string typeKey) => typeKey == "custom:" + nameof(AccountOpened)
            ? typeof(AccountOpened)
            : throw new InvalidOperationException("unknown " + typeKey);
    }
}
