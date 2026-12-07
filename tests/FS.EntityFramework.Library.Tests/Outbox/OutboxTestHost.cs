using System.Collections.Concurrent;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Outbox;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Outbox;

// ===== model =====

/// <summary>Aggregate raising integration events (and a plain domain event) through the aggregate API.</summary>
public class Account : AggregateRoot
{
    public Account() : base(TestHost.Start)
    {
    }

    public string Name { get; set; } = string.Empty;
    public decimal Balance { get; set; }

    public void Open() => RaiseDomainEvent(new AccountOpened(Id, Name));

    public void Deposit(decimal amount, Guid? correlationId = null)
    {
        Balance += amount;
        RaiseDomainEvent(new FundsDeposited(Id, amount, correlationId));
    }

    /// <summary>A domain event only: never written to the outbox.</summary>
    public void Note(string text) => RaiseDomainEvent(new AccountNoted(Id, text));

    public void Raise(IDomainEvent domainEvent) => RaiseDomainEvent(domainEvent);
}

/// <summary>Auditable entity (audit interaction).</summary>
public class LedgerEntry : BaseAuditableEntity<int>
{
    public string Text { get; set; } = string.Empty;
}

/// <summary>Integration event derived from <see cref="DomainEvent"/>: EventId/OccurredOn must survive the round trip.</summary>
public sealed class AccountOpened(Guid accountId, string name) : DomainEvent(TestHost.Start.UtcDateTime), IIntegrationEvent
{
    public Guid AccountId { get; } = accountId;
    public string Name { get; } = name;
}

/// <summary>Record integration event with its own identity and a correlation identifier.</summary>
public sealed record FundsDeposited(Guid AccountId, decimal Amount, Guid? CorrelationId) : IIntegrationEvent
{
    public Guid EventId { get; init; } = Guid.CreateVersion7(TestHost.Start);
    public DateTime OccurredOn { get; init; } = TestHost.Start.UtcDateTime;
}

/// <summary>Integration event without a registered type key.</summary>
public sealed record UnregisteredEvent(int Value) : IIntegrationEvent
{
    public Guid EventId { get; init; } = Guid.CreateVersion7(TestHost.Start);
    public DateTime OccurredOn { get; init; } = TestHost.Start.UtcDateTime;
}

public sealed class AccountNoted(Guid accountId, string text) : DomainEvent(TestHost.Start.UtcDateTime)
{
    public Guid AccountId { get; } = accountId;
    public string Text { get; } = text;
}

public class OutboxDbContext(DbContextOptions<OutboxDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(b =>
        {
            b.Property(a => a.Name).IsRequired();
            b.Ignore(a => a.DomainEvents);
        });
        modelBuilder.ApplyOutbox();
        modelBuilder.ApplyAuditTrail();
    }
}

/// <summary>Same entities, no <c>ApplyOutbox()</c>.</summary>
public class UnmappedOutboxDbContext(DbContextOptions<UnmappedOutboxDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Account>(b =>
        {
            b.Property(a => a.Name).IsRequired();
            b.Ignore(a => a.DomainEvents);
        });
}

// ===== publisher, handlers, gates =====

/// <summary>
/// Records published envelopes. <see cref="OnPublish"/> lets a test fail or hold a publish (gates, no timers).
/// Singleton per harness.
/// </summary>
public sealed class RecordingPublisher : IOutboxPublisher
{
    private readonly ConcurrentQueue<OutboxEnvelope> _published = new();

    public Func<OutboxEnvelope, CancellationToken, Task>? OnPublish { get; set; }

    public IReadOnlyList<OutboxEnvelope> Published => _published.ToArray();

    public async ValueTask PublishAsync(OutboxEnvelope envelope, CancellationToken cancellationToken)
    {
        if (OnPublish != null)
            await OnPublish(envelope, cancellationToken);
        _published.Enqueue(envelope);
    }
}

/// <summary>In-process handler of an integration event (it is a domain event too).</summary>
public sealed class AccountOpenedHandler(EventLog log) : IDomainEventHandler<AccountOpened>
{
    public Task Handle(AccountOpened domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("opened:" + domainEvent.Name);
        return Task.CompletedTask;
    }
}

