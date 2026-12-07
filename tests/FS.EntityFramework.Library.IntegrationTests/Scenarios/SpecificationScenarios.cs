using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// DomainRepository with specifications: Include/ThenInclude chains, split queries (one SQL command per collection
/// include, counted on the wire) and paging, on real SQL.
/// </summary>
public abstract class SpecificationScenarios(DatabaseServer server) : ProviderTest(server)
{
    public static readonly Guid OrderA = Guid.Parse("0190a000-0000-7000-8000-00000000000a");
    public static readonly Guid OrderB = Guid.Parse("0190b000-0000-7000-8000-00000000000b");
    public static readonly Guid OrderC = Guid.Parse("0190c000-0000-7000-8000-00000000000c");

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await SeedAsync(Seed.Items);
        await SeedAsync(db =>
        {
            var a = new Order(OrderA) { Number = "A-1" };
            a.Lines.Add(new OrderLine { ItemId = 1, Quantity = 2 });
            a.Lines.Add(new OrderLine { ItemId = 2, Quantity = 1 });
            a.Lines.Add(new OrderLine { ItemId = 3, Quantity = 5 });
            a.Notes.Add(new OrderNote { Text = "gift" });
            a.Notes.Add(new OrderNote { Text = "fragile" });
            var b = new Order(OrderB) { Number = "B-2" };
            b.Lines.Add(new OrderLine { ItemId = 3, Quantity = 1 });
            var c = new Order(OrderC) { Number = "C-3" };
            db.Orders.AddRange(a, b, c);
        });
    }

    private (IntegrationHost Host, IDomainRepository<Order, Guid> Orders) Domain()
    {
        var host = Host(b => b.WithDomainDrivenDesign().WithRepository<Order, Guid>().Complete());
        return (host, host.Services.GetRequiredService<IDomainRepository<Order, Guid>>());
    }

    [Fact]
    public async Task ThenInclude_chain_loads_references_two_levels_below_a_collection()
    {
        var (_, orders) = Domain();
        var spec = new TestSpec<Order>(o => o.Number == "A-1");
        spec.IncMany(o => o.Lines).ThenInclude(l => l.Item!).ThenInclude(i => i.Category!);

        var order = Assert.Single(await orders.FindAsync(spec, Ct));

        Assert.Equal(3, order.Lines.Count);
        Assert.Equal(["Alpha", "Gamma", "beta"], order.Lines.Select(l => l.Item!.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["Games", "Tools", "Tools"], order.Lines.Select(l => l.Item!.Category!.Name).Order(StringComparer.Ordinal));
        Assert.Empty(order.Notes);
    }

    [Fact]
    public async Task Split_query_runs_one_command_per_collection_include()
    {
        var (host, orders) = Domain();

        var single = new TestSpec<Order>(o => o.Number == "A-1").Inc(o => o.Lines).Inc(o => o.Notes);
        host.Commands.Reset();
        var joined = Assert.Single(await orders.FindAsync(single, Ct));
        Assert.Equal(1, host.Commands.Queries);

        var split = new TestSpec<Order>(o => o.Number == "A-1").Inc(o => o.Lines).Inc(o => o.Notes).Split();
        host.Commands.Reset();
        var separate = Assert.Single(await orders.FindAsync(split, Ct));
        Assert.Equal(3, host.Commands.Queries);

        Assert.Equal((3, 2), (joined.Lines.Count, joined.Notes.Count));
        Assert.Equal((3, 2), (separate.Lines.Count, separate.Notes.Count));
    }

    [Fact]
    public async Task Paged_specification_with_ordering_and_split_includes()
    {
        var (host, orders) = Domain();
        var spec = new TestSpec<Order>().Inc(o => o.Lines).Split().Desc(o => o.Number).Page(0, 2);

        host.Commands.Reset();
        var page = await orders.FindPagedAsync(spec, Ct);

        Assert.Equal(3, page.Count);
        Assert.Equal(["C-3", "B-2"], page.Items.Select(o => o.Number));
        Assert.Equal([0, 1], page.Items.Select(o => o.Lines.Count));
        Assert.Equal(1, await orders.CountAsync(new TestSpec<Order>(o => o.Lines.Any(l => l.Quantity >= 5)), Ct));
    }
}

public sealed class PostgresSpecificationTests(DatabaseServers servers) : SpecificationScenarios(servers.Postgres);

public sealed class SqlServerSpecificationTests(DatabaseServers servers) : SpecificationScenarios(servers.SqlServer);
