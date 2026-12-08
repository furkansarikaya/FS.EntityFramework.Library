using System.Linq.Expressions;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Filtering;

/// <summary>
/// SearchTerm only searches mapped (or allow-listed) string properties; comparisons a type does not support are false;
/// the kind of DateTime filter values is configurable. None of them throws for untrusted input.
/// </summary>
public sealed class SearchAndComparisonTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build();

    public SearchAndComparisonTests()
    {
        Seed.Products(_host.Db);
        _host.Db.Customers.AddRange(new Customer { Name = "Ann", Email = "ann@example.com" }, new Customer { Name = "Bob" });
        _host.Db.SaveChanges();
    }

    public void Dispose() => _host.Dispose();

    private Task<List<int>> ProductIds(FilterModel filter, FilterOptions? options = null) =>
        _host.FreshContext().Products.ApplyFilter(filter, options).OrderBy(p => p.Id).Select(p => p.Id).ToListAsync(Ct);

    private static FilterModel Where(string field, string op, string? value) =>
        new() { Filters = [new FilterItem { Field = field, Operator = op, Value = value }] };

    // ===== M3: SearchTerm =====

    [Fact]
    public async Task Search_skips_properties_that_are_not_mapped()
    {
        // Regression (M3): Customer.Display (get-only, not mapped) was searched, so every search threw a translation
        // exception naming the entity and the member
        var customers = _host.FreshContext().Customers;

        Assert.Equal(["Ann"], await customers.ApplyFilter(new FilterModel { SearchTerm = "Ann" }).Select(c => c.Name).ToListAsync(Ct));
        Assert.Empty(await customers.ApplyFilter(new FilterModel { SearchTerm = "<" }).ToListAsync(Ct)); // only in Display
        Assert.Equal(["Ann"], await customers.ApplyFilter(new FilterModel { SearchTerm = "example" }).Select(c => c.Name).ToListAsync(Ct));
    }

    [Fact]
    public async Task SearchableProperties_restricts_the_search_to_the_listed_properties()
    {
        var term = new FilterModel { SearchTerm = "first" }; // Alpha's description

        Assert.Equal([1], await ProductIds(term));
        Assert.Empty(await ProductIds(term, new FilterOptions { SearchableProperties = ["Name"] }));
        Assert.Equal([1], await ProductIds(term, new FilterOptions { SearchableProperties = ["Description", "Missing", "Price", "Name.Length"] }));

        // A dotted entry follows the nested path rules
        var toys = new FilterModel { SearchTerm = "Toy" };
        Assert.Empty(await ProductIds(toys, new FilterOptions { SearchableProperties = ["Category.Name"] })); // rejected: nothing searchable, fails closed
        Assert.Equal([2], await ProductIds(toys, new FilterOptions { SearchableProperties = ["Category.Name"], AllowNestedPaths = true }));
    }

    [Fact]
    public async Task An_allow_list_that_names_none_of_the_properties_matches_nothing()
    {
        // Fail closed: a container-wide list for other entities must not turn a search into "every row"
        Assert.Empty(await ProductIds(new FilterModel { SearchTerm = "Alpha" }, new FilterOptions { SearchableProperties = ["Email"] }));
        Assert.Equal([1, 2, 3], await ProductIds(new FilterModel(), new FilterOptions { SearchableProperties = ["Email"] })); // no term: no filter
    }

    public sealed class CustomerRow
    {
        public string Name { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string Display => $"{Name} <{Email}>"; // computed: not assignable in a projection

        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public string? Note { get; set; }
    }

    [Fact]
    public async Task Projections_search_and_filter_only_members_the_projection_assigns()
    {
        // Regression (minor 5): a computed member of a DTO projection was searched, and every search threw a
        // translation exception with type names
        var rows = _host.FreshContext().Customers.Select(c => new CustomerRow { Name = c.Name, Email = c.Email });
        var anonymous = _host.FreshContext().Customers.Select(c => new { c.Name, c.Email });

        Assert.Equal(["Ann"], await rows.ApplyFilter(new FilterModel { SearchTerm = "Ann" }).Select(r => r.Name).ToListAsync(Ct));
        Assert.Empty(await rows.ApplyFilter(Where("Display", "contains", "Ann")).ToListAsync(Ct));
        Assert.Empty(await rows.ApplyFilter(Where("Note", "isnull", null)).ToListAsync(Ct));
        Assert.Equal(["Bob"], await rows.ApplyFilter(Where("Name", "eq", "Bob")).Select(r => r.Name).ToListAsync(Ct));
        Assert.Equal(["Ann"], await anonymous.ApplyFilter(new FilterModel { SearchTerm = "example" }).Select(r => r.Name).ToListAsync(Ct));
        Assert.Equal(["Bob"], await anonymous.ApplyFilter(Where("Name", "eq", "Bob")).Select(r => r.Name).ToListAsync(Ct));
    }

    public sealed record CustomerRecord(string Name, string? Email)
    {
        public string? Tag { get; init; }
    }

    [Fact]
    public async Task Constructor_projections_use_only_the_members_the_projection_assigns()
    {
        // Regression (minor 3): EF Core cannot translate a member of a type built through its constructor
        // (new CustomerRecord(c.Name, c.Email).Name), so search and filters threw with type names
        var positional = _host.FreshContext().Customers.Select(c => new CustomerRecord(c.Name, c.Email));
        var mixed = _host.FreshContext().Customers.Select(c => new CustomerRecord(c.Name, c.Email) { Tag = c.Name })
            .Where(r => r.Tag != null).OrderBy(r => r.Tag);

        // Constructor arguments are unknown fields: the search has nothing to search (term does not filter), a filter
        // matches nothing, a sort is skipped
        Assert.Equal(2, (await positional.ApplyFilter(new FilterModel { SearchTerm = "Ann" }).ToListAsync(Ct)).Count);
        Assert.Empty(await positional.ApplyFilter(Where("Name", "eq", "Ann")).ToListAsync(Ct));
        Assert.Equal(2, (await positional.ApplySort(new FilterModel { Sorts = [new SortItem("Name", SortDirection.Descending)] }).ToListAsync(Ct)).Count);

        // A member set in the object initializer works, through Where/OrderBy after the Select
        Assert.Equal(["Bob"], await mixed.ApplyFilter(new FilterModel { SearchTerm = "Bo" }).Select(r => r.Tag).ToListAsync(Ct));
        Assert.Equal(["Ann"], await mixed.ApplyFilter(Where("Tag", "eq", "Ann")).Select(r => r.Tag).ToListAsync(Ct));
        Assert.Empty(await mixed.ApplyFilter(Where("Email", "isnull", null)).ToListAsync(Ct));
    }

    public static TheoryData<string> EfOperators => ["AsNoTracking", "TagWith", "IgnoreQueryFilters", "AsSplitQuery", "AsNoTrackingWithIdentityResolution"];

    private static IQueryable<TRow> WithEfOperator<TRow>(IQueryable<TRow> query, string op) where TRow : class => op switch
    {
        "AsNoTracking" => query.AsNoTracking(),
        "TagWith" => query.TagWith("t"),
        "IgnoreQueryFilters" => query.IgnoreQueryFilters(),
        "AsSplitQuery" => query.AsSplitQuery(),
        _ => query.AsNoTrackingWithIdentityResolution()
    };

    [Theory]
    [MemberData(nameof(EfOperators))]
    public async Task Projections_followed_by_EF_Core_operators_never_throw(string op)
    {
        // Regression (final review): the projection was found only through Queryable operators, so an EF Core operator
        // after the Select (AsNoTracking, TagWith, ...) hid it, the setter rule applied and constructor members threw
        var positional = WithEfOperator(_host.FreshContext().Customers.Select(c => new CustomerRecord(c.Name, c.Email)), op);
        var mixed = WithEfOperator(_host.FreshContext().Customers.Select(c => new CustomerRecord(c.Name, c.Email) { Tag = c.Name }), op);
        var rows = WithEfOperator(_host.FreshContext().Customers.Select(c => new CustomerRow { Name = c.Name, Email = c.Email }), op);

        Assert.Equal(2, (await positional.ApplyFilter(new FilterModel { SearchTerm = "Ann" }).ToListAsync(Ct)).Count);
        Assert.Empty(await positional.ApplyFilter(Where("Name", "eq", "Ann")).ToListAsync(Ct));
        Assert.Equal(2, (await positional.ApplySort(new FilterModel { Sorts = [new SortItem("Email", SortDirection.Ascending)] }).ToListAsync(Ct)).Count);
        Assert.Empty(await mixed.ApplyFilter(Where("Name", "eq", "Ann")).ToListAsync(Ct));
        Assert.Equal(["Ann"], await mixed.ApplyFilter(Where("Tag", "eq", "Ann")).Select(r => r.Tag).ToListAsync(Ct));
        Assert.Equal(["Bob"], await rows.ApplyFilter(Where("Name", "eq", "Bob")).Select(r => r.Name).ToListAsync(Ct));
        Assert.Equal(["Ann"], await rows.ApplyFilter(new FilterModel { SearchTerm = "Ann" }).Select(r => r.Name).ToListAsync(Ct));
    }

    [Fact]
    public async Task An_unrecognised_projection_makes_every_field_unknown()
    {
        // Regression (final review): a conditional projection is not an object initializer; the setter rule applied
        // and EF Core could not translate the members. Now nothing is a field: no search, filters match nothing,
        // sorts are skipped
        var conditional = _host.FreshContext().Customers
            .Select(c => c.Name == "Ann" ? new CustomerRow { Name = c.Name } : new CustomerRow { Email = c.Email });

        Assert.Equal(2, (await conditional.ApplyFilter(new FilterModel { SearchTerm = "Ann" }).ToListAsync(Ct)).Count);
        Assert.Empty(await conditional.ApplyFilter(Where("Name", "eq", "Ann")).ToListAsync(Ct));
        Assert.Empty(await conditional.AsNoTracking().ApplyFilter(Where("Email", "isnotnull", null)).ToListAsync(Ct));
        Assert.Equal(2, (await conditional.ApplySort(new FilterModel { Sorts = [new SortItem("Name", SortDirection.Descending)] }).ToListAsync(Ct)).Count);
    }

    public sealed class RawCustomer
    {
        public string Name { get; set; } = string.Empty;
        public string? Email { get; set; }
    }

    [Fact]
    public async Task An_unmapped_element_type_from_a_raw_SQL_query_has_no_known_fields()
    {
        // Fail closed (approved): a type that is neither mapped nor read from a Select has no fields, even with setters.
        // The test model excludes properties, so the raw SQL query is closed as a whole: the search matches nothing too
        var raw = _host.FreshContext().Database.SqlQuery<RawCustomer>($"SELECT \"Name\", \"Email\" FROM \"Customers\"");

        Assert.Empty(await raw.ApplyFilter(Where("Name", "eq", "Ann")).ToListAsync(Ct));
        Assert.Empty(await raw.ApplyFilter(new FilterModel { SearchTerm = "Ann" }).ToListAsync(Ct));
        var sorted = raw.ApplySort(new FilterModel { Sorts = [new SortItem("Name", SortDirection.Descending)] });
        Assert.Same(raw.Expression, sorted.Expression); // the sort is ignored
        Assert.Equal(2, (await sorted.ToListAsync(Ct)).Count);
    }

    [Fact]
    public async Task The_search_term_is_one_parameter_for_every_property()
    {
        _host.Commands.Reset();

        await ProductIds(new FilterModel { SearchTerm = "first" });

        var sql = Assert.Single(_host.Commands.Commands);
        var parameters = System.Text.RegularExpressions.Regex.Matches(sql, @"@\w+").Select(m => m.Value).Distinct().ToList();
        Assert.Single(parameters, p => p.Contains("Value", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Repositories_use_the_registered_filter_options()
    {
        using var host = TestHost.Build(b => b.WithFilterOptions(new FilterOptions { SearchableProperties = ["Name"] }).WithNestedFilterPaths());
        Seed.Products(host.Db);
        var repository = host.UnitOfWork.GetRepository<Product, int>();

        var byDescription = await repository.GetPagedWithFilterAsync(new FilterModel { SearchTerm = "first" }, 0, 10, cancellationToken: Ct);
        var byName = await repository.GetPagedWithFilterAsync(new FilterModel { SearchTerm = "Alp" }, 0, 10, cancellationToken: Ct);
        var nested = await repository.GetPagedWithFilterAsync(Where("Category.Name", "eq", "Toys"), 0, 10, cancellationToken: Ct);

        Assert.Empty(byDescription.Items);
        Assert.Equal([1], byName.Items.Select(p => p.Id));
        Assert.Equal([2], nested.Items.Select(p => p.Id)); // WithNestedFilterPaths kept SearchableProperties and added nesting
        var options = host.Services.GetRequiredService<FilterOptions>();
        Assert.Equal((true, "Name"), (options.AllowNestedPaths, Assert.Single(options.SearchableProperties!)));
    }

    // ===== m4: comparisons without ordering =====

    [Theory]
    [InlineData("Status", "gt", "Draft", new[] { 1, 3 })]       // enums are ordered by their value
    [InlineData("Status", "lte", "Active", new[] { 1, 2 })]
    [InlineData("Name", "gt", "a", new int[0])]                  // strings: not ordered -> false, no exception
    [InlineData("Name", "lt", "z", new int[0])]
    [InlineData("IsActive", "gte", "true", new int[0])]
    [InlineData("ExternalId", "gt", "aaaaaaaa-0000-4000-8000-000000000000", new[] { 1 })] // Guid has ordering operators
    public async Task Comparisons_a_type_does_not_support_match_nothing(string field, string op, string value, int[] expected)
    {
        // Regression (m4): "Status gt 1" and "Name gt a" threw "The binary operator GreaterThan is not defined for the
        // types 'Status' and 'Status'", a 500 with type names for untrusted input
        Assert.Equal(expected, await ProductIds(Where(field, op, value)));
    }

    private readonly struct Money(decimal amount)
    {
        public decimal Amount { get; } = amount;
    }

    private sealed class Wallet
    {
        public Money Balance { get; init; }
        public bool Flag { get; init; }
    }

    [Theory]
    [InlineData("Balance", "eq")]
    [InlineData("Balance", "gt")]
    [InlineData("Flag", "lt")]
    public void A_struct_without_operators_matches_nothing_in_memory(string field, string op)
    {
        var predicate = FilterExpressionBuilder.BuildFilterExpression<Wallet>(Where(field, op, "1")).Compile();

        Assert.False(predicate(new Wallet { Balance = new Money(1), Flag = true }));
    }

    // ===== m5: DateTime kind =====

    private sealed class Stamp
    {
        public DateTime At { get; init; }
    }

    private static DateTime Parsed(string value, FilterOptions? options)
    {
        var body = (BinaryExpression)FilterExpressionBuilder.BuildFilterExpression<Stamp>(Where("At", "eq", value), options, null).Body;
        return Expression.Lambda<Func<DateTime>>(body.Right).Compile()();
    }

    [Theory]
    [InlineData("2030-01-02T03:04:05")]
    [InlineData("2030-01-02T03:04:05Z")]
    [InlineData("2030-01-02T08:49:05+05:45")]
    public void DateTime_values_are_UTC_by_default_and_Unspecified_on_request(string value)
    {
        var utc = Parsed(value, null);
        var unspecified = Parsed(value, new FilterOptions { DateTimeKind = DateTimeKind.Unspecified });

        Assert.Equal((DateTimeKind.Utc, new DateTime(2030, 1, 2, 3, 4, 5)), (utc.Kind, DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)));
        Assert.Equal((DateTimeKind.Unspecified, new DateTime(2030, 1, 2, 3, 4, 5)), (unspecified.Kind, unspecified));
        Assert.Equal(DateTimeKind.Unspecified, Parsed("not a date", new FilterOptions { DateTimeKind = DateTimeKind.Unspecified }).Kind);
    }

    [Fact]
    public void Only_Utc_and_Unspecified_are_accepted()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FilterOptions { DateTimeKind = DateTimeKind.Local });
        Assert.Throws<ArgumentOutOfRangeException>(() => new FilterOptions { DateTimeKind = (DateTimeKind)42 });
        Assert.Equal(DateTimeKind.Utc, FilterOptions.Default.DateTimeKind);
    }
}
