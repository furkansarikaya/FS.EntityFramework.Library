using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>
/// A real service container configured through the library's fluent API, over a private SQLite in-memory database.
/// Every test builds its own harness, so no state (connection, container, clock, event log) is shared between tests.
/// </summary>
public sealed class TestHarness : IDisposable
{
    private readonly List<IServiceScope> _scopes = [];

    internal TestHarness(FakeTimeProvider time, SqliteConnection connection, ServiceProvider root, CommandCounter commands)
    {
        Time = time;
        Connection = connection;
        Root = root;
        Commands = commands;
        Scope = CreateScope();
    }

    /// <summary>The only clock the library sees. Time moves only through <see cref="FakeTimeProvider.Advance"/>.</summary>
    public FakeTimeProvider Time { get; }

    /// <summary>The open SQLite in-memory connection; the database lives as long as this connection.</summary>
    public SqliteConnection Connection { get; }

    public ServiceProvider Root { get; }

    /// <summary>Counts the SQL commands the contexts of this harness execute.</summary>
    public CommandCounter Commands { get; }

    /// <summary>The default scope (one per test), like one HTTP request.</summary>
    public IServiceScope Scope { get; }

    public IServiceProvider Services => Scope.ServiceProvider;

    public TestDbContext Db => Services.GetRequiredService<TestDbContext>();

    public IUnitOfWork UnitOfWork => Services.GetRequiredService<IUnitOfWork>();

    public EventLog Events => Root.GetRequiredService<EventLog>();

    public IServiceScope CreateScope()
    {
        var scope = Root.CreateScope();
        _scopes.Add(scope);
        return scope;
    }

    /// <summary>A context from a fresh scope: reads what is really stored, not what the default scope tracks.</summary>
    public TestDbContext FreshContext() => CreateScope().ServiceProvider.GetRequiredService<TestDbContext>();

    public void Dispose()
    {
        foreach (var scope in _scopes)
            scope.Dispose();
        Root.Dispose();
        Connection.Dispose();
    }
}

internal static class TestHost
{
    /// <summary>The fake clock's start: a fixed instant, far from any real "now".</summary>
    public static readonly DateTimeOffset Start = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    /// <summary>
    /// Builds a harness: FakeTimeProvider registered as TimeProvider, TestDbContext over a new SQLite in-memory
    /// connection, <c>AddFSEntityFramework&lt;TestDbContext&gt;()</c> + <paramref name="configure"/> + <c>Build()</c>,
    /// and the schema created with EnsureCreated.
    /// </summary>
    public static TestHarness Build(
        Action<IFSEntityFrameworkBuilder>? configure = null,
        Action<IServiceCollection>? services = null)
    {
        var time = new FakeTimeProvider(Start);
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var commands = new CommandCounter();

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<TimeProvider>(time);
        collection.AddSingleton(new EventLog());
        collection.AddSingleton(new GateHolder());
        collection.AddDbContext<TestDbContext>(o => o.UseSqlite(connection).AddInterceptors(commands));
        collection.AddScoped<DbContext>(sp => sp.GetRequiredService<TestDbContext>());
        services?.Invoke(collection);

        var builder = collection.AddFSEntityFramework<TestDbContext>();
        configure?.Invoke(builder);
        builder.Build();

        var root = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var harness = new TestHarness(time, connection, root, commands);
        harness.Db.Database.EnsureCreated();
        commands.Reset();
        return harness;
    }
}
