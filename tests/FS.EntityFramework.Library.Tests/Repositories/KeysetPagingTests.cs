using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Paging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Repositories;

public sealed class KeysetPagingTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build();
    private readonly IRepository<Product, int> _products;

    public KeysetPagingTests()
    {
        Seed.NumberedProducts(_host.Db, 10);
        // Ties on Stock (id % 3) and on Views (two groups), so the appended primary key decides inside a group
        var db = _host.FreshContext();
        foreach (var product in db.Products.ToList())
        {
            product.Stock = product.Id % 3;
            product.Views = product.Id <= 5 ? 100 : 200;
        }
        db.SaveChanges();
        _products = _host.UnitOfWork.GetRepository<Product, int>();
        _host.Commands.Reset();
    }

    public void Dispose() => _host.Dispose();

    private static List<int> Ids(ICursorPaginate<Product, string> page) => page.Items.Select(p => p.Id).ToList();

    private async Task<List<List<int>>> WalkForward(Action<KeysetBuilder<Product>> keys, int pageSize,
        Expression<Func<Product, bool>>? predicate = null)
    {
        var pages = new List<List<int>>();
        string? after = null;
        while (true)
        {
            var page = await _products.GetKeysetPagedAsync(pageSize, after, null, keys, predicate, Ct);
            pages.Add(Ids(page));
            Assert.Equal(after != null, page.HasPrevious);
            if (!page.HasNext)
                return pages;
            after = page.LastCursor;
        }
    }

    [Fact]
    public async Task Forward_pages_follow_the_keys_with_the_primary_key_as_tie_breaker()
    {
        // Stock desc (2: 2,5,8 | 1: 1,4,7,10 | 0: 3,6,9), Id asc appended
        var pages = await WalkForward(k => k.Descending(p => p.Stock), 3);

        Assert.Equal([[2, 5, 8], [1, 4, 7], [10, 3, 6], [9]], pages);
    }

    [Fact]
    public async Task Backward_pages_return_the_rows_before_the_cursor_in_the_same_order()
    {
        Action<KeysetBuilder<Product>> keys = k => k.Descending(p => p.Stock);
        var first = await _products.GetKeysetPagedAsync(3, null, null, keys, cancellationToken: Ct);
        var second = await _products.GetKeysetPagedAsync(3, first.LastCursor, null, keys, cancellationToken: Ct);
        var third = await _products.GetKeysetPagedAsync(3, second.LastCursor, null, keys, cancellationToken: Ct);

        var backToSecond = await _products.GetKeysetPagedAsync(3, null, third.FirstCursor, keys, cancellationToken: Ct);
        var backToFirst = await _products.GetKeysetPagedAsync(3, null, backToSecond.FirstCursor, keys, cancellationToken: Ct);

        Assert.Equal([1, 4, 7], Ids(backToSecond));
        Assert.True(backToSecond.HasPrevious);
        Assert.True(backToSecond.HasNext);
        Assert.Equal([2, 5, 8], Ids(backToFirst));
        Assert.False(backToFirst.HasPrevious);
        Assert.True(backToFirst.HasNext);
        Assert.Equal(first.FirstCursor, backToFirst.FirstCursor);
    }

    [Fact]
    public async Task Mixed_directions_and_an_explicit_primary_key_direction_are_honored()
    {
        // Views asc (100: 1-5 | 200: 6-10), Stock desc, Id desc (listed, so not appended again)
        var pages = await WalkForward(k => k.Ascending(p => p.Views).Descending(p => p.Stock).Descending(p => p.Id), 4);

        Assert.Equal([[5, 2, 4, 1], [3, 8, 10, 7], [9, 6]], pages);
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("Views")]
    [InlineData("Rank")]
    [InlineData("Rating")]
    [InlineData("Weight")]
    [InlineData("Status")]
    [InlineData("CreatedAt")]
    public async Task Every_supported_key_type_pages_through_all_rows_in_database_order(string key)
    {
        var db = _host.FreshContext();
        foreach (var product in db.Products.ToList())
        {
            product.Rank = (short)(product.Id % 4);
            product.Rating = product.Id % 3 * 0.1;
            product.Weight = product.Id % 2 * 1.5f;
            product.Status = (ProductStatus)(product.Id % 3);
            product.CreatedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(product.Id % 4 * 1234567);
        }
        await db.SaveChangesAsync(Ct);

        var parameter = Expression.Parameter(typeof(Product), "p");
        var member = Expression.Property(parameter, key);
        var expected = await OrderedIds(db.Products.AsNoTracking(), Expression.Lambda(member, parameter));

        var actual = (await WalkForward(k => AddDescending(k, Expression.Lambda(member, parameter)), 3)).SelectMany(ids => ids);

        Assert.Equal(expected, actual);
    }

    private static void AddDescending(KeysetBuilder<Product> keys, LambdaExpression selector) =>
        typeof(KeysetBuilder<Product>).GetMethod(nameof(KeysetBuilder<Product>.Descending))!
            .MakeGenericMethod(selector.ReturnType).Invoke(keys, [selector]);

    private static async Task<List<int>> OrderedIds(IQueryable<Product> source, LambdaExpression descendingKey)
    {
        var ordered = (IOrderedQueryable<Product>)typeof(Queryable).GetMethods()
            .Single(m => m.Name == nameof(Queryable.OrderByDescending) && m.GetParameters().Length == 2)
            .MakeGenericMethod(typeof(Product), descendingKey.ReturnType).Invoke(null, [source, descendingKey])!;
        return await ordered.ThenBy(p => p.Id).Select(p => p.Id).ToListAsync(Ct);
    }

    [Fact]
    public async Task Cursor_values_are_query_parameters_not_constants()
    {
        var db = _host.FreshContext();
        (await db.Products.SingleAsync(p => p.Id == 7, Ct)).Views = 987_654_321;
        await db.SaveChangesAsync(Ct);
        Action<KeysetBuilder<Product>> keys = k => k.Descending(p => p.Views);
        var first = await _products.GetKeysetPagedAsync(1, null, null, keys, cancellationToken: Ct);
        Assert.Equal([7], Ids(first));
        _host.Commands.Reset();

        var second = await _products.GetKeysetPagedAsync(1, first.LastCursor, null, keys, cancellationToken: Ct);

        var sql = Assert.Single(_host.Commands.Commands);
        Assert.Contains(987_654_321L, _host.Commands.ParameterValues);
        Assert.Contains(7, _host.Commands.ParameterValues);
        Assert.DoesNotContain("987654321", sql);
        Assert.Equal([6], Ids(second)); // Views 200: 6, 8, 9, 10 by id
    }

    [Fact]
    public async Task A_filter_applies_to_every_page_and_the_cursor_cannot_escape_it()
    {
        var pages = await WalkForward(k => k.Ascending(p => p.Stock), 2, p => p.IsActive);

        Assert.Equal([[6, 4], [10, 2], [8]], pages); // even ids: Stock 0: 6 | 1: 4, 10 | 2: 2, 8
    }

    [Fact]
    public async Task An_empty_page_has_no_cursors()
    {
        var page = await _products.GetKeysetPagedAsync(5, null, null, k => k.Ascending(p => p.Name), p => p.Id > 100, Ct);

        Assert.Empty(page.Items);
        Assert.Null(page.FirstCursor);
        Assert.Null(page.LastCursor);
        Assert.False(page.HasNext);
        Assert.False(page.HasPrevious);
    }

    public static TheoryData<string> MalformedCursors => new()
    {
        "not a cursor!",
        "",
        Base64Url("[1,2]"),
        Base64Url("{\"v\":1}"),
        Base64Url("{\"v\":2,\"k\":[1,1],\"h\":\"0000000000000000\"}"),
        Base64Url("{\"v\":1,\"k\":[1,1],\"h\":\"0000000000000000\"}"),
        Base64Url("{\"v\":1,\"k\":[[[[[1]]]]],\"h\":\"0\"}"),
        new string('A', KeysetPaging.MaxCursorLength + 1)
    };

    [Theory]
    [MemberData(nameof(MalformedCursors))]
    public async Task Malformed_or_forged_cursors_are_rejected_with_an_argument_exception(string cursor)
    {
        var after = await Assert.ThrowsAsync<ArgumentException>(() =>
            _products.GetKeysetPagedAsync(2, cursor, null, k => k.Descending(p => p.Stock), cancellationToken: Ct));
        var before = await Assert.ThrowsAsync<ArgumentException>(() =>
            _products.GetKeysetPagedAsync(2, null, cursor, k => k.Descending(p => p.Stock), cancellationToken: Ct));

        Assert.Equal("afterCursor", after.ParamName);
        Assert.Equal("beforeCursor", before.ParamName);
        Assert.DoesNotContain(_host.Commands.Commands, c => c.Contains("ORDER BY"));
    }

    [Fact]
    public async Task An_edited_value_breaks_the_checksum()
    {
        var page = await _products.GetKeysetPagedAsync(2, null, null, k => k.Descending(p => p.Stock), cancellationToken: Ct);
        var json = Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(page.LastCursor));
        Assert.Contains("\"k\":[2,5]", json);
        var edited = Base64Url(json.Replace("\"k\":[2,5]", "\"k\":[2,4]"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _products.GetKeysetPagedAsync(2, edited, null, k => k.Descending(p => p.Stock), cancellationToken: Ct));
    }

    [Fact]
    public async Task A_cursor_is_bound_to_its_keys_and_directions()
    {
        var page = await _products.GetKeysetPagedAsync(2, null, null, k => k.Descending(p => p.Stock), cancellationToken: Ct);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _products.GetKeysetPagedAsync(2, page.LastCursor, null, k => k.Ascending(p => p.Stock), cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _products.GetKeysetPagedAsync(2, page.LastCursor, null, k => k.Descending(p => p.Rank), cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.UnitOfWork.GetRepository<Category, int>()
            .GetKeysetPagedAsync(2, page.LastCursor, null, k => k.Descending(c => c.Id), cancellationToken: Ct));
    }

    [Fact]
    public async Task Values_are_decoded_as_the_key_types_even_with_a_valid_checksum()
    {
        // A client can compute the checksum (it is not a signature): the values are still type checked
        var wrongType = ForgedCursor(Shape, "[\"2\",5]");
        var nullValue = ForgedCursor(Shape, "[null,5]");
        var fraction = ForgedCursor(Shape, "[2.5,5]");
        var genuine = ForgedCursor(Shape, "[2,5]");

        foreach (var cursor in new[] { wrongType, nullValue, fraction })
            await Assert.ThrowsAsync<ArgumentException>(() =>
                _products.GetKeysetPagedAsync(2, cursor, null, k => k.Descending(p => p.Stock), cancellationToken: Ct));

        var page = await _products.GetKeysetPagedAsync(2, genuine, null, k => k.Descending(p => p.Stock), cancellationToken: Ct);
        Assert.Equal([8, 1], Ids(page));
    }

    private static readonly string Shape = typeof(Product).FullName + "|Stock:d|Id:a|";

    private static string ForgedCursor(string shape, string values)
    {
        var input = Encoding.UTF8.GetBytes(shape + values);
        var checksum = Convert.ToHexString(SHA256.HashData(input), 0, 8);
        return Base64Url($"{{\"v\":1,\"k\":{values},\"h\":\"{checksum}\"}}");
    }

    private static string Base64Url(string json) => System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));

    [Fact]
    public async Task Arguments_are_checked_before_any_query()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _products.GetKeysetPagedAsync(0, null, null, k => k.Ascending(p => p.Id), cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _products.GetKeysetPagedAsync(2, "a", "b", k => k.Ascending(p => p.Id), cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _products.GetKeysetPagedAsync(2, null, null, (Action<KeysetBuilder<Product>>)null!, cancellationToken: Ct));

        Assert.Empty(_host.Commands.Commands);
    }

    [Fact]
    public async Task Unsupported_keys_are_rejected_with_the_reason()
    {
        var nullable = await Assert.ThrowsAsync<ArgumentException>(() =>
            _products.GetKeysetPagedAsync(2, null, null, k => k.Ascending(p => p.Description), cancellationToken: Ct));
        var boolean = await Assert.ThrowsAsync<ArgumentException>(() =>
            _products.GetKeysetPagedAsync(2, null, null, k => k.Ascending(p => p.IsActive), cancellationToken: Ct));

        Assert.Contains("nullable", nullable.Message);
        Assert.Contains("no supported order", boolean.Message);
        Assert.Throws<ArgumentException>(() => new KeysetBuilder<Product>().Ascending(p => p.Name.Length));
        Assert.Throws<ArgumentException>(() => new KeysetBuilder<Product>().Ascending(p => p.Category!.Name));
        Assert.Throws<ArgumentException>(() => new KeysetBuilder<Product>().Ascending(p => p.Stock).Descending(p => p.Stock));
        Assert.Empty(_host.Commands.Commands);
    }

    [Fact]
    public async Task A_boxed_key_selector_is_unwrapped()
    {
        Expression<Func<Product, object>> boxed = p => p.Stock;

        var page = await _products.GetKeysetPagedAsync(3, null, null, k => k.Descending(boxed), cancellationToken: Ct);

        Assert.Equal([2, 5, 8], Ids(page));
    }

    [Fact]
    public async Task A_base_specification_supplies_criteria_and_includes_but_not_the_order()
    {
        using var host = TestHost.Build();
        Seed.Products(host.Db);
        var products = host.UnitOfWork.GetRepository<Product, int>();
        var spec = new ProductSpec(p => p.CategoryId == 1);
        spec.Include(p => p.Category!);

        var page = await products.GetKeysetPagedAsync(spec, 10, null, null, k => k.Ascending(p => p.Name), Ct);

        Assert.Equal(["Alpha", "Gamma"], page.Items.Select(p => p.Name)); // Delta is soft deleted
        Assert.All(page.Items, p => Assert.Equal("Tools", p.Category!.Name));

        spec.OrderByName();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            products.GetKeysetPagedAsync(spec, 10, null, null, k => k.Ascending(p => p.Name), Ct));
    }

    [Fact]
    public async Task A_domain_specification_supplies_criteria_search_and_includes()
    {
        using var host = TestHost.Build();
        Seed.Products(host.Db);
        var products = host.UnitOfWork.GetRepository<Product, int>();
        var spec = new TestSpec<Product>(p => p.Id != 1).Search("a", p => p.Name).Inc(p => p.Category!);

        var page = await products.GetKeysetPagedAsync(spec, 1, null, null, k => k.Descending(p => p.Name), Ct);
        var next = await products.GetKeysetPagedAsync(spec, 1, page.LastCursor, null, k => k.Descending(p => p.Name), Ct);

        // Beta, Gamma match (Alpha excluded, Delta soft deleted, Epsilon another tenant)
        Assert.Equal(["Gamma"], page.Items.Select(p => p.Name));
        Assert.Equal(["Beta"], next.Items.Select(p => p.Name));
        Assert.False(next.HasNext);
        Assert.All(page.Items, p => Assert.NotNull(p.Category));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            products.GetKeysetPagedAsync(new TestSpec<Product>().Asc(p => p.Name), 2, null, null, k => k.Ascending(p => p.Id), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            products.GetKeysetPagedAsync(new TestSpec<Product>().Top(3), 2, null, null, k => k.Ascending(p => p.Id), Ct));
    }

    [Fact]
    public async Task The_domain_repository_pages_aggregates_with_query_filters()
    {
        using var host = TestHost.Build(b => b.WithDomainDrivenDesign().WithRepository<Order, Guid>().Complete());
        var db = host.Db;
        for (var i = 1; i <= 5; i++)
            db.Orders.Add(new Order(Guid.Parse($"00000000-0000-7000-8000-00000000000{i}")) { Number = $"K-{i}", Priority = i % 2, IsDeleted = i == 4 });
        db.Orders.Add(new Order(Guid.Parse("00000000-0000-7000-8000-000000000009")) { Number = "K-9", Tenant = 2 });
        await db.SaveChangesAsync(Ct);
        var orders = host.Services.GetRequiredService<FS.EntityFramework.Library.Domain.IDomainRepository<Order, Guid>>();

        var first = await orders.FindKeysetPagedAsync(new TestSpec<Order>(), 2, null, null, k => k.Descending(o => o.Priority), Ct);
        var second = await orders.FindKeysetPagedAsync(new TestSpec<Order>(), 2, first.LastCursor, null, k => k.Descending(o => o.Priority), Ct);

        Assert.Equal(["K-1", "K-3"], first.Items.Select(o => o.Number));
        Assert.Equal(["K-5", "K-2"], second.Items.Select(o => o.Number));
        Assert.False(second.HasNext);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            orders.FindKeysetPagedAsync(new TestSpec<Order>().Page(0, 2), 2, null, null, k => k.Ascending(o => o.Number), Ct));
    }

    [Fact]
    public async Task A_filter_model_pages_by_its_allowed_sorts_and_skips_the_others()
    {
        using var host = TestHost.Build(services: s => s.AddSingleton(new FilterOptions
        {
            SortableProperties = [nameof(Product.Name), nameof(Product.Description)],
            FilterableProperties = [nameof(Product.Stock)]
        }));
        Seed.NumberedProducts(host.Db, 6);
        var products = host.UnitOfWork.GetRepository<Product, int>();
        var filter = new FilterModel();
        filter.Filters.Add(new FilterItem { Field = nameof(Product.Stock), Operator = "gt", Value = "1" });
        filter.Sorts.Add(new SortItem(nameof(Product.Stock))); // filterable but not sortable: skipped
        filter.Sorts.Add(new SortItem(nameof(Product.Description))); // nullable: skipped
        filter.Sorts.Add(new SortItem("name", SortDirection.Descending));

        var first = await products.GetKeysetPagedWithFilterAsync(filter, 3, null, null, Ct);
        var next = await products.GetKeysetPagedWithFilterAsync(filter, 3, first.LastCursor, null, Ct);

        Assert.Equal(["P06", "P05", "P04"], first.Items.Select(p => p.Name));
        Assert.Equal(["P03", "P02"], next.Items.Select(p => p.Name));
        Assert.False(next.HasNext);
    }

    [Fact]
    public async Task A_filter_model_respects_the_request_limits()
    {
        using var host = TestHost.Build(services: s => s.AddSingleton(new FilterOptions { MaxPageSize = 5, MaxSortItems = 1 }));
        var products = host.UnitOfWork.GetRepository<Product, int>();
        var twoSorts = new FilterModel();
        twoSorts.Sorts.Add(new SortItem(nameof(Product.Name)));
        twoSorts.Sorts.Add(new SortItem(nameof(Product.Stock)));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => products.GetKeysetPagedWithFilterAsync(new FilterModel(), 6, null, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => products.GetKeysetPagedWithFilterAsync(twoSorts, 5, null, null, Ct));
        Assert.Empty(host.Commands.Commands);
    }

    [Fact]
    public async Task A_filter_model_never_sorts_by_a_property_excluded_from_filtering()
    {
        using var host = TestHost.Build();
        var db = host.Db;
        db.Customers.AddRange(
            new Customer { Id = 1, Name = "a", PasswordHash = "z" },
            new Customer { Id = 2, Name = "b", PasswordHash = "y" },
            new Customer { Id = 3, Name = "c", PasswordHash = "x" });
        await db.SaveChangesAsync(Ct);
        var filter = new FilterModel();
        filter.Sorts.Add(new SortItem(nameof(Customer.PasswordHash)));

        var page = await host.UnitOfWork.GetRepository<Customer, long>().GetKeysetPagedWithFilterAsync(filter, 10, null, null, Ct);

        Assert.Equal([1L, 2L, 3L], page.Items.Select(c => c.Id)); // by id, not by hash
        Assert.DoesNotContain(host.Commands.Commands, c => c.Contains("ORDER BY") && c[c.IndexOf("ORDER BY", StringComparison.Ordinal)..].Contains("PasswordHash"));
    }

    private sealed class ProductSpec : FS.EntityFramework.Library.Specifications.BaseSpecification<Product>
    {
        public ProductSpec(Expression<Func<Product, bool>> criteria) => AddCriteria(criteria);
        public void Include(Expression<Func<Product, object>> include) => AddInclude(include);
        public void OrderByName() => ApplyOrderBy(p => p.Name);
    }
}
