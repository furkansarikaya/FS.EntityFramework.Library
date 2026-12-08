using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Tests.Specifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Filtering;

/// <summary>
/// Dotted field paths in the string-based filter and sort APIs. A FilterModel often comes from untrusted input, so
/// nested paths are off by default and, when enabled, limited to mapped reference navigations of the EF Core model.
/// </summary>
public sealed class NestedFilterPathTests : IDisposable
{
    private static readonly FilterOptions Nested = new() { AllowNestedPaths = true };

    private readonly TestHarness _host = TestHost.Build();

    public NestedFilterPathTests() => DomainRepositoryTests.SeedOrders(_host.FreshContext());

    public void Dispose() => _host.Dispose();

    private static FilterModel Where(string field, string op, string? value) =>
        new() { Filters = [new FilterItem { Field = field, Operator = op, Value = value }] };

    private Task<List<string>> Orders(FilterModel filter, FilterOptions? options = null) =>
        _host.Db.Orders.ApplyFilter(filter, options).OrderBy(o => o.Number).Select(o => o.Number).ToListAsync(Ct);

    [Fact]
    public async Task Nested_paths_are_rejected_by_default_so_related_columns_cannot_be_probed()
    {
        // Regression (security): 26b3e07 resolved any dotted path, so "Customer.Email sw ada@" answered yes/no
        // questions about a column of another entity the API never returns. Default (10.x): only own properties.
        Assert.Empty(await Orders(Where("Customer.Email", "sw", "ada@")));
        Assert.Empty(await Orders(Where("Customer.Email", "sw", "bob@")));
        Assert.Empty(await Orders(Where("Customer.Email", "isnull", null)));
        Assert.Empty(await Orders(Where("Customer.Email", "sw", "ada@"), FilterOptions.Default));

        // A sort on a nested path is skipped (the query is returned unchanged)
        var query = _host.Db.Orders.AsQueryable();
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Customer.Email")] }));

        // Top-level fields still work
        Assert.Equal(["A-1"], await Orders(Where("Number", "eq", "A-1")));
    }

    [Fact]
    public async Task Enabled_nested_paths_walk_mapped_reference_navigations_owned_and_complex_types()
    {
        Assert.Equal(["A-1"], await Orders(Where("Customer.Email", "sw", "ada@"), Nested));
        Assert.Equal(["A-1"], await Orders(Where("customer.name", "eq", "Ada"), Nested)); // case-insensitive
        Assert.Equal(["A-1"], await Orders(Where("ShippingAddress.City", "eq", "Izmir"), Nested)); // owned reference
        Assert.Equal(["A-1", "A-3"], await Orders(Where("BillingAddress.Street", "isempty", null), Nested)); // complex property

        // Depth 2 (OrderLine -> Product -> Category) is within the default limit, and above a limit of 1
        var lines = _host.Db.OrderLines;
        var depth2 = Where("Product.Category.Name", "eq", "Toys");
        Assert.Equal([2], await lines.ApplyFilter(depth2, Nested).Select(l => l.ProductId).ToListAsync(Ct));
        Assert.Empty(await lines.ApplyFilter(depth2, new FilterOptions { AllowNestedPaths = true, MaxNavigationDepth = 1 }).ToListAsync(Ct));
        Assert.Equal(3, await lines.ApplyFilter(Where("Product.Name", "isnotempty", null), new FilterOptions { AllowNestedPaths = true, MaxNavigationDepth = 1 }).CountAsync(Ct));

        var sorted = await _host.Db.Products.IgnoreQueryFilters()
            .ApplySort(new FilterModel { Sorts = [new SortItem("Category.Name", SortDirection.Descending), new SortItem("Name")] }, Nested)
            .Where(p => p.CategoryId != null).Select(p => p.Name).ToListAsync(Ct);
        Assert.Equal(["Beta", "Alpha", "Delta", "Gamma"], sorted);
    }

