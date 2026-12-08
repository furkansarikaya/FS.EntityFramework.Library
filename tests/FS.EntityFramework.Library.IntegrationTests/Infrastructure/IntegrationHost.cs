using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.IntegrationTests.Infrastructure;

/// <summary>
/// A real service container configured through the library's fluent API over one provider. Every test builds its own
/// host, so no clock, event log, command counter or scope is shared between tests; only the class database is.
/// </summary>
public sealed class IntegrationHost : IAsyncDisposable
{
    /// <summary>The fake clock's start: a fixed instant with a sub-microsecond part (precision checks).</summary>
    public static readonly DateTimeOffset Start = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1_234_567);

    private readonly List<AsyncServiceScope> _scopes = [];

    private IntegrationHost(DatabaseServer server, FakeTimeProvider time, ServiceProvider root, CommandCounter commands)
    {
        Server = server;
        Time = time;
        Root = root;
        Commands = commands;
        Scope = CreateScope();
    }

    public DatabaseServer Server { get; }

    /// <summary>The only clock the library sees. Time moves only through <see cref="FakeTimeProvider.Advance"/>.</summary>
    public FakeTimeProvider Time { get; }

    public ServiceProvider Root { get; }

    /// <summary>Counts the SQL commands the contexts of this host execute.</summary>
    public CommandCounter Commands { get; }

    /// <summary>The default scope (one per test), like one HTTP request.</summary>
    public AsyncServiceScope Scope { get; }

    public IServiceProvider Services => Scope.ServiceProvider;

    public IntegrationDbContext Db => Services.GetRequiredService<IntegrationDbContext>();

    public IUnitOfWork UnitOfWork => Services.GetRequiredService<IUnitOfWork>();

    public EventLog Events => Root.GetRequiredService<EventLog>();

    public AsyncServiceScope CreateScope()
    {
        var scope = Root.CreateAsyncScope();
        _scopes.Add(scope);
        return scope;
    }

    /// <summary>A context from a fresh scope (its own connection): reads what is really committed.</summary>
    public IntegrationDbContext FreshContext() => CreateScope().ServiceProvider.GetRequiredService<IntegrationDbContext>();

    public static IntegrationHost Build(
        DatabaseServer server,
        string connectionString,
        Action<IFSEntityFrameworkBuilder>? configure = null,
        Action<IServiceCollection>? services = null)
    {
        var time = new FakeTimeProvider(Start);
        var commands = new CommandCounter();

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<TimeProvider>(time);
        collection.AddSingleton(new EventLog());
        collection.AddDbContext<IntegrationDbContext>(o =>
        {
            server.UseProvider(o, connectionString);
            o.AddInterceptors(commands);
        });
        collection.AddScoped<DbContext>(sp => sp.GetRequiredService<IntegrationDbContext>());
        services?.Invoke(collection);

        var builder = collection.AddFSEntityFramework<IntegrationDbContext>();
        configure?.Invoke(builder);
        builder.Build();

        var root = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        return new IntegrationHost(server, time, root, commands);
    }

    /// <summary>A bare context (no library services) for schema creation.</summary>
    internal static IntegrationDbContext CreateContext(DatabaseServer server, string connectionString)
    {
        var options = new DbContextOptionsBuilder<IntegrationDbContext>();
        server.UseProvider(options, connectionString);
        return new IntegrationDbContext(options.Options);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var scope in _scopes)
            await scope.DisposeAsync();
        await Root.DisposeAsync();
    }
}
