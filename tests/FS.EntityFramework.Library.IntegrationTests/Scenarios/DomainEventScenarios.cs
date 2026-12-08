using System.Data.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// Domain event handlers that query the scoped context of the save. A <c>DbContext</c> is not thread-safe: handlers
/// that run in parallel (<c>RunHandlersInParallel = true</c>) collide on it, which is why handlers run one after another
/// by default.
/// </summary>
public abstract class DomainEventScenarios(DatabaseServer server) : ProviderTest(server)
{
    private static Order PlacedOrder(string number)
    {
        var order = new Order { Number = number };
        order.Place();
        return order;
    }

    [Fact]
    public async Task By_default_handlers_that_query_the_context_run_one_after_another()
    {
        var host = Host(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<OrderPlaced, QueryingOrderPlacedHandlerOne>()
            .WithHandler<OrderPlaced, QueryingOrderPlacedHandlerTwo>().Complete());
        host.Db.Orders.Add(PlacedOrder("sequential"));

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["query-one", "query-two"], host.Events.Entries);
        Assert.Equal(1, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Fact]
    public async Task Parallel_handlers_that_query_the_shared_context_collide_and_the_isolated_failure_is_logged()
    {
        // Deterministic, no waiting: the first handler's query is held inside the provider's ExecuteReader (the gate
        // interceptor) until the second handler has tried its own query on the same context. EF Core's concurrency
        // detector rejects the second operation; with the default Isolate policy the save still succeeds, the handler's
        // work is lost and only the log tells.
        var logs = new CapturedLogs();
        var gate = new QueryGate();
        var host = Host(
            b => b.WithDomainEvents(o => o.RunHandlersInParallel = true).UsingDefaultDispatcher()
                .WithHandler<OrderPlaced, GatedQueryHandler>()
                .WithHandler<OrderPlaced, CollidingQueryHandler>().Complete(),
            services => services
                .AddSingleton(gate)
                .AddLogging(l => l.AddProvider(logs))
                .ConfigureDbContext<IntegrationDbContext>((sp, o) => o.AddInterceptors(sp.GetRequiredService<QueryGate>())));
        host.Db.Orders.Add(PlacedOrder("parallel"));

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["gated-query-started", "colliding-query-failed", "gated-query-finished"], host.Events.Entries);
        var failure = Assert.Single(logs.Errors(typeof(DomainEventDispatcher).FullName!));
        var collision = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("A second operation was started on this context instance", collision.Message, StringComparison.Ordinal);
        Assert.Equal(1, await host.FreshContext().Orders.CountAsync(Ct)); // isolated: the save went through
    }
}

public sealed class PostgresDomainEventTests(DatabaseServers servers) : DomainEventScenarios(servers.Postgres);

public sealed class SqlServerDomainEventTests(DatabaseServers servers) : DomainEventScenarios(servers.SqlServer);

public sealed class QueryingOrderPlacedHandlerOne(IntegrationDbContext context, EventLog log) : IDomainEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        _ = await context.Items.CountAsync(cancellationToken);
        log.Add("query-one");
    }
}

public sealed class QueryingOrderPlacedHandlerTwo(IntegrationDbContext context, EventLog log) : IDomainEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        _ = await context.Items.CountAsync(cancellationToken);
        log.Add("query-two");
    }
}

/// <summary>
/// Holds the command tagged <see cref="Tag"/> inside <c>ReaderExecutingAsync</c> (the query is running: EF Core's
/// concurrency detector is entered) until <see cref="Release"/> is completed.
/// </summary>
public sealed class QueryGate : DbCommandInterceptor
{
    public const string Tag = "fs-gated-query";

    public TaskCompletionSource InsideQuery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains(Tag, StringComparison.Ordinal))
        {
            InsideQuery.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        return result;
    }
}

/// <summary>Queries the shared context; its query is held by the <see cref="QueryGate"/>.</summary>
public sealed class GatedQueryHandler(IntegrationDbContext context, EventLog log) : IDomainEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("gated-query-started");
        _ = await context.Items.TagWith(QueryGate.Tag).CountAsync(cancellationToken);
        log.Add("gated-query-finished");
    }
}

/// <summary>Starts a query on the shared context while the gated one is still running, then releases the gate.</summary>
public sealed class CollidingQueryHandler(IntegrationDbContext context, EventLog log, QueryGate gate) : IDomainEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        await gate.InsideQuery.Task.WaitAsync(cancellationToken);
        try
        {
            _ = await context.Items.CountAsync(cancellationToken);
            log.Add("colliding-query-succeeded");
        }
        catch (InvalidOperationException)
        {
            log.Add("colliding-query-failed");
            throw;
        }
        finally
        {
            gate.Release.SetResult();
        }
    }
}

/// <summary>Records the exceptions of error log entries per category.</summary>
public sealed class CapturedLogs : ILoggerProvider
{
    private readonly List<(string Category, LogLevel Level, Exception? Exception)> _entries = [];

    public IReadOnlyList<Exception?> Errors(string category)
    {
        lock (_entries)
            return _entries.Where(e => e.Category == category && e.Level >= LogLevel.Error).Select(e => e.Exception).ToArray();
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturedLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner._entries)
                owner._entries.Add((category, logLevel, exception));
        }
    }
}