    [Theory]
    [InlineData("Lines.Count")]           // through a collection navigation
    [InlineData("Lines.Item")]            // an indexer (used to throw ArgumentException with internal type names)
    [InlineData("Lines.Capacity")]        // an unmapped CLR property of List<T> (used to fail at translation: a 500)
    [InlineData("Customer.Display")]      // unmapped (get-only) property of a mapped navigation
    [InlineData("Customer.Orders")]       // a navigation as the last segment
    [InlineData("Customer")]              // a navigation as a top-level field
    [InlineData("Customer.GetHashCode")]  // a method
    [InlineData("Customer.Missing")]
    [InlineData("DomainEvents.Count")]    // ignored in the model
    [InlineData("BillingAddress.Street.Length")] // through a scalar
    [InlineData("Customer..Email")]
    [InlineData("Customer.Email.")]
    [InlineData("Customer.Email;--")]
    public async Task Disallowed_paths_match_nothing_and_are_not_sorted_by_and_never_throw(string field)
    {
        foreach (var op in new[] { "eq", "isnull", "isnotnull", "gt", "in" })
            Assert.Empty(await Orders(Where(field, op, "1"), Nested));

        var query = _host.Db.Orders.AsQueryable();
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem(field)] }, Nested));
    }

    [Fact]
    public async Task Top_level_fields_of_an_EF_query_must_be_mapped_too()
    {
        // Customer.Display is a get-only CLR property: filtering or sorting by it used to fail at translation
        Assert.Empty(await _host.Db.Customers.ApplyFilter(Where("Display", "isnotnull", null)).ToListAsync(Ct));
        var query = _host.Db.Customers.AsQueryable();
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Display")] }));
        Assert.Single(await _host.Db.Customers.ApplyFilter(Where("Email", "isnotnull", null)).ToListAsync(Ct));
    }

    [Fact]
    public void Without_an_EF_model_nested_paths_are_rejected_even_when_enabled()
    {
        var catalog = FilterExpressionBuilderTests.Catalog();
        var withoutModel = FilterExpressionBuilder.BuildFilterExpression<Product>(Where("Category.Name", "eq", "Tools"), Nested, null).Compile();
        var withModel = FilterExpressionBuilder.BuildFilterExpression<Product>(Where("Category.Name", "eq", "Tools"), Nested, _host.Db.Model).Compile();
        var linq = catalog.AsQueryable().ApplyFilter(Where("Category.Name", "eq", "Tools"), Nested);

        Assert.DoesNotContain(catalog, p => withoutModel(p));
        Assert.Empty(linq);
        Assert.Equal([1, 3, 4], catalog.Where(withModel).Select(p => p.Id));
        Assert.Equal([3], catalog.AsQueryable().ApplyFilter(Where("Name", "eq", "Gamma"), Nested).Select(p => p.Id));
    }

    [Fact]
    public async Task FilterBuilder_lambdas_through_navigations_work_once_nested_paths_are_enabled()
    {
        var filter = FilterBuilder<Product>.Create()
            .WhereEquals(p => p.Category!.Name, "Tools")
            .OrderByDescending(p => p.Category!.Name)
            .OrderBy(p => p.Name)
            .Build();

        Assert.Equal([("Category.Name", SortDirection.Descending), ("Name", SortDirection.Ascending)], filter.Sorts.Select(s => (s.Field, s.Direction)));
        Assert.Empty(await _host.Db.Products.ApplyFilter(filter).ToListAsync(Ct)); // off by default
        Assert.Equal(["Alpha", "Gamma"], await _host.Db.Products.ApplyFilter(filter, Nested).ApplySort(filter, Nested).Select(p => p.Name).ToListAsync(Ct));
    }

    [Fact]
    public async Task Repositories_follow_WithNestedFilterPaths()
    {
        var filter = Where("Category.Name", "eq", "Toys");
        using var enabled = TestHost.Build(b => b.WithNestedFilterPaths());
        Seed.Products(enabled.FreshContext());

        var page = await enabled.UnitOfWork.GetRepository<Product, int>().GetPagedWithFilterAsync(filter, 0, 10, cancellationToken: Ct);
        var projected = await enabled.UnitOfWork.GetRepository<Product, int>().GetPagedWithFilterAsync(p => p.Name, filter, 0, 10, cancellationToken: Ct);
        var disabled = await _host.UnitOfWork.GetRepository<Product, int>().GetPagedWithFilterAsync(filter, 0, 10, cancellationToken: Ct);

        Assert.Equal(["Beta"], page.Items.Select(p => p.Name));
        Assert.Equal(["Beta"], projected.Items);
        Assert.Empty(disabled.Items);
        Assert.Same(enabled.Root.GetRequiredService<FilterOptions>(), enabled.Root.GetRequiredService<FilterOptions>());
        Assert.Equal((true, 2), (enabled.Root.GetRequiredService<FilterOptions>().AllowNestedPaths, enabled.Root.GetRequiredService<FilterOptions>().MaxNavigationDepth));
    }

    [Fact]
    public void Options_validate_the_depth()
    {
        Assert.False(FilterOptions.Default.AllowNestedPaths);
        Assert.Equal(2, new FilterOptions().MaxNavigationDepth);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FilterOptions { MaxNavigationDepth = 0 });
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddFSEntityFramework<TestDbContext>().WithNestedFilterPaths(0));
        services.AddFSEntityFramework<TestDbContext>().WithNestedFilterPaths(1).WithNestedFilterPaths(3);
        Assert.Equal(3, Assert.Single(services, d => d.ServiceType == typeof(FilterOptions)).ImplementationInstance is FilterOptions { MaxNavigationDepth: var depth } ? depth : 0);
    }
}
