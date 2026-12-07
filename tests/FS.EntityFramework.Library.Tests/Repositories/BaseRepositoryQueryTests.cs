using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Specifications;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Repositories;

public sealed class BaseRepositoryQueryTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build();
    private readonly IRepository<Product, int> _products;

    public BaseRepositoryQueryTests()
    {
        Seed.Products(_host.Db);
        _products = _host.UnitOfWork.GetRepository<Product, int>();
    }

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task FirstOrDefaultAsync_filters_includes_and_tracks_on_request()
    {
        var gamma = await _products.FirstOrDefaultAsync(p => p.Stock > 5, [p => p.Category!], cancellationToken: Ct);
        Assert.Equal("Gamma", gamma!.Name);
        Assert.Equal("Tools", gamma.Category!.Name);
        Assert.Empty(_host.Db.ChangeTracker.Entries());

        var tracked = await _products.FirstOrDefaultAsync(p => p.Id == 1, disableTracking: false, cancellationToken: Ct);
        Assert.Equal(EntityState.Unchanged, _host.Db.Entry(tracked!).State);

        Assert.Null(await _products.FirstOrDefaultAsync(p => p.Name == "Delta", cancellationToken: Ct));
    }

    [Fact]
    public async Task SingleOrDefaultAsync_returns_the_match_null_for_none_and_throws_for_several()
    {
        var beta = await _products.SingleOrDefaultAsync(p => p.Name == "Beta", [p => p.Category!], cancellationToken: Ct);
        Assert.Equal("Toys", beta!.Category!.Name);
        Assert.Empty(_host.Db.ChangeTracker.Entries());

        var tracked = await _products.SingleOrDefaultAsync(p => p.Name == "Beta", disableTracking: false, cancellationToken: Ct);
        Assert.Equal(EntityState.Unchanged, _host.Db.Entry(tracked!).State);

        Assert.Null(await _products.SingleOrDefaultAsync(p => p.Name == "nope", cancellationToken: Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _products.SingleOrDefaultAsync(p => p.IsActive, cancellationToken: Ct));
    }

    [Fact]
    public async Task FindAsync_filters_orders_and_includes()
    {
        var found = (await _products.FindAsync(p => p.Stock >= 0, q => q.OrderByDescending(p => p.Stock),
            [p => p.Category!], cancellationToken: Ct)).ToList();

        Assert.Equal(["Gamma", "Alpha", "Beta"], found.Select(p => p.Name));
        Assert.All(found, p => Assert.NotNull(p.Category));
        Assert.Empty(_host.Db.ChangeTracker.Entries());

        var tracked = await _products.FindAsync(p => p.IsActive, disableTracking: false, cancellationToken: Ct);
        Assert.Equal(2, tracked.Count());
        Assert.Equal(2, _host.Db.ChangeTracker.Entries<Product>().Count());
    }

    [Fact]
    public async Task ExistsAsync_AnyAsync_and_CountAsync_see_only_visible_rows()
    {
        Assert.True(await _products.ExistsAsync(p => p.Name == "Alpha", Ct));
        Assert.False(await _products.ExistsAsync(p => p.Name == "Delta", Ct));   // soft deleted
        Assert.False(await _products.ExistsAsync(p => p.Name == "Epsilon", Ct)); // tenant 2

        Assert.True(await _products.AnyAsync(cancellationToken: Ct));
        Assert.True(await _products.AnyAsync(p => p.Stock == 0, Ct));
        Assert.False(await _products.AnyAsync(p => p.Stock > 1000, Ct));

        Assert.Equal(3, await _products.CountAsync(cancellationToken: Ct));
        Assert.Equal(2, await _products.CountAsync(p => p.IsActive, Ct));
    }

    [Fact]
    public async Task AnyAsync_is_false_on_an_empty_table()
    {
        var documents = _host.UnitOfWork.GetRepository<Document, string>();

        Assert.False(await documents.AnyAsync(cancellationToken: Ct));
        Assert.Equal(0, await documents.CountAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task GetWithIncludeStringAsync_applies_predicate_order_and_include_path()
    {
        var result = await _products.GetWithIncludeStringAsync(p => p.IsActive, q => q.OrderByDescending(p => p.Name),
            "Category", cancellationToken: Ct);

        Assert.Equal(["Gamma", "Alpha"], result.Select(p => p.Name));
        Assert.All(result, p => Assert.Equal("Tools", p.Category!.Name));
        Assert.Empty(_host.Db.ChangeTracker.Entries());

        var everything = await _products.GetWithIncludeStringAsync(disableTracking: false, cancellationToken: Ct);
        Assert.Equal(3, everything.Count);
        Assert.All(everything, p => Assert.Null(p.Category)); // no include, no categories tracked
    }

    [Fact]
    public async Task GetWithIncludesAsync_applies_predicate_order_and_includes()
    {
        var result = await _products.GetWithIncludesAsync(p => p.Stock < 10, q => q.OrderBy(p => p.Stock),
            [p => p.Category!], cancellationToken: Ct);

        Assert.Equal(["Beta", "Alpha"], result.Select(p => p.Name));
        Assert.Equal(["Toys", "Tools"], result.Select(p => p.Category!.Name));

        var tracked = await _products.GetWithIncludesAsync(disableTracking: false, cancellationToken: Ct);
        Assert.Equal(3, tracked.Count);
        Assert.Equal(3, _host.Db.ChangeTracker.Entries<Product>().Count());
    }

    [Fact]
    public async Task GetPagedAsync_uses_zero_based_page_index()
    {
        var first = await _products.GetPagedAsync(0, 2, orderBy: q => q.OrderBy(p => p.Id), cancellationToken: Ct);
        var second = await _products.GetPagedAsync(1, 2, orderBy: q => q.OrderBy(p => p.Id), cancellationToken: Ct);

        Assert.Equal(["Alpha", "Beta"], first.Items.Select(p => p.Name));
        Assert.Equal(0, first.Index);
        Assert.Equal(2, first.Size);
        Assert.Equal(3, first.Count);
        Assert.Equal(2, first.Pages);
        Assert.False(first.HasPrevious);
        Assert.True(first.HasNext);

        Assert.Equal(["Gamma"], second.Items.Select(p => p.Name));
        Assert.True(second.HasPrevious);
        Assert.False(second.HasNext);
    }

    [Fact]
    public async Task GetPagedAsync_applies_predicate_includes_and_tracking()
    {
        var page = await _products.GetPagedAsync(0, 10, p => p.IsActive, q => q.OrderBy(p => p.Name),
            [p => p.Category!], disableTracking: false, Ct);

        Assert.Equal(["Alpha", "Gamma"], page.Items.Select(p => p.Name));
        Assert.Equal(2, page.Count);
        Assert.Equal(1, page.Pages);
        Assert.All(page.Items, p => Assert.Equal("Tools", p.Category!.Name));
        Assert.Equal(2, _host.Db.ChangeTracker.Entries<Product>().Count());
    }

    [Fact]
    public async Task GetPagedWithFilterAsync_filters_and_sorts_from_the_model_unless_an_order_is_given()
    {
        var filter = FilterBuilder<Product>.Create()
            .WhereGreaterThanOrEqual(p => p.Stock, 0)
            .OrderByDescending(p => p.Name)
            .Build();

        var sortedByModel = await _products.GetPagedWithFilterAsync(filter, 0, 2, includes: [p => p.Category!], cancellationToken: Ct);
        Assert.Equal(["Gamma", "Beta"], sortedByModel.Items.Select(p => p.Name));
        Assert.Equal(3, sortedByModel.Count);
        Assert.NotNull(sortedByModel.Items[0].Category);

        var explicitOrder = await _products.GetPagedWithFilterAsync(filter, 0, 2, q => q.OrderBy(p => p.Stock),
            disableTracking: false, cancellationToken: Ct);
        Assert.Equal(["Beta", "Alpha"], explicitOrder.Items.Select(p => p.Name));
        Assert.Equal(2, _host.Db.ChangeTracker.Entries<Product>().Count());
    }

    [Fact]
    public async Task GetAsync_with_specification_applies_criteria_includes_order_and_paging()
    {
        var spec = new ActiveToolsSpec();

        var result = await _products.GetAsync(spec, Ct);

        Assert.Equal(["Gamma"], result.Select(p => p.Name)); // ordered by name desc, skip 0 take 1
        Assert.Equal("Tools", result[0].Category!.Name);
        Assert.True(spec.IsPagingEnabled);
        Assert.Equal(0, spec.Skip);
        Assert.Equal(1, spec.Take);
    }

    [Fact]
    public async Task GetAsync_with_ascending_order_include_string_and_no_criteria()
    {
        var result = await _products.GetAsync(new AllByStockSpec(), Ct);

        Assert.Equal(["Beta", "Alpha", "Gamma"], result.Select(p => p.Name));
        Assert.All(result, p => Assert.NotNull(p.Category));
    }

    [Fact]
    public async Task GetAsync_projection_with_specification()
    {
        var names = await _products.GetAsync(new AllByStockSpec(), p => p.Name.ToUpper(), Ct);

        Assert.Equal(["BETA", "ALPHA", "GAMMA"], names);
    }

    [Fact]
    public async Task GetAsync_with_group_by_keeps_each_group_together_and_orders_within_groups()
    {
        // Regression: GroupBy(...).SelectMany(g => g) could not be translated by EF Core and always threw
        var result = await _products.GetAsync(new GroupedSpec(), Ct);

        Assert.Equal(["Beta", "Gamma", "Alpha"], result.Select(p => p.Name)); // inactive group, then active (name desc)
        Assert.Equal(["Toys", "Tools"], (await _products.GetAsync(new GroupedAscSpec(), p => p.Category!.Name, Ct)).Distinct());
    }

    [Fact]
    public async Task Projection_methods_return_projected_values()
    {
        Assert.Equal("Alpha", await _products.GetByIdAsync(1, p => p.Name, Ct));
        Assert.Null(await _products.GetByIdAsync(99, p => p.Name, Ct));

        Assert.Equal(["Alpha", "Beta", "Gamma"], (await _products.GetAllAsync(p => p.Name, Ct)).Order());

        Assert.Equal(10, await _products.FirstOrDefaultAsync(p => p.Stock > 5, p => p.Stock, Ct));
        Assert.Equal(0, await _products.FirstOrDefaultAsync(p => p.Stock > 500, p => p.Stock, Ct));

        Assert.Equal("Toys", await _products.SingleOrDefaultAsync(p => p.Id == 2, p => p.Category!.Name, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _products.SingleOrDefaultAsync(p => p.IsActive, p => p.Id, Ct));

        Assert.Equal([3, 1], await _products.FindAsync(p => p.IsActive, p => p.Id, q => q.OrderByDescending(p => p.Id), Ct));
        Assert.Equal([1, 3], (await _products.FindAsync(p => p.IsActive, p => p.Id, cancellationToken: Ct)).Order());
        Assert.Empty(_host.Db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Projected_paging_with_and_without_predicate_and_order()
    {
        var page = await _products.GetPagedAsync(p => p.Name, 1, 2, p => p.Stock >= 0, q => q.OrderBy(p => p.Id), Ct);
        Assert.Equal(["Gamma"], page.Items);
        Assert.Equal(3, page.Count);
        Assert.Equal(1, page.Index);

        var all = await _products.GetPagedAsync(p => p.Id, 0, 10, cancellationToken: Ct);
        Assert.Equal([1, 2, 3], all.Items.Order());
    }

    [Fact]
    public async Task Projected_filter_paging_sorts_from_model_unless_order_is_given()
    {
        var filter = FilterBuilder<Product>.Create().WhereIn(p => p.Id, 1, 2, 3, 4, 5).OrderBy(p => p.Stock).Build();

        var byModel = await _products.GetPagedWithFilterAsync(p => p.Name, filter, 0, 10, cancellationToken: Ct);
        Assert.Equal(["Beta", "Alpha", "Gamma"], byModel.Items);

        var byOrder = await _products.GetPagedWithFilterAsync(p => p.Name, filter, 0, 10, q => q.OrderByDescending(p => p.Id), Ct);
        Assert.Equal(["Gamma", "Beta", "Alpha"], byOrder.Items);
    }

    [Fact]
    public void Specification_rejects_a_second_sort_key_instead_of_replacing_the_first()
    {
        // Regression: setting both directions was accepted and the query silently sorted by the descending key only
        var asc = Assert.Throws<InvalidOperationException>(() => new BothOrdersSpec(ascendingFirst: true));
        Assert.Equal(
            "BothOrdersSpec already orders by an ascending key; a specification has a single sort key, so ApplyOrderByDescending " +
            "cannot be combined with ApplyOrderBy. Use DomainSpecification<T> (AddOrderBy/AddOrderByDescending, which chain as ThenBy) " +
            "for multi-column ordering.", asc.Message);
        var desc = Assert.Throws<InvalidOperationException>(() => new BothOrdersSpec(ascendingFirst: false));
        Assert.StartsWith("BothOrdersSpec already orders by a descending key;", desc.Message);

        // Replacing a key with the same direction is still allowed
        Assert.NotNull(new AllByStockSpec());
    }

    // ===== specifications used above =====

    private sealed class ActiveToolsSpec : BaseSpecification<Product>
    {
        public ActiveToolsSpec()
        {
            AddCriteria(p => p.IsActive);
            AddInclude(p => p.Category!);
            ApplyOrderByDescending(p => p.Name);
            ApplyPaging(0, 1);
        }
    }

    private sealed class AllByStockSpec : BaseSpecification<Product>
    {
        public AllByStockSpec()
        {
            AddInclude("Category");
            ApplyOrderBy(p => p.Stock);
        }
    }

    private sealed class BothOrdersSpec : BaseSpecification<Product>
    {
        public BothOrdersSpec(bool ascendingFirst)
        {
            if (ascendingFirst)
            {
                ApplyOrderBy(p => p.Stock);
                ApplyOrderByDescending(p => p.Name);
            }
            else
            {
                ApplyOrderByDescending(p => p.Name);
                ApplyOrderBy(p => p.Stock);
            }
        }
    }

    private sealed class GroupedSpec : BaseSpecification<Product>
    {
        public GroupedSpec()
        {
            ApplyGroupBy(p => p.IsActive);
            ApplyOrderByDescending(p => p.Name);
        }
    }

    private sealed class GroupedAscSpec : BaseSpecification<Product>
    {
        public GroupedAscSpec()
        {
            ApplyGroupBy(p => p.IsActive);
            ApplyOrderBy(p => p.Name);
        }
    }
}
