using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.UlidGenerator.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyFixture(typeof(DatabaseServers))]

namespace FS.EntityFramework.Library.IntegrationTests.Infrastructure;

/// <summary>
/// The assembly fixture: starts the PostgreSQL and SQL Server containers in parallel (one each per test run), then
/// creates every test class's database and warms each provider up, all before the first test. Tests therefore measure
/// only their own work.
/// <para>
/// Test classes are matched to a server by name: every concrete <see cref="ProviderTest"/> is named
/// <c>Postgres...</c> or <c>SqlServer...</c> (checked here).
/// </para>
/// </summary>
public sealed class DatabaseServers : IAsyncLifetime
{
    public PostgresServer Postgres { get; } = new();

    public SqlServerServer SqlServer { get; } = new();

    public async ValueTask InitializeAsync()
    {
        var context = TestContext.Current;
        var testClasses = typeof(DatabaseServers).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsClass: true } && typeof(ProviderTest).IsAssignableFrom(t))
            .Select(t => t.Name)
            .ToList();
        var unmatched = testClasses.Where(n => !n.StartsWith("Postgres", StringComparison.Ordinal) &&
                                               !n.StartsWith("SqlServer", StringComparison.Ordinal)).ToList();
        if (unmatched.Count > 0)
            throw new InvalidOperationException($"Provider test classes must start with 'Postgres' or 'SqlServer': {string.Join(", ", unmatched)}");

        await Task.WhenAll(Prepare(Postgres, "Postgres"), Prepare(SqlServer, "SqlServer"));
        return;

        async Task Prepare(DatabaseServer server, string prefix)
        {
            await server.StartAsync(context);
            if (server.SkipReason != null)
                return;
            var classes = testClasses.Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            await server.PrepareAsync(context, classes, WarmUpAsync, context.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(Postgres.DisposeAsync().AsTask(), SqlServer.DisposeAsync().AsTask());
    }

    /// <summary>
    /// Runs the main code paths once per provider (model building, query compilation, interceptors, provider type
    /// mappings) on a database no test uses. It asserts nothing.
    /// </summary>
    private static async Task WarmUpAsync(DatabaseServer server, string connectionString)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var seed = IntegrationHost.CreateContext(server, connectionString))
        {
            Seed.Items(seed);
            await seed.SaveChangesAsync(ct);
        }

        await using var host = IntegrationHost.Build(server, connectionString, b => b
            .WithAudit().UsingStaticUser("warm-up")
            .WithGuidV7()
            .WithUlid()
            .WithDomainEvents().UsingDefaultDispatcher().WithHandler<OrderLineAdded, OrderLineAddedHandler>().Complete()
            .WithDomainDrivenDesign().WithRepository<Order, Guid>().Complete());

        var items = host.UnitOfWork.GetRepository<Item, int>();
        await items.GetPagedAsync(0, 2, orderBy: q => q.OrderBy(i => i.Name), cancellationToken: ct);
        await items.GetCursorPagedAsync<int>(2, 1, 0, i => i.Id, cancellationToken: ct);
        await items.GetCursorPagedAsync<string>(2, "a", null, i => i.Name, cancellationToken: ct);
        await host.Db.Items.ApplyFilter(new FilterModel
        {
            Filters =
            [
                new FilterItem("Name", FilterOperator.Contains, "a"), new FilterItem("Stock", FilterOperator.In, "1,2"),
                new FilterItem("Category.Department.Name", FilterOperator.NotEquals, "x")
            ]
        }).ToListAsync(ct);

        var order = new Order { Number = "W-1" };
        order.AddLine(1, 1);
        host.Db.Orders.Add(order);
        host.Db.Parcels.Add(new Parcel { Label = "w" });
        host.Db.Gadgets.Add(new Gadget { Name = "w" });
        await host.Db.SaveChangesAsync(ct);

        var orders = host.Services.GetRequiredService<IDomainRepository<Order, Guid>>();
        await orders.FindAsync(new TestSpec<Order>().Inc(o => o.Lines).Inc(o => o.Notes).Split(), ct);

        await host.UnitOfWork.BeginTransactionAsync();
        await items.DeleteAsync(1, saveChanges: true, ct);
        await items.RestoreAsync(1, saveChanges: true, ct);
        await host.UnitOfWork.CommitTransactionAsync();
    }
}

/// <summary>The database of one test class on a shared server: its connection string and its reset batch.</summary>
public sealed class ClassDatabase(string connectionString, string resetSql)
{
    public string ConnectionString { get; } = connectionString;

    /// <summary>Deletes every row of every table in one batch (see <see cref="IntegrationDbContext.BuildResetSql"/>).</summary>
    public string ResetSql { get; } = resetSql;

    internal static async Task<ClassDatabase> CreateAsync(DatabaseServer server, string databaseName, CancellationToken cancellationToken)
    {
        var connectionString = server.ConnectionString(databaseName);
        await using var db = IntegrationHost.CreateContext(server, connectionString);
        await db.Database.EnsureCreatedAsync(cancellationToken); // creates the database and its tables
        return new ClassDatabase(connectionString, db.BuildResetSql());
    }

    /// <summary>"fsef_" + the lower-cased class name, cut to PostgreSQL's 63-character identifier limit.</summary>
    internal static string DatabaseName(string testClassName)
    {
        var name = "fsef_" + testClassName.ToLowerInvariant();
        return name.Length <= 63 ? name : name[..63];
    }
}