/// <summary>Handler of a plain domain event that raises an integration event on the tracked aggregate.</summary>
public sealed class AccountNotedHandler(OutboxDbContext db, EventLog log) : IDomainEventHandler<AccountNoted>
{
    public Task Handle(AccountNoted domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("noted:" + domainEvent.Text);
        var account = db.ChangeTracker.Entries<Account>().Single(e => e.Entity.Id == domainEvent.AccountId).Entity;
        account.Deposit(1);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Holds the first claim save until a second one arrives, and the second until the test releases it: both
/// processors have read the row before either claimed it (no timers, no polling).
/// </summary>
public sealed class ClaimGate : SaveChangesInterceptor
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

// ===== host =====

/// <summary>
/// Like <see cref="TestHost"/>, for <see cref="OutboxDbContext"/>: a real container configured through the fluent API
/// with <c>WithOutbox()</c>, a <see cref="FakeTimeProvider"/>, a private SQLite in-memory connection and a
/// <see cref="RecordingPublisher"/>. Nothing is shared between tests.
/// </summary>
public sealed class OutboxHarness : IDisposable
{
    private readonly List<IServiceScope> _scopes = [];

    internal OutboxHarness(FakeTimeProvider time, SqliteConnection connection, ServiceProvider root)
    {
        Time = time;
        Connection = connection;
        Root = root;
        Scope = CreateScope();
    }

    public FakeTimeProvider Time { get; }
    public SqliteConnection Connection { get; }
    public ServiceProvider Root { get; }
    public IServiceScope Scope { get; }
    public OutboxDbContext Db => Scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
    public RecordingPublisher Publisher => Root.GetRequiredService<RecordingPublisher>();
    public EventLog Events => Root.GetRequiredService<EventLog>();
    public OutboxProcessor<OutboxDbContext> Processor => Root.GetRequiredService<OutboxProcessor<OutboxDbContext>>();

    public IServiceScope CreateScope()
    {
        var scope = Root.CreateScope();
        _scopes.Add(scope);
        return scope;
    }

    public OutboxDbContext FreshContext() => CreateScope().ServiceProvider.GetRequiredService<OutboxDbContext>();

    /// <summary>The stored messages, oldest first, read without tracking.</summary>
    public async Task<List<OutboxMessage>> MessagesAsync() =>
        await FreshContext().OutboxMessages.AsNoTracking().OrderBy(m => m.OccurredAt).ToListAsync(Ct);

    public void Dispose()
    {
        foreach (var scope in _scopes)
            scope.Dispose();
        Root.Dispose();
        Connection.Dispose();
    }
}

internal static class OutboxTestHost
{
    public const string OpenedKey = "accounts.opened.v1";
    public const string DepositedKey = "accounts.deposited.v1";

    public static void DefaultTypes(OutboxOptions options) =>
        options.RegisterType<AccountOpened>(OpenedKey).RegisterType<FundsDeposited>(DepositedKey);

    public static OutboxHarness Build(
        Action<IFSEntityFrameworkBuilder>? configure = null,
        Action<IServiceCollection>? services = null,
        Action<OutboxOptions>? outbox = null,
        bool pooled = false,
        params IInterceptor[] interceptors)
    {
        var time = new FakeTimeProvider(TestHost.Start);
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<TimeProvider>(time);
        collection.AddSingleton(new EventLog());
        collection.AddSingleton<RecordingPublisher>();
        collection.AddSingleton<IOutboxPublisher>(sp => sp.GetRequiredService<RecordingPublisher>());
        if (pooled)
            collection.AddDbContextPool<OutboxDbContext>(o => o.UseSqlite(connection).AddInterceptors(interceptors), poolSize: 1);
        else
            collection.AddDbContext<OutboxDbContext>(o => o.UseSqlite(connection).AddInterceptors(interceptors));
        services?.Invoke(collection);

        var builder = collection.AddFSEntityFramework<OutboxDbContext>();
        builder.WithOutbox(outbox ?? DefaultTypes);
        configure?.Invoke(builder);
        builder.Build();

        var root = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var harness = new OutboxHarness(time, connection, root);
        using (var scope = root.CreateScope())
            scope.ServiceProvider.GetRequiredService<OutboxDbContext>().Database.EnsureCreated();
        return harness;
    }

    /// <summary>Saves a new account that raised <see cref="AccountOpened"/>; returns it.</summary>
    public static async Task<Account> OpenAccountAsync(this OutboxHarness host, string name)
    {
        using var scope = host.Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        var account = new Account { Name = name };
        account.Open();
        db.Accounts.Add(account);
        await db.SaveChangesAsync(Ct);
        return account;
    }
}
