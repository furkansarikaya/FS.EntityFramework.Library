using System.Collections.Concurrent;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// Transactional outbox on real servers: the rows commit or roll back with the business data, timestamps are stored
/// identically (whole microseconds), messages are published in write order (SQL Server orders GUIDs differently, so the
/// order must not depend on the id), and the optimistic claim keeps two processors from publishing a message twice.
/// </summary>
public abstract class OutboxScenarios(DatabaseServer server) : ProviderTest(server)
{
    private const string ShippedKey = "orders.shipped.v1";

    private IntegrationHost OutboxHost(OutboxPublisher publisher, OutboxClaimGate? gate = null) =>
        Host(b =>
            {
                b.WithOutbox(o => o.RegisterType<OrderShipped>(ShippedKey));
                if (gate != null)
                    b.WithInterceptor<OutboxClaimGate>(ServiceLifetime.Singleton);
            },
            s =>
            {
                s.AddSingleton<IOutboxPublisher>(publisher);
                if (gate != null)
                    s.AddSingleton(gate);
            });

    private static DateTime Microseconds(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);

    [Fact]
    public async Task Rows_commit_with_the_business_data_and_roll_back_with_it()
    {
        var existing = Guid.Parse("0190d000-0000-7000-8000-0000000000a1");
        await SeedAsync(db => db.Orders.Add(new Order(existing) { Number = "SEED" }));
        var host = OutboxHost(new OutboxPublisher());

        var failing = host.Db;
        var shipped = new Order { Number = "O-1" };
        shipped.Ship(1);
        failing.Orders.AddRange(shipped, new Order(existing) { Number = "DUPLICATE" }); // primary key violation
        await Assert.ThrowsAsync<DbUpdateException>(() => failing.SaveChangesAsync(Ct));

        await using (var db = NewContext())
        {
            Assert.Equal(0, await db.OutboxMessages.CountAsync(Ct));
            Assert.Equal(1, await db.Orders.CountAsync(Ct));
        }

        var saving = host.FreshContext();
        var order = new Order { Number = "O-2" };
        order.Ship(2);
        saving.Orders.Add(order);
        await saving.SaveChangesAsync(Ct);

        await using var check = NewContext();
        var message = await check.OutboxMessages.SingleAsync(Ct);
        Assert.Equal(ShippedKey, message.Type);
        // Whole microseconds on both providers; one microsecond after the message of the failed save (same clock)
        Assert.Equal(Microseconds(IntegrationHost.Start).AddTicks(10), DateTime.SpecifyKind(message.OccurredAt, DateTimeKind.Utc));
        Assert.Contains("\"number\":\"O-2\"", message.Payload);
        Assert.Equal(1, await check.Orders.CountAsync(o => o.Id == order.Id, Ct));
    }

