using System.Linq.Expressions;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Tests.Infrastructure;
using FS.EntityFramework.Library.Tests.Specifications;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Filtering;

public sealed class FilterSecurityOptionsTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build();

    public FilterSecurityOptionsTests() => DomainRepositoryTests.SeedOrders(_host.FreshContext());

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task Filter_allow_list_fails_closed_and_sort_allow_list_skips_fields()
    {
        var options = new FilterOptions { FilterableProperties = ["Number"], SortableProperties = [] };
        var forbidden = new FilterModel { Filters = [new FilterItem { Field = "Priority", Operator = "eq", Value = "1" }] };
        Assert.Empty(await _host.Db.Orders.ApplyFilter(forbidden, options).ToListAsync(Ct));

        var query = _host.Db.Orders.AsQueryable();
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Number")] }, options));
        Assert.Equal(["A-1", "A-3"], await _host.Db.Orders.ApplySort(
            new FilterModel { Sorts = [new SortItem("Number")] }, new FilterOptions { SortableProperties = ["Number"] })
            .Select(order => order.Number).ToListAsync(Ct));
    }

    [Fact]
    public async Task Nested_allow_list_matches_the_complete_dotted_path()
    {
        var allowed = new FilterOptions { AllowNestedPaths = true, FilterableProperties = ["Customer.Email"] };
        Assert.Equal(["A-1"], await _host.Db.Orders.ApplyFilter(
            new FilterModel { Filters = [new FilterItem { Field = "Customer.Email", Operator = "eq", Value = "ada@example.com" }] }, allowed)
            .Select(order => order.Number).ToListAsync(Ct));

        Assert.Empty(await _host.Db.Orders.ApplyFilter(
            new FilterModel { Filters = [new FilterItem { Field = "Customer.Name", Operator = "eq", Value = "Ada" }] }, allowed).ToListAsync(Ct));
    }

    [Fact]
    public async Task Excluded_password_hash_cannot_be_probed_by_filter_sort_or_search()
    {
        var options = new FilterOptions { AllowNestedPaths = true };
        Assert.Empty(await _host.Db.Orders.ApplyFilter(new FilterModel { SearchTerm = "stored-secret-hash" }, options).ToListAsync(Ct));
        Assert.Single(await _host.Db.Orders.ApplyFilter(new FilterModel { SearchTerm = "A-1" }, options).ToListAsync(Ct));
        Assert.Empty(await _host.Db.Orders.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Customer.PasswordHash", Operator = "startswith", Value = "stored-secret" }]
        }, options).ToListAsync(Ct));
        var query = _host.Db.Orders.AsQueryable();
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Customer.PasswordHash")] }, options));
    }

    [Fact]
    public void Filter_limits_throw_without_type_details()
    {
        var many = new FilterModel { Filters = [
            new FilterItem { Field = "Number", Operator = "eq", Value = "A" },
            new FilterItem { Field = "Priority", Operator = "eq", Value = "1" }] };
        var filterException = Assert.Throws<ArgumentException>(() => FilterExpressionBuilder.BuildFilterExpression<Order>(many,
            new FilterOptions { MaxFilterItems = 1 }, _host.Db.Model));
        Assert.DoesNotContain("Order", filterException.Message);

        var set = new FilterModel { Filters = [new FilterItem { Field = "Priority", Operator = "in", Value = "1,2,3" }] };
        var setException = Assert.Throws<ArgumentException>(() => FilterExpressionBuilder.BuildFilterExpression<Order>(set,
            new FilterOptions { MaxInValues = 2 }, _host.Db.Model));
        Assert.DoesNotContain("Order", setException.Message);
    }

    [Fact]
    public void Empty_filter_allow_list_rejects_every_field()
    {
        var filter = new FilterModel { Filters = [new FilterItem { Field = "Number", Operator = "eq", Value = "A-1" }] };
        var predicate = FilterExpressionBuilder.BuildFilterExpression<Order>(filter, new FilterOptions { FilterableProperties = [] }, _host.Db.Model);
        Assert.False(predicate.Compile()(new Order()));
    }

    [Fact]
    public async Task Repository_filter_paging_rejects_page_size_above_configured_limit()
    {
        using var limited = TestHost.Build(builder => builder.WithFilterOptions(new FilterOptions { MaxPageSize = 1 }));
        DomainRepositoryTests.SeedOrders(limited.FreshContext());
        var repository = limited.UnitOfWork.GetRepository<Order, Guid>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.GetPagedWithFilterAsync(new FilterModel(), 0, 2, cancellationToken: Ct));
    }

    [Fact]
    public async Task Excluded_property_is_blocked_on_the_owning_entity_even_when_allow_lists_are_null()
    {
        var options = new FilterOptions();
        Assert.Empty(await _host.Db.Customers.ApplyFilter(new FilterModel { SearchTerm = "stored-secret" }, options).ToListAsync(Ct));
        Assert.Empty(await _host.Db.Customers.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "PasswordHash", Operator = "startswith", Value = "stored" }]
        }, options).ToListAsync(Ct));
        var query = _host.Db.Customers.AsQueryable();
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("PasswordHash")] }, options));

        // an explicit allow-list entry does not override the exclusion
        Assert.Empty(await _host.Db.Customers.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "PasswordHash", Operator = "startswith", Value = "stored" }]
        }, new FilterOptions { FilterableProperties = ["PasswordHash"] }).ToListAsync(Ct));

        // unrestricted behavior unchanged for other fields
        Assert.Single(await _host.Db.Customers.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }]
        }, options).ToListAsync(Ct));
    }

    [Fact]
    public void Allowed_filter_values_are_still_bound_as_parameters()
    {
        var filter = new FilterModel { Filters = [new FilterItem { Field = "Number", Operator = "eq", Value = "A-1" }] };
        var expression = FilterExpressionBuilder.BuildFilterExpression<Order>(filter,
            new FilterOptions { FilterableProperties = ["Number"], MaxFilterItems = 1, MaxInValues = 1 }, _host.Db.Model);
        Assert.DoesNotContain("A-1", expression.Body.ToString());
    }

    private sealed class CustomerView
    {
        public string Name { get; set; } = string.Empty;
        public string PasswordHash { get; set; } = string.Empty;
    }

    private static FilterModel Hash(string field = "PasswordHash") =>
        new() { Filters = [new FilterItem { Field = field, Operator = "startswith", Value = "stored" }] };

    [Fact]
    public async Task Excluded_property_is_blocked_in_dto_projections()
    {
        var query = _host.Db.Customers.Select(c => new CustomerView { Name = c.Name, PasswordHash = c.PasswordHash });
        Assert.Empty(await query.ApplyFilter(Hash(), null).ToListAsync(Ct));
        Assert.Empty(await query.ApplyFilter(new FilterModel { SearchTerm = "stored" }, null).ToListAsync(Ct));
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("PasswordHash")] }, null));
        // the whole query touches an excluded property: nothing can be filtered, not even by other members
        Assert.Empty(await query.ApplyFilter(new FilterModel { SearchTerm = "Ada" }, null).ToListAsync(Ct));

        // a projection that never touches it stays filterable
        var clean = _host.Db.Customers.Select(c => new CustomerView { Name = c.Name });
        Assert.Single(await clean.ApplyFilter(new FilterModel { SearchTerm = "Ada" }, null).ToListAsync(Ct));
    }

    [Fact]
    public async Task Excluded_property_is_blocked_in_anonymous_projections_and_renames()
    {
        var anonymous = _host.Db.Customers.Select(c => new { c.Name, c.PasswordHash });
        Assert.Empty(await anonymous.ApplyFilter(Hash(), null).ToListAsync(Ct));

        var renamed = _host.Db.Customers.Select(c => new { c.Name, H = c.PasswordHash });
        Assert.Empty(await renamed.ApplyFilter(Hash("H"), null).ToListAsync(Ct));
        Assert.Empty(await renamed.ApplyFilter(new FilterModel { SearchTerm = "stored" }, null).ToListAsync(Ct));
        Assert.Same(renamed, renamed.ApplySort(new FilterModel { Sorts = [new SortItem("H")] }, null));
        Assert.Empty(await renamed.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));
    }

    [Fact]
    public void Property_of_a_complex_type_can_be_excluded()
    {
        var options = new FilterOptions { AllowNestedPaths = true };
        var filter = new FilterModel { Filters = [new FilterItem { Field = "BillingAddress.City", Operator = "eq", Value = "Izmir" }] };
        var predicate = FilterExpressionBuilder.BuildFilterExpression<Order>(filter, options, _host.Db.Model).Compile();
        Assert.False(predicate(new Order { BillingAddress = new Address("Main St", "Izmir") }));

        var street = new FilterModel { Filters = [new FilterItem { Field = "BillingAddress.Street", Operator = "eq", Value = "Main St" }] };
        Assert.True(FilterExpressionBuilder.BuildFilterExpression<Order>(street, options, _host.Db.Model).Compile()(
            new Order { BillingAddress = new Address("Main St", "Izmir") }));
    }

    [Fact]
    public void Allow_list_matching_is_case_insensitive()
    {
        var filter = new FilterModel { Filters = [new FilterItem { Field = "Number", Operator = "eq", Value = "A-1" }] };
        var predicate = FilterExpressionBuilder.BuildFilterExpression<Order>(filter, new FilterOptions { FilterableProperties = ["number"] }, _host.Db.Model);
        Assert.True(predicate.Compile()(new Order { Number = "A-1" }));

        var query = _host.Db.Orders.AsQueryable();
        Assert.NotSame(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Number")] }, new FilterOptions { SortableProperties = ["NUMBER"] }));
    }

    [Fact]
    public void Max_filter_items_counts_filters_inside_groups()
    {
        var item = new FilterItem { Field = "Number", Operator = "eq", Value = "A-1" };
        var filter = new FilterModel
        {
            Filters = [item],
            FilterGroups = [new FilterGroup { Filters = [item, item] }]
        };
        Assert.Throws<ArgumentException>(() => FilterExpressionBuilder.BuildFilterExpression<Order>(filter, new FilterOptions { MaxFilterItems = 2 }, _host.Db.Model));
        FilterExpressionBuilder.BuildFilterExpression<Order>(filter, new FilterOptions { MaxFilterItems = 3 }, _host.Db.Model);
    }

    [Fact]
    public void Max_sort_items_throws_without_type_details()
    {
        var sorts = new FilterModel { Sorts = [new SortItem("Number"), new SortItem("Priority")] };
        var exception = Assert.Throws<ArgumentException>(() => _host.Db.Orders.ApplySort(sorts, new FilterOptions { MaxSortItems = 1 }));
        Assert.DoesNotContain("Order", exception.Message);
        _host.Db.Orders.ApplySort(sorts, new FilterOptions { MaxSortItems = 2 });
    }

    [Fact]
    public async Task Projection_paging_overload_rejects_page_size_above_configured_limit()
    {
        using var limited = TestHost.Build(builder => builder.WithFilterOptions(new FilterOptions { MaxPageSize = 1 }));
        DomainRepositoryTests.SeedOrders(limited.FreshContext());
        var repository = limited.UnitOfWork.GetRepository<Order, Guid>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repository.GetPagedWithFilterAsync(order => order.Number, new FilterModel(), 0, 2, cancellationToken: Ct));
        Assert.Single((await repository.GetPagedWithFilterAsync(order => order.Number, new FilterModel(), 0, 1, cancellationToken: Ct)).Items);
    }

    [Fact]
    public async Task Nested_path_registration_keeps_the_other_filter_options()
    {
        using var host = TestHost.Build(builder => builder
            .WithFilterOptions(new FilterOptions
            {
                FilterableProperties = ["Number"],
                SortableProperties = ["Number"],
                MaxPageSize = 1,
                MaxFilterItems = 1,
                MaxInValues = 1,
                MaxSortItems = 2
            })
            .WithNestedFilterPaths());
        DomainRepositoryTests.SeedOrders(host.FreshContext());
        var repository = host.UnitOfWork.GetRepository<Order, Guid>();
        var item = new FilterItem { Field = "Number", Operator = "eq", Value = "A-1" };

        // MaxPageSize
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.GetPagedWithFilterAsync(new FilterModel(), 0, 2, cancellationToken: Ct));
        // FilterableProperties
        Assert.Empty((await repository.GetPagedWithFilterAsync(new FilterModel
        {
            Filters = [new FilterItem { Field = "Priority", Operator = "eq", Value = "1" }]
        }, 0, 1, cancellationToken: Ct)).Items);
        // MaxFilterItems
        await Assert.ThrowsAsync<ArgumentException>(() => repository.GetPagedWithFilterAsync(new FilterModel { Filters = [item, item] }, 0, 1, cancellationToken: Ct));
        // MaxInValues
        await Assert.ThrowsAsync<ArgumentException>(() => repository.GetPagedWithFilterAsync(new FilterModel
        {
            Filters = [new FilterItem { Field = "Number", Operator = "in", Value = "A-1,A-3" }]
        }, 0, 1, cancellationToken: Ct));
        // MaxSortItems
        await Assert.ThrowsAsync<ArgumentException>(() => repository.GetPagedWithFilterAsync(new FilterModel
        {
            Sorts = [new SortItem("Number"), new SortItem("Number"), new SortItem("Number")]
        }, 0, 1, cancellationToken: Ct));
        // SortableProperties: a forbidden sort is skipped, the allowed one applies
        var sorted = await repository.GetPagedWithFilterAsync(new FilterModel
        {
            Sorts = [new SortItem("Priority", SortDirection.Ascending), new SortItem("Number", SortDirection.Descending)]
        }, 0, 1, cancellationToken: Ct);
        // Priority is skipped, so the order is Number descending (A-3); were Priority applied, A-1 (priority 1) would lead
        Assert.Equal("A-3", Assert.Single(sorted.Items).Number);
    }

    [Fact]
    public async Task Computed_projection_members_reading_an_excluded_property_are_blocked()
    {
        var concat = _host.Db.Customers.Select(c => new { c.Name, Hash = c.PasswordHash + "x" });
        Assert.Empty(await concat.ApplyFilter(Hash("Hash"), null).ToListAsync(Ct));
        Assert.Empty(await concat.ApplyFilter(new FilterModel { SearchTerm = "stored" }, null).ToListAsync(Ct));
        Assert.Same(concat, concat.ApplySort(new FilterModel { Sorts = [new SortItem("Hash")] }, null));

        var lower = _host.Db.Customers.Select(c => new { c.Name, Hash = c.PasswordHash.ToLower() });
        Assert.Empty(await lower.ApplyFilter(Hash("Hash"), null).ToListAsync(Ct));

        var substring = _host.Db.Customers.Select(c => new CustomerView { Name = c.Name, PasswordHash = c.PasswordHash.Substring(0, 3) });
        Assert.Empty(await substring.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "PasswordHash", Operator = "startswith", Value = "sto" }]
        }, null).ToListAsync(Ct));

        var conditional = _host.Db.Customers.Select(c => new { c.Name, Hash = c.Name == "Ada" ? c.PasswordHash : "n/a" });
        Assert.Empty(await conditional.ApplyFilter(Hash("Hash"), null).ToListAsync(Ct));

        var computedNameOnly = _host.Db.Customers.Select(c => new { Upper = c.Name.ToUpper() });
        Assert.Single(await computedNameOnly.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Upper", Operator = "eq", Value = "ADA" }]
        }, null).ToListAsync(Ct));
    }

    [Fact]
    public async Task Inner_lambdas_and_navigations_reading_an_excluded_property_are_blocked()
    {
        var inner = _host.Db.Orders.Select(o => new { o.Number, Hash = o.Customer!.PasswordHash });
        Assert.Empty(await inner.ApplyFilter(Hash("Hash"), null).ToListAsync(Ct));

        var subquery = _host.Db.Customers.Select(c => new
        {
            c.Name,
            Hash = c.Orders.Select(o => o.Customer!.PasswordHash).FirstOrDefault()
        });
        Assert.Empty(await subquery.ApplyFilter(Hash("Hash"), null).ToListAsync(Ct));
        Assert.Same(subquery, subquery.ApplySort(new FilterModel { Sorts = [new SortItem("Hash")] }, null));
        Assert.Empty(await subquery.ApplyFilter(new FilterModel { SearchTerm = "stored" }, null).ToListAsync(Ct));

        var allowed = _host.Db.Customers.Select(c => new { FirstNumber = c.Orders.Select(o => o.Number).FirstOrDefault() });
        Assert.Equal("A-1", Assert.Single(await allowed.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "FirstNumber", Operator = "eq", Value = "A-1" }]
        }, null).ToListAsync(Ct)).FirstNumber);
    }

    [Fact]
    public async Task Chained_selects_joins_and_groupings_cannot_launder_an_excluded_property()
    {
        var chained = _host.Db.Customers.Select(c => new CustomerView { Name = c.Name, PasswordHash = c.PasswordHash })
            .Select(v => new { X = v.PasswordHash, v.Name });
        Assert.Empty(await chained.ApplyFilter(Hash("X"), null).ToListAsync(Ct));
        // every member is closed, so the search has nothing to match: it does not filter, whatever the term (no oracle)
        Assert.Equal(
            (await chained.ApplyFilter(new FilterModel { SearchTerm = "zzz-no-match" }, null).ToListAsync(Ct)).Count,
            (await chained.ApplyFilter(new FilterModel { SearchTerm = "stored" }, null).ToListAsync(Ct)).Count);
        Assert.Same(chained, chained.ApplySort(new FilterModel { Sorts = [new SortItem("X")] }, null));

        var joined = _host.Db.Orders.Join(_host.Db.Customers, o => o.CustomerId, c => c.Id, (o, c) => new { o.Number, c.PasswordHash })
            .Select(x => new { H = x.PasswordHash, x.Number });
        Assert.Empty(await joined.ApplyFilter(Hash("H"), null).ToListAsync(Ct));

        var grouped = _host.Db.Customers.GroupBy(c => c.PasswordHash).Select(g => new { K = g.Key });
        Assert.Empty(await grouped.ApplyFilter(Hash("K"), null).ToListAsync(Ct));

        // no excluded property anywhere upstream: unchanged behavior
        var clean = _host.Db.Customers.Select(c => new CustomerView { Name = c.Name }).Select(v => new { N = v.Name });
        Assert.Single(await clean.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "N", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));
    }

    [Fact]
    public async Task EF_Property_reads_of_excluded_and_shadow_properties_are_blocked()
    {
        var mapped = _host.Db.Customers.Select(c => new { c.Name, H = EF.Property<string>(c, "PasswordHash") });
        Assert.Empty(await mapped.ApplyFilter(Hash("H"), null).ToListAsync(Ct));

        var shadow = _host.Db.Customers.Select(c => new { c.Name, S = EF.Property<string?>(c, "ShadowSecret") });
        Assert.Same(shadow, shadow.ApplySort(new FilterModel { Sorts = [new SortItem("S")] }, null));

        var allowed = _host.Db.Customers.Select(c => new { N = EF.Property<string>(c, "Name") });
        Assert.Single(await allowed.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "N", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));
    }

    [Fact]
    public async Task Excluded_complex_type_property_is_blocked_in_projections()
    {
        var query = _host.Db.Orders.Select(o => new { C = o.BillingAddress.City, o.Number });
        Assert.Empty(await query.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "C", Operator = "isempty" }]
        }, null).ToListAsync(Ct));
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("C")] }, null));
        Assert.Empty(await query.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Number", Operator = "eq", Value = "A-1" }]
        }, null).ToListAsync(Ct));

        var clean = _host.Db.Orders.Select(o => new { o.Number });
        Assert.Single(await clean.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Number", Operator = "eq", Value = "A-1" }]
        }, null).ToListAsync(Ct));
    }

    [Fact]
    public async Task Set_operators_cannot_bring_in_an_excluded_property_through_a_second_source()
    {
        var other = _host.Db.Customers.Select(c => new { Name = c.PasswordHash });
        var concat = _host.Db.Customers.Select(c => new { c.Name }).Concat(other);
        Assert.Empty(await concat.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "startswith", Value = "stored" }]
        }, null).ToListAsync(Ct));
        Assert.Same(concat, concat.ApplySort(new FilterModel { Sorts = [new SortItem("Name")] }, null));

        var union = _host.Db.Customers.Select(c => new { c.Name }).Union(other);
        Assert.Empty(await union.ApplyFilter(new FilterModel { SearchTerm = "stored" }, null).ToListAsync(Ct));

        // the second source captured in a variable is scanned too
        Assert.Empty(await _host.Db.Customers.Select(c => new CustomerView { Name = c.Name })
            .Concat(_host.Db.Customers.Select(c => new CustomerView { Name = c.PasswordHash }))
            .ApplyFilter(new FilterModel { Filters = [new FilterItem { Field = "Name", Operator = "startswith", Value = "stored" }] }, null)
            .ToListAsync(Ct));
    }

    [Fact]
    public async Task Projection_to_the_entity_type_cannot_move_an_excluded_property_into_another_member()
    {
        var query = _host.Db.Customers.Select(c => new Customer { Name = c.PasswordHash });
        Assert.Empty(await query.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "startswith", Value = "stored" }]
        }, null).ToListAsync(Ct));
        Assert.Empty(await query.ApplyFilter(new FilterModel { SearchTerm = "stored" }, null).ToListAsync(Ct));
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Name")] }, null));
    }

    [Fact]
    public async Task EF_Property_with_a_variable_name_is_blocked_in_the_query_and_in_subqueries()
    {
        var name = "PasswordHash";
        var main = _host.Db.Customers.Select(c => new { c.Name, H = EF.Property<string>(c, name) });
        Assert.Empty(await main.ApplyFilter(Hash("H"), null).ToListAsync(Ct));

        var sub = _host.Db.Customers.Select(c => new
        {
            c.Name,
            H = c.Orders.Select(o => EF.Property<string>(o.Customer!, name)).FirstOrDefault()
        });
        Assert.Empty(await sub.ApplyFilter(Hash("H"), null).ToListAsync(Ct));
        Assert.Same(sub, sub.ApplySort(new FilterModel { Sorts = [new SortItem("H")] }, null));
    }

    [Fact]
    public async Task Search_fails_closed_when_every_candidate_is_excluded()
    {
        _host.Db.Vaults.Add(new Vault { Secret = "hidden-value" });
        await _host.Db.SaveChangesAsync(Ct);

        Assert.Empty(await _host.Db.Vaults.ApplyFilter(new FilterModel { SearchTerm = "hidden" }, null).ToListAsync(Ct));
        Assert.Empty(await _host.Db.Vaults.ApplyFilter(new FilterModel { SearchTerm = "zzz" }, null).ToListAsync(Ct));
    }

    [Fact]
    public async Task Queries_without_a_projection_use_the_model_rules_even_when_they_touch_an_excluded_property()
    {
        var query = _host.Db.Customers.Where(c => c.PasswordHash != "");
        Assert.Single(await query.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));
        Assert.Empty(await query.ApplyFilter(Hash(), null).ToListAsync(Ct));
    }

    [Fact]
    public async Task Set_operators_alone_and_captured_queries_count_as_projections()
    {
        var concat = _host.Db.Customers.Where(c => c.PasswordHash != "").Concat(_host.Db.Customers);
        Assert.Empty(await concat.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));

        var union = _host.Db.Customers.Where(c => c.PasswordHash != "").Union(_host.Db.Customers);
        Assert.Empty(await union.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));

        // the excluded property is only referenced by a query captured in a closure
        var captured = _host.Db.Customers.Where(x => x.PasswordHash != "");
        var viaClosure = _host.Db.Customers.Select(c => new CustomerView { Name = c.Name })
            .Where(v => captured.Any(x => x.Name == v.Name));
        Assert.Empty(await viaClosure.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));
    }

    public sealed class TaggedView
    {
        public string Name { get; set; } = string.Empty;
        public string? Tag { get; set; }
    }

    public sealed class QueryHolder
    {
        public IQueryable<string> Hashes { get; set; } = null!;
    }

    private static IQueryable<string> HashesOf(TestDbContext db) => db.Customers.Select(c => c.PasswordHash);

    private async Task AssertTagClosed(IQueryable<TaggedView> query)
    {
        foreach (var value in new[] { "stored-secret", "zzz" })
        {
            Assert.Empty(await query.ApplyFilter(new FilterModel
            {
                Filters = [new FilterItem { Field = "Tag", Operator = "startswith", Value = value }]
            }, null).ToListAsync(Ct));
        }
    }

    [Fact]
    public async Task Captured_queries_are_scanned_through_property_chains_methods_loops_and_constants()
    {
        var holder = new QueryHolder { Hashes = _host.Db.Customers.Select(c => c.PasswordHash) };
        await AssertTagClosed(_host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = holder.Hashes.FirstOrDefault() }));

        var db = _host.Db;
        await AssertTagClosed(db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = HashesOf(db).FirstOrDefault() }));

        var hashes = _host.Db.Customers.Select(c => c.PasswordHash);
        IQueryable<TaggedView> looped = null!;
        foreach (var marker in new[] { "" })
            looped = _host.Db.Customers.Select(c => new TaggedView { Name = c.Name + marker, Tag = hashes.FirstOrDefault() });
        await AssertTagClosed(looped);

        var customer = Expression.Parameter(typeof(Customer), "c");
        var first = Expression.Call(typeof(Queryable), nameof(Queryable.FirstOrDefault), [typeof(string)],
            Expression.Constant(hashes, typeof(IQueryable<string>)));
        var body = Expression.MemberInit(Expression.New(typeof(TaggedView)),
            Expression.Bind(typeof(TaggedView).GetProperty(nameof(TaggedView.Name))!, Expression.Property(customer, nameof(Customer.Name))),
            Expression.Bind(typeof(TaggedView).GetProperty(nameof(TaggedView.Tag))!, first));
        await AssertTagClosed(_host.Db.Customers.Select(Expression.Lambda<Func<Customer, TaggedView>>(body, customer)));
    }

    private static int _methodCalls;

    private static IQueryable<string> CountingHashes(TestDbContext db)
    {
        Interlocked.Increment(ref _methodCalls);
        return db.Customers.Select(c => c.PasswordHash);
    }

    [Fact]
    public void User_methods_inside_a_query_are_never_run_by_the_check_and_close_the_query()
    {
        var db = _host.Db;
        var query = db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = CountingHashes(db).FirstOrDefault() });
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Name")] }, null));
        Assert.Equal(0, Volatile.Read(ref _methodCalls));
    }

    private static IQueryable<string> Unevaluable() => throw new InvalidOperationException("cannot be evaluated");

    [Fact]
    public void A_captured_query_that_cannot_be_evaluated_closes_the_query()
    {
        var query = _host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = Unevaluable().FirstOrDefault() });
        Assert.Same(query, query.ApplySort(new FilterModel { Sorts = [new SortItem("Name")] }, null));
    }

    [Fact]
    public async Task Excluded_property_read_through_an_interface_is_blocked()
    {
        var query = _host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = ((IHasHash)c).PasswordHash });
        await AssertTagClosed(query);
    }

    [Fact]
    public async Task Closed_queries_still_validate_the_request_limits()
    {
        var query = _host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = c.PasswordHash });
        var item = new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" };
        Assert.Throws<ArgumentException>(() => query.ApplyFilter(new FilterModel { Filters = [item, item] }, new FilterOptions { MaxFilterItems = 1 }));
        Assert.Empty(await query.ApplyFilter(new FilterModel { Filters = [item] }, new FilterOptions { MaxFilterItems = 1 }).ToListAsync(Ct));
    }

    [Fact]
    public void Max_in_values_allows_exactly_the_limit()
    {
        var options = new FilterOptions { MaxInValues = 2 };
        var two = new FilterModel { Filters = [new FilterItem { Field = "Priority", Operator = "in", Value = "1,2" }] };
        var three = new FilterModel { Filters = [new FilterItem { Field = "Priority", Operator = "in", Value = "1,2,3" }] };
        FilterExpressionBuilder.BuildFilterExpression<Order>(two, options, _host.Db.Model);
        Assert.Throws<ArgumentException>(() => FilterExpressionBuilder.BuildFilterExpression<Order>(three, options, _host.Db.Model));
    }

    [Fact]
    public void Build_filter_expression_fails_closed_for_an_unmapped_type_when_the_model_excludes_properties()
    {
        var filter = new FilterModel { Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }] };
        var predicate = FilterExpressionBuilder.BuildFilterExpression<TaggedView>(filter, null, _host.Db.Model).Compile();
        Assert.False(predicate(new TaggedView { Name = "Ada" }));
    }

    [Fact]
    public async Task Queries_hidden_in_arrays_and_other_non_chain_nodes_close_the_query()
    {
        var arr = new[] { _host.Db.Customers.Select(c => c.PasswordHash) };
        await AssertTagClosed(_host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = arr[0].FirstOrDefault() }));

        var list = new List<IQueryable<string>> { _host.Db.Customers.Select(c => c.PasswordHash) };
        await AssertTagClosed(_host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = list[0].FirstOrDefault() }));

        await AssertTagClosed(_host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = arr.First().FirstOrDefault() }));
        await AssertTagClosed(_host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = list.First().FirstOrDefault() }));

        IQueryable<string>? none = null;
        var fallback = _host.Db.Customers.Select(c => c.PasswordHash);
        await AssertTagClosed(_host.Db.Customers.Select(c => new TaggedView { Name = c.Name, Tag = (none ?? fallback).FirstOrDefault() }));

        var condition = true;
        await AssertTagClosed(_host.Db.Customers.Select(c => new TaggedView
        {
            Name = c.Name,
            Tag = (condition ? fallback : none!).FirstOrDefault()
        }));
    }

    [Fact]
    public async Task A_legitimate_captured_list_does_not_close_the_query()
    {
        var names = new List<string> { "Ada" };
        var query = _host.Db.Customers.Where(c => names.Contains(c.Name)).Select(c => new TaggedView { Name = c.Name });
        Assert.Single(await query.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));

        var inline = _host.Db.Customers.Where(c => new[] { "Ada" }.Contains(c.Name)).Select(c => new TaggedView { Name = c.Name });
        Assert.Single(await inline.ApplyFilter(new FilterModel
        {
            Filters = [new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" }]
        }, null).ToListAsync(Ct));
    }

    [Fact]
    public void Query_operators_are_recognised_by_type_identity_and_signature_never_by_assembly_name()
    {
        Assert.True(FilterPathResolver.IsQueryOperator(typeof(Queryable).GetMethods().First(m => m.Name == nameof(Queryable.Select))));
        Assert.True(FilterPathResolver.IsQueryOperator(typeof(EF).GetMethod(nameof(EF.Property))!));
        Assert.True(FilterPathResolver.IsQueryOperator(typeof(EntityFrameworkQueryableExtensions).GetMethods().First(m => m.Name == "AsNoTracking")));
        // a provider operator from a Microsoft-signed EF Core assembly (AsSplitQuery lives in the Relational assembly)
        Assert.True(FilterPathResolver.IsQueryOperator(typeof(RelationalQueryableExtensions).GetMethod(nameof(RelationalQueryableExtensions.AsSplitQuery))!));

        // a user assembly named like EF Core is not trusted
        var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new System.Reflection.AssemblyName("Acme.EntityFrameworkCore"), System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var type = assembly.DefineDynamicModule("m").DefineType("Helpers", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Abstract | System.Reflection.TypeAttributes.Sealed);
        var method = type.DefineMethod("Column", System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static, typeof(int), Type.EmptyTypes);
        var il = method.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var created = type.CreateType();
        Assert.False(FilterPathResolver.IsQueryOperator(created.GetMethod("Column")!));

        Assert.False(FilterPathResolver.IsQueryOperator(typeof(FilterSecurityOptionsTests).GetMethod(nameof(Query_operators_are_recognised_by_type_identity_and_signature_never_by_assembly_name))!));
    }

    public sealed class SqlRow
    {
        public string Name { get; set; } = string.Empty;
    }

    [Fact]
    public async Task Raw_sql_queries_are_closed_when_the_model_excludes_properties()
    {
        var item = new FilterItem { Field = "Name", Operator = "eq", Value = "Ada" };

        var fromSql = _host.Db.Customers.FromSqlRaw("select * from Customers");
        Assert.Empty(await fromSql.ApplyFilter(new FilterModel { Filters = [item] }, null).ToListAsync(Ct));
        Assert.Same(fromSql, fromSql.ApplySort(new FilterModel { Sorts = [new SortItem("Name")] }, null));

        var sqlQuery = _host.Db.Database.SqlQueryRaw<SqlRow>("select Name from Customers");
        Assert.Empty(await sqlQuery.ApplyFilter(new FilterModel { Filters = [item] }, null).ToListAsync(Ct));
        Assert.Same(sqlQuery, sqlQuery.ApplySort(new FilterModel { Sorts = [new SortItem("Name")] }, null));
    }

    [Fact]
    public async Task Raw_sql_scalar_queries_are_closed_only_when_an_exclusion_exists_in_the_process()
    {
        var length = new FilterModel { Filters = [new FilterItem { Field = "Length", Operator = "eq", Value = "3" }] };
        var query = _host.Db.Database.SqlQueryRaw<string>("select 'Ada' as Value");

        // no exclusion was ever configured (flag overridden for this async flow only): the query is filterable
        using (ExclusionTracker.OverrideForCurrentFlow(false))
            Assert.Single(await query.ApplyFilter(length, null).ToListAsync(Ct));

        // an exclusion exists somewhere in the process: the model of a SqlQuery root is unknown, so it fails closed
        using (ExclusionTracker.OverrideForCurrentFlow(true))
            Assert.Empty(await query.ApplyFilter(length, null).ToListAsync(Ct));
    }

    [Fact]
    public void ExcludeFromFiltering_records_the_exclusion_for_the_process()
    {
        // TestDbContext configures ExcludeFromFiltering(); building its model sets the process-wide flag
        _ = _host.Db.Model;
        Assert.True(ExclusionTracker.Seen);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
