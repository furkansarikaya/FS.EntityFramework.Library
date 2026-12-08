using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Repositories;

/// <summary>Streaming and the repository API additions of 11.0 (GetByIdsAsync, MaxBy/MinBy, domain specifications, ...).</summary>
public sealed class RepositoryFeatureTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build();
    private readonly IRepository<Product, int> _products;

    public RepositoryFeatureTests()
    {
        Seed.NumberedProducts(_host.Db, 10);
        _products = _host.UnitOfWork.GetRepository<Product, int>();
        _host.Commands.Reset();
    }

    public void Dispose() => _host.Dispose();

    private static async Task<List<T>> ToList<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source.WithCancellation(Ct))
            list.Add(item);
        return list;
    }

    [Fact]
    public async Task StreamAsync_runs_nothing_until_enumerated_and_does_not_track()
    {
        var stream = _products.StreamAsync(p => p.Id > 7, q => q.OrderByDescending(p => p.Id), Ct);
        Assert.Empty(_host.Commands.Commands);

        var found = await ToList(stream);

        Assert.Equal([10, 9, 8], found.Select(p => p.Id));
        Assert.Single(_host.Commands.Commands);
        Assert.Empty(_host.Db.ChangeTracker.Entries<Product>());
    }

    [Fact]
    public async Task StreamAsync_reads_rows_as_they_are_consumed()
    {
        await using var enumerator = _products.StreamAsync(orderBy: q => q.OrderBy(p => p.Id), cancellationToken: Ct).GetAsyncEnumerator(Ct);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(1, enumerator.Current.Id);
        Assert.Single(_host.Commands.Commands); // one open reader, not one query per row
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(2, enumerator.Current.Id);
    }

    [Fact]
    public async Task StreamAsync_projects_and_streams_specifications()
    {
        var names = await ToList(_products.StreamAsync(p => p.Stock <= 2, p => p.Name, q => q.OrderBy(p => p.Id), Ct));
        var bySpec = await ToList(_products.StreamAsync(new TestSpec<Product>(p => p.Id > 8).Desc(p => p.Id), Ct));
        var tracked = await ToList(_products.StreamAsync(new TestSpec<Product>(p => p.Id == 1).Tracking(), Ct));

        Assert.Equal(["P01", "P02"], names);
        Assert.Equal([10, 9], bySpec.Select(p => p.Id));
        Assert.Same(tracked[0], Assert.Single(_host.Db.ChangeTracker.Entries<Product>()).Entity);
    }

    [Fact]
    public async Task StreamAsync_observes_cancellation_between_rows()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var read = new List<int>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var product in _products.StreamAsync(orderBy: q => q.OrderBy(p => p.Id), cancellationToken: cancellation.Token))
            {
                read.Add(product.Id);
                if (read.Count == 2)
                    await cancellation.CancelAsync();
            }
        });

        Assert.Equal([1, 2], read);
    }

    [Fact]
    public async Task StreamAsync_combines_its_token_with_WithCancellation()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in _products.StreamAsync(cancellationToken: Ct).WithCancellation(cancellation.Token))
            {
            }
        });
    }

    [Fact]
    public async Task GetByIdsAsync_reads_the_entities_in_one_parameterized_query()
    {
        var found = await _products.GetByIdsAsync([2, 4, 6, 404], cancellationToken: Ct);

        Assert.Equal([2, 4, 6], found.Select(p => p.Id).Order());
        Assert.Single(_host.Commands.Commands);
        Assert.DoesNotContain("404", _host.Commands.Commands[0]);
        Assert.Empty(_host.Db.ChangeTracker.Entries<Product>());

        var tracked = await _products.GetByIdsAsync([3], disableTracking: false, Ct);
        Assert.Same(tracked[0], Assert.Single(_host.Db.ChangeTracker.Entries<Product>()).Entity);

        _host.Commands.Reset();
        Assert.Empty(await _products.GetByIdsAsync([], cancellationToken: Ct));
        Assert.Empty(_host.Commands.Commands);
    }

    [Fact]
    public async Task MaxByAsync_and_MinByAsync_read_one_row_by_the_selector()
    {
        var max = await _products.MaxByAsync(p => p.Views, p => p.Id < 5, cancellationToken: Ct);
        var min = await _products.MinByAsync(p => p.Name, cancellationToken: Ct);
        var none = await _products.MaxByAsync(p => p.Id, p => p.Id > 100, cancellationToken: Ct);

        Assert.Equal(4, max!.Id);
        Assert.Equal(1, min!.Id);
        Assert.Null(none);
        Assert.All(_host.Commands.Commands, sql => Assert.Contains("LIMIT", sql));
        Assert.Empty(_host.Db.ChangeTracker.Entries<Product>());
    }

    [Fact]
    public async Task MaxByAsync_and_MinByAsync_skip_null_values_as_LINQ_does()
    {
        // Regression: OrderBy put the NULL row first on SQLite (and SQL Server), last on PostgreSQL
        var db = _host.FreshContext();
        foreach (var product in db.Products.Where(p => p.Id <= 4))
        {
            product.ReleasedAt = product.Id == 2 ? null : new DateTime(2030, 1, product.Id, 0, 0, 0, DateTimeKind.Utc);
            product.Description = product.Id == 3 ? null : "d" + product.Id;
        }
        await db.SaveChangesAsync(Ct);
        var four = await _products.GetAllAsync(cancellationToken: Ct);
        var subset = four.Where(p => p.Id <= 4).ToList();

        Assert.Equal(subset.MinBy(p => p.ReleasedAt)!.Id, (await _products.MinByAsync(p => p.ReleasedAt, p => p.Id <= 4, cancellationToken: Ct))!.Id);
        Assert.Equal(subset.MaxBy(p => p.ReleasedAt)!.Id, (await _products.MaxByAsync(p => p.ReleasedAt, p => p.Id <= 4, cancellationToken: Ct))!.Id);
        Assert.Equal(subset.MinBy(p => p.Description)!.Id, (await _products.MinByAsync(p => p.Description, p => p.Id <= 4, cancellationToken: Ct))!.Id);
        Assert.Equal(1, (await _products.MinByAsync(p => p.ReleasedAt, p => p.Id <= 4, cancellationToken: Ct))!.Id);
        Assert.Null(await _products.MaxByAsync(p => p.ReleasedAt, p => p.Id == 2, cancellationToken: Ct)); // only a null key
    }

    [Fact]
    public async Task A_tracked_GetByIdAsync_applies_the_query_filters_to_entities_the_context_already_tracks()
    {
        // Regression: a DbSet.Find shortcut returned tracked entities without the query filters
        var loaded = await _products.GetByIdAsync(1, cancellationToken: Ct); // tracked, tenant 1
        Assert.NotNull(loaded);

        _host.Db.CurrentTenant = 2; // the same context now serves tenant 2
        Assert.Null(await _products.GetByIdAsync(1, cancellationToken: Ct));
        Assert.Null(await _products.GetByIdAsync(1, disableTracking: true, cancellationToken: Ct));

        // loaded around the filters: still tracked, still not returned
        var foreign = await _host.Db.Products.IgnoreQueryFilters().SingleAsync(p => p.Id == 2, Ct);
        Assert.Equal(1, foreign.Tenant);
        Assert.Null(await _products.GetByIdAsync(2, cancellationToken: Ct));
    }

    [Fact]
    public async Task A_tracked_GetByIdAsync_returns_the_tracked_instance_through_a_query()
    {
        var first = await _products.GetByIdAsync(3, cancellationToken: Ct);
        _host.Commands.Reset();

        var again = await _products.GetByIdAsync(3, cancellationToken: Ct);

        Assert.Same(first, again); // identity resolution
        Assert.Single(_host.Commands.Commands);
    }

    [Fact]
    public async Task GetByIdAsync_does_not_return_a_tracked_soft_deleted_entity()
    {
        using var host = TestHost.Build(b => b.WithSoftDelete());
        Seed.NumberedProducts(host.Db, 2);
        var products = host.UnitOfWork.GetRepository<Product, int>();
        var loaded = (await products.GetByIdAsync(1, cancellationToken: Ct))!;
        await products.DeleteAsync(loaded, saveChanges: true, Ct);
        Assert.True(loaded.IsDeleted); // still tracked, soft deleted

        Assert.Null(await products.GetByIdAsync(1, cancellationToken: Ct));
        Assert.NotNull(await products.GetByIdAsync(2, cancellationToken: Ct));
        Assert.Null(await host.UnitOfWork.GetRepository<Product, int>().GetByIdAsync(1, disableTracking: true, cancellationToken: Ct));
    }

    [Fact]
    public async Task GetAsync_applies_everything_a_domain_specification_configures()
    {
        using var host = TestHost.Build();
        Seed.Products(host.Db);
        var products = host.UnitOfWork.GetRepository<Product, int>();
        var spec = new TestSpec<Product>(p => p.Id != 2).Search("a", p => p.Name).Desc(p => p.Name).SkipTake(1, 2).Inc(p => p.Category!);

        var found = await products.GetAsync(spec, Ct);

        // Alpha, Gamma match (Beta excluded, Delta soft deleted, Epsilon another tenant); Gamma skipped
        Assert.Equal(["Alpha"], found.Select(p => p.Name));
        Assert.All(found, p => Assert.NotNull(p.Category));
        Assert.Empty(host.Db.ChangeTracker.Entries<Product>());
        Assert.Equal(["Alpha", "Beta"], (await products.GetAsync(new TestSpec<Product>(p => p.Stock < 100).Asc(p => p.Id).Top(2), Ct)).Select(p => p.Name));
    }

    [Fact]
    public async Task FindAsync_returns_a_read_only_list()
    {
        IReadOnlyList<Product> found = await _products.FindAsync(p => p.Id < 3, q => q.OrderBy(p => p.Id), cancellationToken: Ct);
        IReadOnlyList<string> names = await _products.FindAsync(p => p.Id < 3, p => p.Name, q => q.OrderBy(p => p.Id), Ct);

        Assert.Equal([1, 2], found.Select(p => p.Id));
        Assert.Equal(["P01", "P02"], names);
    }

    [Fact]
    public async Task Obsolete_BulkUpdate_still_updates_through_BulkUpdateAsync()
    {
        var items = (await _products.FindAsync(p => p.Id <= 2, disableTracking: true, cancellationToken: Ct)).ToList();
        items.ForEach(p => p.Stock = 99);

#pragma warning disable CS0618 // the obsolete name is what this test covers
        await _products.BulkUpdate(items, saveChanges: true, Ct);
#pragma warning restore CS0618

        Assert.Equal([99, 99], await _host.FreshContext().Products.Where(p => p.Id <= 2).Select(p => p.Stock).ToListAsync(Ct));
    }
}