    [Fact]
    public async Task Messages_are_published_in_write_order()
    {
        var publisher = new OutboxPublisher();
        var host = OutboxHost(publisher);
        var order = new Order { Number = "SEQ" };
        for (var i = 1; i <= 8; i++)
            order.Ship(i); // one save, the clock does not move
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        var processor = host.Root.GetRequiredService<OutboxProcessor<IntegrationDbContext>>();
        Assert.Equal(3, await processor.ProcessPendingAsync(3, Ct));
        Assert.Equal(5, await processor.ProcessPendingAsync(10, Ct));

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], publisher.Published.Select(e => ((OrderShipped)e.Message).Sequence));
        Assert.All(publisher.Published, e => Assert.Equal(DateTimeKind.Utc, e.OccurredAt.Kind));
    }

    [Fact]
    public async Task Two_processors_that_read_the_same_message_publish_it_once()
    {
        var publisher = new OutboxPublisher();
        var gate = new OutboxClaimGate();
        var host = OutboxHost(publisher, gate);
        var order = new Order { Number = "RACE" };
        order.Ship(1);
        order.Ship(2);
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);
        var processor = host.Root.GetRequiredService<OutboxProcessor<IntegrationDbContext>>();

        // Own scopes, contexts and connections. The first run takes only the oldest message.
        var first = Task.Run(() => processor.ProcessPendingAsync(1, Ct), Ct);
        await gate.FirstArrived.Task;
        var second = Task.Run(() => processor.ProcessPendingAsync(10, Ct), Ct);
        Assert.Equal(1, await first);
        gate.ReleaseSecond.SetResult(); // its copy of the oldest message is stale: conflict, skipped
        Assert.Equal(1, await second);

        Assert.Equal([1, 2], publisher.Published.Select(e => ((OrderShipped)e.Message).Sequence));
        await using var db = NewContext();
        Assert.All(await db.OutboxMessages.ToListAsync(Ct), m =>
        {
            Assert.NotNull(m.ProcessedAt);
            Assert.Equal(0, m.Attempts);
        });
    }

    [Fact]
    public async Task Purge_deletes_processed_rows_with_a_set_based_delete()
    {
        var publisher = new OutboxPublisher();
        var host = OutboxHost(publisher);
        var order = new Order { Number = "PURGE" };
        order.Ship(1);
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);
        var processor = host.Root.GetRequiredService<OutboxProcessor<IntegrationDbContext>>();
        await processor.ProcessPendingAsync(10, Ct);
        order.Ship(2);
        await host.Db.SaveChangesAsync(Ct); // pending
        host.Time.Advance(TimeSpan.FromDays(8));

        Assert.Equal(1, await processor.PurgeProcessedAsync(TimeSpan.FromDays(7), Ct));

        await using var db = NewContext();
        var left = await db.OutboxMessages.SingleAsync(Ct);
        Assert.Null(left.ProcessedAt);
    }

    [Fact]
    public async Task Dead_letters_are_requeued_with_a_set_based_update()
    {
        var publisher = new OutboxPublisher();
        var host = Host(b => b.WithOutbox(o =>
            {
                o.RegisterType<OrderShipped>(ShippedKey);
                o.MaxAttempts = 1;
            }),
            s => s.AddSingleton<IOutboxPublisher>(publisher));
        var order = new Order { Number = "REQUEUE" };
        order.Ship(1);
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);
        var processor = host.Root.GetRequiredService<OutboxProcessor<IntegrationDbContext>>();
        publisher.Fail = true;
        await processor.ProcessPendingAsync(10, Ct); // dead-lettered at once (MaxAttempts 1)

        Assert.Equal(1, await processor.RequeueDeadLetteredAsync(m => m.Type == ShippedKey, Ct));
        publisher.Fail = false;
        Assert.Equal(1, await processor.ProcessPendingAsync(10, Ct));

        await using var db = NewContext();
        var message = await db.OutboxMessages.SingleAsync(Ct);
        Assert.Equal((0, 1, (DateTime?)null), (message.Attempts, message.ClaimCount, message.DeadLetteredAt));
        Assert.NotNull(message.ProcessedAt);
    }
}

/// <summary>Records published envelopes; fails while <see cref="Fail"/> is set.</summary>
public sealed class OutboxPublisher : IOutboxPublisher
{
    private readonly ConcurrentQueue<OutboxEnvelope> _published = new();

    public bool Fail { get; set; }

    public IReadOnlyList<OutboxEnvelope> Published => _published.ToArray();

    public ValueTask PublishAsync(OutboxEnvelope envelope, CancellationToken cancellationToken)
    {
        if (Fail)
            throw new InvalidOperationException("broker down");
        _published.Enqueue(envelope);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Holds the first claim save until a second one arrives, and the second until the test releases it, so both
/// processors read the row before either claims it (no timers, no polling).
/// </summary>
public sealed class OutboxClaimGate : SaveChangesInterceptor
{
    private int _claims;

    public TaskCompletionSource FirstArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SecondArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var claim = eventData.Context!.ChangeTracker.Entries<OutboxMessage>()
            .Any(e => e.State == EntityState.Modified && e.Entity.LockedUntil != null);
        if (!claim)
            return result;

        switch (Interlocked.Increment(ref _claims))
        {
            case 1:
                FirstArrived.SetResult();
                await SecondArrived.Task;
                break;
            case 2:
                SecondArrived.SetResult();
                await ReleaseSecond.Task;
                break;
        }

        return result;
    }
}

public sealed class PostgresOutboxTests(DatabaseServers servers) : OutboxScenarios(servers.Postgres);

public sealed class SqlServerOutboxTests(DatabaseServers servers) : OutboxScenarios(servers.SqlServer);
