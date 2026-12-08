using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.IntegrationTests.Infrastructure;

/// <summary>
/// Base of every scenario class. A scenario class is abstract and holds the tests; two sealed classes derive from it,
/// one per provider (<c>Postgres...</c> / <c>SqlServer...</c>), so every test runs against both servers and a failure
/// names its provider.
/// <para>
/// Isolation: each test class owns a database on the shared container (<see cref="ClassDatabase"/>, created before
/// the first test), and every test starts by emptying all of its tables in one batch. Tests of a class run one after
/// another; classes run in parallel on different databases.
/// </para>
/// </summary>
public abstract class ProviderTest(DatabaseServer server) : IAsyncLifetime
{
    private readonly List<IntegrationHost> _hosts = [];

    protected DatabaseServer Server => server;

    protected string ConnectionString { get; private set; } = string.Empty;

    public virtual async ValueTask InitializeAsync()
    {
        if (server.SkipReason != null)
            Assert.Skip($"{server.Name}: {server.SkipReason}");

        var database = server.DatabaseFor(GetType().Name);
        ConnectionString = database.ConnectionString;
        await using var db = NewContext();
        await db.Database.ExecuteSqlRawAsync(database.ResetSql, Ct);
    }

    public sealed class ColumnInfo
    {
        public string Type { get; set; } = string.Empty;
        public int? Length { get; set; }
    }

    /// <summary>Data type and length of a column, as information_schema reports it.</summary>
    protected static async Task<ColumnInfo> Column(DbContext db, string table, string column) =>
        await db.Database.SqlQuery<ColumnInfo>(
                $"""SELECT CAST(data_type AS varchar(128)) AS "Type", CAST(character_maximum_length AS int) AS "Length" FROM information_schema.columns WHERE table_name = {table} AND column_name = {column}""")
            .SingleAsync(Ct);

    /// <summary>Assert.Equal for key lists (a collection expression would bind to the span overload).</summary>
    protected static void AssertIds<TKey>(TKey[] expected, IEnumerable<TKey> actual) => Assert.Equal(expected, actual);

    /// <summary>A host (library services over this class's database) disposed after the test.</summary>
    protected IntegrationHost Host(Action<IFSEntityFrameworkBuilder>? configure = null, Action<IServiceCollection>? services = null)
    {
        var host = IntegrationHost.Build(server, ConnectionString, configure, services);
        _hosts.Add(host);
        return host;
    }

    /// <summary>A bare context without any library interceptor: seeds and inspects rows as they are stored.</summary>
    protected IntegrationDbContext NewContext() => IntegrationHost.CreateContext(server, ConnectionString);

    /// <summary>Runs <paramref name="seed"/> on a bare context and saves.</summary>
    protected async Task SeedAsync(Action<IntegrationDbContext> seed)
    {
        await using var db = NewContext();
        seed(db);
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
    }
}
