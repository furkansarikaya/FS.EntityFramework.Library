using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Outbox;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Outbox;

/// <summary>The read side: <see cref="OutboxProcessor{TContext}"/> claims, publishes, retries and dead-letters.</summary>
public sealed class OutboxProcessorTests
{
    private static async Task<Guid> InsertRawAsync(OutboxHarness host, string type, string payload)
    {
        var id = Guid.CreateVersion7(TestHost.Start);
        var db = host.FreshContext();
        db.OutboxMessages.Add(new OutboxMessage { Id = id, Type = type, Payload = payload, OccurredAt = TestHost.Start.UtcDateTime });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    [Fact]
    public async Task Publishes_pending_messages_oldest_first_and_marks_them_processed()
    {
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = "alice" };
        account.Open();
        account.Deposit(1);
        account.Deposit(2);
        host.Db.Accounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);
        host.Time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(3, await host.Processor.ProcessPendingAsync(10, Ct));
        Assert.Equal(0, await host.Processor.ProcessPendingAsync(10, Ct)); // nothing pending any more

        var published = host.Publisher.Published;
        Assert.Equal([OutboxTestHost.OpenedKey, OutboxTestHost.DepositedKey, OutboxTestHost.DepositedKey], published.Select(e => e.Type));
        Assert.Equal([1m, 2m], published.Skip(1).Select(e => ((FundsDeposited)e.Message).Amount));
        var messages = await host.MessagesAsync();
        Assert.Equal(messages.Select(m => m.Id), published.Select(e => e.MessageId));
        Assert.All(messages, m =>
        {
            Assert.Equal(TestHost.Start.UtcDateTime.AddSeconds(5), m.ProcessedAt);
            Assert.Null(m.LockedUntil);
            Assert.NotNull(m.LockId);
            Assert.Equal(0, m.Attempts);
        });
    }

    [Fact]
    public async Task The_batch_size_limits_one_run()
    {
        using var host = OutboxTestHost.Build();
        var account = new Account { Name = "batch" };
        account.Open();
        account.Deposit(1);
        account.Deposit(2);
        host.Db.Accounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(2, await host.Processor.ProcessPendingAsync(2, Ct));
        Assert.Equal(1, await host.Processor.ProcessPendingAsync(2, Ct));
        Assert.Equal(3, host.Publisher.Published.Select(e => e.MessageId).Distinct().Count());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.Processor.ProcessPendingAsync(0, Ct));
    }

    [Fact]
    public async Task Events_survive_the_serialization_round_trip()
    {
        using var host = OutboxTestHost.Build();
        var correlation = Guid.Parse("0190d000-0000-7000-8000-0000000000c2");
        var account = new Account { Name = "round trip" };
        account.Open();
        account.Deposit(99.95m, correlation);
        var raised = account.DomainEvents.ToArray();
        host.Db.Accounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        await host.Processor.ProcessPendingAsync(10, Ct);

        var published = host.Publisher.Published;
        var opened = Assert.IsType<AccountOpened>(published[0].Message);
        var expectedOpened = (AccountOpened)raised[0];
        // DomainEvent's EventId/OccurredOn are restored, not re-created by the constructor
        Assert.Equal((expectedOpened.EventId, expectedOpened.OccurredOn, expectedOpened.AccountId, expectedOpened.Name),
            (opened.EventId, opened.OccurredOn, opened.AccountId, opened.Name));
        Assert.Equal(raised[1], Assert.IsType<FundsDeposited>(published[1].Message)); // record equality: every member
        Assert.Equal(correlation, published[1].CorrelationId);
        Assert.Null(published[0].CorrelationId);
        Assert.Equal(TestHost.Start.UtcDateTime, published[0].OccurredAt);
    }

    [Fact]
    public async Task A_failed_publish_is_recorded_and_retried_after_the_retry_delay()
    {
        using var host = OutboxTestHost.Build();
        await host.OpenAccountAsync("retry");
        host.Publisher.OnPublish = (_, _) => throw new InvalidOperationException("broker down");

        Assert.Equal(0, await host.Processor.ProcessPendingAsync(10, Ct));

        var failed = Assert.Single(await host.MessagesAsync());
        Assert.Equal(1, failed.Attempts);
        Assert.Equal("System.InvalidOperationException: broker down", failed.LastError);
        Assert.Equal(TestHost.Start.UtcDateTime.AddSeconds(2), failed.LockedUntil); // not before 2^1 s
        Assert.Null(failed.ProcessedAt);
        Assert.Null(failed.DeadLetteredAt);

        var attempts = new List<int>();
        host.Publisher.OnPublish = (envelope, _) =>
        {
            attempts.Add(envelope.Attempts);
            return Task.CompletedTask;
        };
        host.Time.Advance(TimeSpan.FromSeconds(2) - TimeSpan.FromTicks(10));
        Assert.Equal(0, await host.Processor.ProcessPendingAsync(10, Ct)); // one microsecond early
        host.Time.Advance(TimeSpan.FromTicks(10));
        Assert.Equal(1, await host.Processor.ProcessPendingAsync(10, Ct));
        Assert.Equal([1], attempts); // the publisher sees the earlier failures
        var processed = Assert.Single(await host.MessagesAsync());
        Assert.NotNull(processed.ProcessedAt);
        Assert.Equal(1, processed.Attempts);
    }

    [Fact]
    public async Task A_message_is_dead_lettered_after_MaxAttempts_and_never_published_again()
    {
        using var host = OutboxTestHost.Build(outbox: o =>
        {
            OutboxTestHost.DefaultTypes(o);
            o.MaxAttempts = 2;
        });
        await host.OpenAccountAsync("poison");
        var calls = 0;
        host.Publisher.OnPublish = (_, _) =>
        {
            calls++;
            throw new TimeoutException("attempt " + calls);
        };

        await host.Processor.ProcessPendingAsync(10, Ct);
        Assert.Null((await host.MessagesAsync())[0].DeadLetteredAt);
        host.Time.Advance(TimeSpan.FromSeconds(2));
        await host.Processor.ProcessPendingAsync(10, Ct);
        host.Time.Advance(TimeSpan.FromHours(1));
        await host.Processor.ProcessPendingAsync(10, Ct);

        Assert.Equal(2, calls);
        var dead = Assert.Single(await host.MessagesAsync());
        Assert.Equal(2, dead.Attempts);
        Assert.Equal(TestHost.Start.UtcDateTime.AddSeconds(2), dead.DeadLetteredAt);
        Assert.Null(dead.LockedUntil);
        Assert.Equal("System.TimeoutException: attempt 2", dead.LastError);
        Assert.Null(dead.ProcessedAt);
    }

    [Theory]
    [InlineData("accounts.unknown.v1", "{}", "accounts.unknown.v1")]
    [InlineData(OutboxTestHost.OpenedKey, "not json", "JsonException")]
    [InlineData(OutboxTestHost.OpenedKey, "null", "is null")]
    public async Task An_unknown_type_key_or_unreadable_payload_is_dead_lettered_at_once(string type, string payload, string error)
    {
        using var host = OutboxTestHost.Build();
        await InsertRawAsync(host, type, payload);

        Assert.Equal(0, await host.Processor.ProcessPendingAsync(10, Ct));

        Assert.Empty(host.Publisher.Published);
        var dead = Assert.Single(await host.MessagesAsync());
        Assert.Equal(TestHost.Start.UtcDateTime, dead.DeadLetteredAt);
        Assert.Equal(1, dead.Attempts);
        Assert.Contains(error, dead.LastError);
        Assert.Null(dead.LockedUntil);
    }

    [Fact]
    public async Task A_resolver_returning_a_type_that_is_no_integration_event_dead_letters_the_message()
    {
        using var host = OutboxTestHost.Build(services: s => s.AddSingleton<IOutboxTypeResolver>(new StringResolver()));
        await InsertRawAsync(host, "text", "\"value\"");

        await host.Processor.ProcessPendingAsync(10, Ct);

        Assert.Contains("not an IIntegrationEvent", Assert.Single(await host.MessagesAsync()).LastError);
    }

    private sealed class StringResolver : IOutboxTypeResolver
    {
        public string GetTypeKey(Type eventType) => eventType.Name;
        public Type ResolveType(string typeKey) => typeof(string);
    }

    [Fact]
    public async Task LastError_holds_type_and_message_only_cut_to_the_column_length()
    {
        using var host = OutboxTestHost.Build();
        await host.OpenAccountAsync("long error");
        var message = new string('x', 5000);
        host.Publisher.OnPublish = (_, _) => Fail(message);

        await host.Processor.ProcessPendingAsync(10, Ct);

        var error = Assert.Single(await host.MessagesAsync()).LastError!;
        Assert.Equal(OutboxMessage.MaxErrorLength, error.Length);
        Assert.StartsWith("System.InvalidOperationException: xxx", error);
        Assert.DoesNotContain(nameof(Fail), error); // no stack trace
        Assert.DoesNotContain("inner secret", error); // no inner exceptions

        static Task Fail(string message) => throw new InvalidOperationException(message, new Exception("inner secret"));
    }

    [Fact]
    public void LastError_never_cuts_a_surrogate_pair()
    {
        var prefix = "System.Exception: ";
        var text = new string('a', OutboxMessage.MaxErrorLength - prefix.Length - 1) + "\U0001F600" + "tail";
        var described = OutboxProcessor<OutboxDbContext>.Describe(new Exception(text));

        Assert.Equal(OutboxMessage.MaxErrorLength - 1, described.Length);
        Assert.False(char.IsHighSurrogate(described[^1]));
    }

    [Fact]
    public async Task Purge_deletes_processed_messages_older_than_the_age_and_keeps_pending_and_dead_ones()
    {
        using var host = OutboxTestHost.Build();
        await host.OpenAccountAsync("old");
        await host.Processor.ProcessPendingAsync(10, Ct); // processed at Start
        host.Time.Advance(TimeSpan.FromDays(2));
        await host.OpenAccountAsync("recent");
        await host.Processor.ProcessPendingAsync(10, Ct); // processed at Start + 2 days
        await InsertRawAsync(host, "accounts.unknown.v1", "{}");
        await host.OpenAccountAsync("pending");
        host.Publisher.OnPublish = (_, _) => throw new InvalidOperationException("down");
        await host.Processor.ProcessPendingAsync(10, Ct); // unknown: dead-lettered; pending: failed
        host.Time.Advance(TimeSpan.FromDays(1)); // now Start + 3 days

        Assert.Equal(1, await host.Processor.PurgeProcessedAsync(TimeSpan.FromDays(2), Ct)); // "old"
        Assert.Equal(0, await host.Processor.PurgeProcessedAsync(TimeSpan.FromDays(1), Ct)); // "recent" is exactly 1 day old
        Assert.Equal(3, (await host.MessagesAsync()).Count);
        Assert.Equal(1, await host.Processor.PurgeProcessedAsync(TimeSpan.Zero, Ct)); // "recent"

        var left = await host.MessagesAsync();
        Assert.Equal(2, left.Count);
        Assert.All(left, m => Assert.Null(m.ProcessedAt));
        Assert.Single(left, m => m.DeadLetteredAt != null);
        Assert.Contains("\"pending\"", Assert.Single(left, m => m.DeadLetteredAt == null).Payload);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.Processor.PurgeProcessedAsync(TimeSpan.FromTicks(-1), Ct));
    }

    [Fact]
    public async Task Two_processors_that_read_the_same_message_publish_it_once()
    {
        var gate = new ClaimGate();
        using var host = OutboxTestHost.Build(interceptors: gate);
        var account = new Account { Name = "contended" };
        account.Open();
        account.Deposit(1);
        host.Db.Accounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        // Separate runs: each creates its own scope and context. The first takes only the oldest message.
        var first = Task.Run(() => host.Processor.ProcessPendingAsync(1, Ct), Ct);
        await gate.FirstArrived.Task; // the first has read the oldest message and is about to claim it
        var second = Task.Run(() => host.Processor.ProcessPendingAsync(10, Ct), Ct);
        // the second has read both messages (unclaimed); the first claims, publishes and completes the oldest
        Assert.Equal(1, await first);
        gate.ReleaseSecond.SetResult(); // now the second claims the oldest with its stale copy: conflict, skipped
        Assert.Equal(1, await second); // and still claims and publishes the other one

        Assert.Equal([OutboxTestHost.OpenedKey, OutboxTestHost.DepositedKey], host.Publisher.Published.Select(e => e.Type));
        Assert.All(await host.MessagesAsync(), m =>
        {
            Assert.NotNull(m.ProcessedAt);
            Assert.Equal(0, m.Attempts);
        });
    }

    [Fact]
    public async Task Claim_conflicts_are_not_translated_by_WithOptimisticConcurrency()
    {
        var gate = new ClaimGate();
        using var host = OutboxTestHost.Build(b => b.WithOptimisticConcurrency(), interceptors: gate);
        await host.OpenAccountAsync("contended");

        var first = Task.Run(() => host.Processor.ProcessPendingAsync(10, Ct), Ct);
        await gate.FirstArrived.Task;
        var second = Task.Run(() => host.Processor.ProcessPendingAsync(10, Ct), Ct);
        Assert.Equal(1, await first);
        gate.ReleaseSecond.SetResult();
        Assert.Equal(0, await second); // a DbUpdateConcurrencyException, handled; no ConcurrencyConflictException

        Assert.Single(host.Publisher.Published);
    }

    [Fact]
    public async Task A_lease_keeps_other_processors_away_until_it_expires_then_the_message_is_published_again()
    {
        using var host = OutboxTestHost.Build(b => b.WithMetrics());
        using var collector = new MetricsCollector(host.Root.GetRequiredService<FSEntityFrameworkMetrics>());
        await host.OpenAccountAsync("slow");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        host.Publisher.OnPublish = async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.SetResult();
                await release.Task; // the first processor hangs in the publish
            }
        };

        var slow = Task.Run(() => host.Processor.ProcessPendingAsync(10, Ct), Ct);
        await started.Task;
        var leased = Assert.Single(await host.MessagesAsync());
        Assert.Equal(TestHost.Start.UtcDateTime.AddMinutes(1), leased.LockedUntil);

        host.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(0, await host.Processor.ProcessPendingAsync(10, Ct)); // still leased
        host.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await host.Processor.ProcessPendingAsync(10, Ct)); // expired: claimed and published again

        release.SetResult();
        Assert.Equal(0, await slow); // its lease was taken over: it cannot record its result

        Assert.Equal(2, host.Publisher.Published.Count); // at least once
        Assert.Single(host.Publisher.Published.Select(e => e.MessageId).Distinct());
        var message = Assert.Single(await host.MessagesAsync());
        Assert.Equal(TestHost.Start.UtcDateTime.AddMinutes(1), message.ProcessedAt);
        Assert.Equal(1, collector.Sum("fs.efcore.outbox.messages", ("fs.efcore.outbox.outcome", "lease_lost")));
        Assert.Equal(1, collector.Sum("fs.efcore.outbox.messages", ("fs.efcore.outbox.outcome", "published")));
    }

    [Fact]
    public async Task Metrics_count_outcomes_by_type_key_and_time_publishes()
    {
        using var host = OutboxTestHost.Build(b => b.WithMetrics(), outbox: o =>
        {
            OutboxTestHost.DefaultTypes(o);
            o.MaxAttempts = 2;
        });
        using var collector = new MetricsCollector(host.Root.GetRequiredService<FSEntityFrameworkMetrics>());
        await host.OpenAccountAsync("metrics");
        host.Publisher.OnPublish = (_, _) =>
        {
            host.Time.Advance(TimeSpan.FromMilliseconds(250));
            throw new InvalidOperationException("down");
        };

        await host.Processor.ProcessPendingAsync(10, Ct); // failed
        host.Time.Advance(TimeSpan.FromSeconds(2));
        await host.Processor.ProcessPendingAsync(10, Ct); // dead-lettered
        await InsertRawAsync(host, "accounts.unknown.v1", "{}");
        await host.Processor.ProcessPendingAsync(10, Ct); // dead-lettered at once, never published
        await host.OpenAccountAsync("ok");
        host.Publisher.OnPublish = null;
        await host.Processor.ProcessPendingAsync(10, Ct); // published

        const string counter = "fs.efcore.outbox.messages";
        const string outcome = "fs.efcore.outbox.outcome";
        const string type = "fs.efcore.outbox.message.type";
        Assert.Equal("{message}", collector.UnitOf(counter));
        Assert.Equal(1, collector.Sum(counter, (outcome, "failed"), (type, OutboxTestHost.OpenedKey)));
        Assert.Equal(1, collector.Sum(counter, (outcome, "dead_lettered"), (type, OutboxTestHost.OpenedKey)));
        Assert.Equal(1, collector.Sum(counter, (outcome, "dead_lettered"), (type, "accounts.unknown.v1")));
        Assert.Equal(1, collector.Sum(counter, (outcome, "published"), (type, OutboxTestHost.OpenedKey)));

        var durations = collector.Get("fs.efcore.outbox.publish.duration");
        Assert.Equal("s", collector.UnitOf("fs.efcore.outbox.publish.duration"));
        Assert.Equal([0.25, 0.25, 0], durations.Select(d => d.Value));
        Assert.Equal(["System.InvalidOperationException", "System.InvalidOperationException", null],
            durations.Select(d => d.Tags.GetValueOrDefault("error.type")));
    }

    [Fact]
    public async Task Tracing_creates_one_activity_per_publish_attempt()
    {
        using var activities = ActivityCollector.Start();
        using var host = OutboxTestHost.Build(b => b.WithTracing());
        await host.OpenAccountAsync("traced");
        host.Publisher.OnPublish = (_, _) => throw new InvalidOperationException("down");
        await host.Processor.ProcessPendingAsync(10, Ct);
        host.Publisher.OnPublish = null;
        host.Time.Advance(TimeSpan.FromSeconds(2));
        await host.Processor.ProcessPendingAsync(10, Ct);

        var publishes = activities.Named("fs.efcore.outbox.publish");
        Assert.Equal(2, publishes.Count);
        Assert.All(publishes, a => Assert.Equal(OutboxTestHost.OpenedKey, a.GetTagItem("fs.efcore.outbox.message.type")));
        Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, publishes[0].Status);
        Assert.Equal("System.InvalidOperationException", publishes[0].GetTagItem("error.type"));
        Assert.Equal(System.Diagnostics.ActivityStatusCode.Unset, publishes[1].Status);
        Assert.Equal((await host.MessagesAsync())[0].Id.ToString(), publishes[1].GetTagItem("fs.efcore.outbox.message.id"));
    }

    [Fact]
    public async Task Without_WithTracing_no_activity_is_created()
    {
        using var activities = ActivityCollector.Start();
        using var host = OutboxTestHost.Build();
        await host.OpenAccountAsync("untraced");
        await host.Processor.ProcessPendingAsync(10, Ct);
        Assert.Empty(activities.Named("fs.efcore.outbox.publish"));
    }

    [Fact]
    public async Task A_cancelled_publish_propagates_and_keeps_the_lease()
    {
        using var host = OutboxTestHost.Build();
        await host.OpenAccountAsync("cancelled");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        host.Publisher.OnPublish = (_, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Processor.ProcessPendingAsync(10, cts.Token));

        var message = Assert.Single(await host.MessagesAsync());
        Assert.Equal(0, message.Attempts); // not a failure of the message
        Assert.Equal(TestHost.Start.UtcDateTime.AddMinutes(1), message.LockedUntil);
    }

    [Fact]
    public async Task The_processor_needs_the_mapping_and_a_publisher()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContext<UnmappedOutboxDbContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<UnmappedOutboxDbContext>().WithOutbox().Build();
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var unmapped = root.GetRequiredService<OutboxProcessor<UnmappedOutboxDbContext>>();
        Assert.Contains("ApplyOutbox()", (await Assert.ThrowsAsync<InvalidOperationException>(() => unmapped.ProcessPendingAsync(1, Ct))).Message);
        Assert.Contains("ApplyOutbox()", (await Assert.ThrowsAsync<InvalidOperationException>(() => unmapped.PurgeProcessedAsync(TimeSpan.Zero, Ct))).Message);

        using var host = OutboxTestHost.Build(services: s => s.RemoveAll<IOutboxPublisher>());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Processor.ProcessPendingAsync(1, Ct));
        Assert.Contains(nameof(IOutboxPublisher), ex.Message);
    }

    [Fact]
    public void The_processor_is_a_singleton_usable_from_a_hosted_service()
    {
        using var host = OutboxTestHost.Build();
        Assert.Same(host.Processor, host.Root.GetRequiredService<OutboxProcessor<OutboxDbContext>>());
        using var scope = host.CreateScope();
        Assert.Same(host.Processor, scope.ServiceProvider.GetRequiredService<OutboxProcessor<OutboxDbContext>>());
    }
}
