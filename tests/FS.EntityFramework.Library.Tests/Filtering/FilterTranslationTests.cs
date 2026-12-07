using System.Globalization;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Models;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Filtering;

/// <summary>The filter expressions translated to SQL and run by SQLite, plus ApplyFilter/ApplySort/ApplyPaging.</summary>
public sealed class FilterTranslationTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build();

    public FilterTranslationTests() => Seed.Products(_host.Db);

    public void Dispose() => _host.Dispose();

    /// <summary>Tenant 1, deleted rows included, so the visible ids match the in-memory catalog minus Epsilon (tenant 2).</summary>
    private Task<List<int>> Query(FilterModel filter) =>
        _host.Db.Products.IncludeDeleted().ApplyFilter(filter).Select(p => p.Id).OrderBy(id => id).ToListAsync(Ct);

    [Theory]
    [MemberData(nameof(FilterExpressionBuilderTests.Operators), MemberType = typeof(FilterExpressionBuilderTests))]
    public async Task Every_operator_translates_to_sql_with_the_in_memory_result(string field, string op, string? value, int[] expected)
    {
        var filter = new FilterModel { Filters = [new FilterItem { Field = field, Operator = op, Value = value }] };

        Assert.Equal(expected.Where(id => id != 5), await Query(filter));
    }

    [Theory]
    [InlineData("Rating", "gte", "4.5", new[] { 1, 3 })]
    [InlineData("IsActive", "eq", "yes", new[] { 1, 3, 4 })]
    [InlineData("Status", "eq", "Discontinued", new[] { 3 })]
    [InlineData("ReleasedAt", "gte", "2030-01-15", new[] { 3 })]
    [InlineData("AvailableFrom", "eq", "2030-02-01", new[] { 3 })]
    [InlineData("ExternalId", "eq", "aaaaaaaa-0000-4000-8000-000000000001", new[] { 1 })]
    public async Task Typed_values_translate_to_sql(string field, string op, string value, int[] expected) =>
        Assert.Equal(expected, await Query(new FilterModel { Filters = [new FilterItem { Field = field, Operator = op, Value = value }] }));

    [Fact]
    public async Task Filter_values_are_sent_as_parameters_not_sql_literals()
    {
        // Regression (G2): values were Expression.Constant, i.e. SQL literals: every distinct value compiled a new
        // query and a new server plan, and the values were in the SQL text
        async Task<(List<int> Ids, string Sql)> Run(FilterModel filter)
        {
            _host.Commands.Reset();
            var ids = await Query(filter);
            return (ids, Assert.Single(_host.Commands.Commands));
        }

        FilterModel Where(string field, string op, string value) =>
            new() { Filters = [new FilterItem { Field = field, Operator = op, Value = value }] };

        var alpha = await Run(Where("Name", "eq", "Alpha"));
        var beta = await Run(Where("Name", "eq", "Beta"));
        Assert.Equal([1], alpha.Ids);
        Assert.Equal([2], beta.Ids);
        Assert.DoesNotContain("Alpha", alpha.Sql);
        Assert.Contains("@", alpha.Sql);
        Assert.Equal(alpha.Sql, beta.Sql); // one query shape for every value

        var stock = await Run(Where("Stock", "gt", "4"));
        Assert.Equal([1, 3], stock.Ids);
        Assert.DoesNotContain("> 4", stock.Sql);
        Assert.Contains("> @", stock.Sql);

        var set = await Run(Where("Name", "in", "Alpha,Gamma"));
        var notIn = await Run(Where("Id", "notin", "1,2,3"));
        Assert.Equal([1, 3], set.Ids);
        Assert.Equal([4], notIn.Ids);
        Assert.DoesNotContain("Gamma", set.Sql);
        Assert.Contains("@", set.Sql);

        var search = await Run(new FilterModel { SearchTerm = "first" });
        Assert.Equal([1], search.Ids);
        Assert.DoesNotContain("first", search.Sql);
    }

    [Fact]
    public async Task Parameterized_string_patterns_match_wildcard_characters_literally()
    {
        _host.Db.Products.AddRange(new Product { Id = 10, Name = "50%_off" }, new Product { Id = 11, Name = "50xxoff" });
        await _host.Db.SaveChangesAsync(Ct);

        FilterModel Where(string op, string value) => new() { Filters = [new FilterItem { Field = "Name", Operator = op, Value = value }] };

        Assert.Equal([10], await Query(Where("contains", "%_")));
        Assert.Equal([10], await Query(Where("startswith", "50%")));
        Assert.Equal([10], await Query(Where("endswith", "_off")));
        Assert.Equal([10, 11], await Query(Where("startswith", "50")));
    }

    [Fact]
    public async Task Groups_and_search_translate_to_sql()
    {
        var filter = FilterBuilder<Product>.Create()
            .Search("e")
            .OrGroup(g => g.WhereEquals(p => p.Stock, 0).WhereGreaterThan(p => p.Stock, 5))
            .Build();

        // "e" occurs in Alpha ("first item"), Beta and Delta; the group keeps Beta (stock 0) and Gamma (stock 10)
        Assert.Equal([2], await Query(filter));
    }

    [Fact]
    public async Task ApplyFilter_without_conditions_returns_the_query_unchanged()
    {
        var query = _host.Db.Products.AsQueryable();

        Assert.Same(query, query.ApplyFilter(new FilterModel()));
        Assert.Same(query, query.ApplyFilter(null!));
    }

    [Fact]
    public async Task ApplySort_orders_by_each_sort_and_skips_unknown_or_blank_fields()
    {
        var model = new FilterModel
        {
            Sorts =
            [
                new SortItem("isactive", SortDirection.Descending),
                new SortItem(""),
                new SortItem("Missing"),
                new SortItem("Name")
            ]
        };

        var names = await _host.Db.Products.ApplySort(model).Select(p => p.Name).ToListAsync(Ct);
        var byCategory = await _host.Db.Products.ApplySort(new FilterModel { Sorts = [new SortItem("Category.Name", SortDirection.Descending), new SortItem("Name", SortDirection.Descending)] },
                new FilterOptions { AllowNestedPaths = true })
            .Select(p => p.Name).ToListAsync(Ct);

        Assert.Equal(["Alpha", "Gamma", "Beta"], names);
        Assert.Equal(["Beta", "Gamma", "Alpha"], byCategory);
    }

    [Fact]
    public void ApplySort_without_usable_sorts_returns_the_query_unchanged()
    {
        var query = _host.Db.Products.AsQueryable();

        Assert.Same(query, query.ApplySort(null));
        Assert.Same(query, query.ApplySort(new FilterModel()));
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = null! }));
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Nope")] }));
    }

    [Fact]
    public async Task Queryable_helpers_apply_optional_parts()
    {
        var query = _host.Db.Products.AsQueryable();

        Assert.Same(query, query.ApplySpecification(null));
        Assert.Same(query, query.ApplyInclude((string?)null));
        Assert.Same(query, query.ApplyInclude(" "));
        Assert.Same(query, query.ApplyInclude((List<System.Linq.Expressions.Expression<Func<Product, object>>>?)null));
        Assert.Same(query, query.ApplyOrder(null));

        // ApplyPaging is 1-based
        var page2 = await query.OrderBy(p => p.Id).ApplyPaging(2, 2).Select(p => p.Id).ToListAsync(Ct);
        Assert.Equal([3], page2);
    }

    [Fact]
    public async Task Filters_parse_numbers_and_dates_the_same_under_a_turkish_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("tr-TR");
        try
        {
            // tr-TR uses ',' as decimal separator and lower-cases 'I' to dotless 'ı'
            var filter = FilterBuilder<Product>.Create()
                .WhereGreaterThan(p => p.Price, 20.5m)
                .WhereLessThan(p => p.Rating, 4.75)
                .Build();
            Assert.Equal("20.5", filter.Filters[0].Value);
            Assert.Equal([4], await Query(filter));

            Assert.Equal([1, 3, 4], await Query(new FilterModel { Filters = [new FilterItem { Field = "ISACTIVE", Operator = "EQ", Value = "TRUE" }] }));
            Assert.Equal([2], await Query(new FilterModel { Filters = [new FilterItem { Field = "DESCRIPTION", Operator = "ISNULL" }] }));
            Assert.Equal([3], await Query(new FilterModel { Filters = [new FilterItem { Field = "Status", Operator = "eq", Value = "DISCONTINUED" }] }));
            Assert.Equal([3], await Query(new FilterModel { Filters = [new FilterItem { Field = "ReleasedAt", Operator = "gt", Value = "01/15/2030" }] }));
            Assert.Equal([1, 3, 4], await Query(new FilterModel { Filters = [new FilterItem { Field = "Weight", Operator = "lt", Value = "3.6" }, new FilterItem { Field = "IsActive", Operator = "eq", Value = "true" }] }));

            // specification search lower-cases the term: it must not turn "I" into the dotless "ı"
            _host.Db.Orders.Add(new Order { Number = "INV-7" });
            await _host.Db.SaveChangesAsync(Ct);
            var orders = new DomainRepository<Order, Guid>(_host.UnitOfWork, _host.Db);
            Assert.Equal(1, await orders.CountAsync(new TestSpec<Order>().Search("INV", o => o.Number), Ct));
            Assert.Equal(1, await orders.CountAsync(new TestSpec<Order>().Search("inv", o => o.Number), Ct));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }
}
