using System.Globalization;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.Models;

namespace FS.EntityFramework.Library.Tests.Filtering;

/// <summary>
/// FilterExpressionBuilder evaluated in memory (the compiled expression over a fixed catalog). The same expressions
/// are run through SQLite in <see cref="FilterTranslationTests"/>.
/// </summary>
public sealed class FilterExpressionBuilderTests
{
    /// <summary>Same data as <see cref="Seed.Products"/> (without categories, tenants or soft delete).</summary>
    internal static List<Product> Catalog() =>
    [
        new()
        {
            Id = 1, Name = "Alpha", Description = "first item", Price = 10m, Stock = 5, Views = 100, Rating = 4.5,
            Weight = 1.5f, Rank = 1, IsActive = true, Status = ProductStatus.Active,
            ReleasedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), AvailableFrom = new DateOnly(2030, 1, 1),
            ExternalId = Seed.AlphaExternalId, ParentStock = 1, Category = new Category { Id = 1, Name = "Tools" }
        },
        new()
        {
            Id = 2, Name = "Beta", Description = null, Price = 20m, Stock = 0, Views = 200, Rating = 3.0, Weight = 2.5f,
            Rank = 2, Status = ProductStatus.Draft, Category = new Category { Id = 2, Name = "Toys" }
        },
        new()
        {
            Id = 3, Name = "Gamma", Description = "", Price = 30.5m, Stock = 10, Views = 300, Rating = 5.0, Weight = 3.5f,
            Rank = 3, IsActive = true, Status = ProductStatus.Discontinued,
            ReleasedAt = new DateTime(2030, 2, 1, 0, 0, 0, DateTimeKind.Utc), AvailableFrom = new DateOnly(2030, 2, 1),
            Category = new Category { Id = 1, Name = "Tools" }
        },
        new()
        {
            Id = 4, Name = "Delta", Description = "deleted", Price = 40m, Stock = 3, Views = 400, Rating = 1.0, Rank = 4,
            IsActive = true, Status = ProductStatus.Active, Category = new Category { Id = 1, Name = "Tools" }
        },
        new() { Id = 5, Name = "Epsilon", Price = 50m, Stock = 7, Views = 500, Rank = 5, Category = new Category { Id = 3, Name = "Misc" } }
    ];

    internal static int[] Apply(FilterModel filter) =>
        Catalog().Where(FilterExpressionBuilder.BuildFilterExpression<Product>(filter).Compile()).Select(p => p.Id).ToArray();

    private static int[] Apply(string field, string op, string? value) =>
        Apply(new FilterModel { Filters = [new FilterItem { Field = field, Operator = op, Value = value }] });

    /// <summary>Every operator and alias, with the ids it must select (shared with the SQLite translation tests).</summary>
    public static TheoryData<string, string, string?, int[]> Operators => new()
    {
        { "Name", "equals", "Alpha", [1] },
        { "Name", "eq", "Alpha", [1] },
        { "Name", "EQUALS", "Alpha", [1] },
        { "Name", "notequals", "Alpha", [2, 3, 4, 5] },
        { "Name", "neq", "Alpha", [2, 3, 4, 5] },
        { "Name", "contains", "ta", [2, 4] },
        { "Name", "startswith", "Ga", [3] },
        { "Name", "sw", "Ga", [3] },
        { "Name", "endswith", "lon", [5] },
        { "Name", "ew", "lon", [5] },
        { "Stock", "greaterthan", "5", [3, 5] },
        { "Stock", "gt", "5", [3, 5] },
        { "Stock", "greaterthanorequal", "5", [1, 3, 5] },
        { "Stock", "gte", "5", [1, 3, 5] },
        { "Stock", "lessthan", "5", [2, 4] },
        { "Stock", "lt", "5", [2, 4] },
        { "Stock", "lessthanorequal", "5", [1, 2, 4] },
        { "Stock", "lte", "5", [1, 2, 4] },
        { "Description", "isnull", null, [2, 5] },
        { "Description", "isnotnull", null, [1, 3, 4] },
        { "Description", "isempty", null, [2, 3, 5] },
        { "Description", "isnotempty", null, [1, 4] },
        { "Id", "in", "1, 3,5", [1, 3, 5] },
        { "Id", "notin", "1,3", [2, 4, 5] },
        { "Name", "in", "Beta,Gamma", [2, 3] },
        { "ParentStock", "in", "1", [1] },
        { "name", "eq", "Beta", [2] },          // property names are case-insensitive
        { "Description", "eq", null, [2, 5] },  // null value compares with null
        { "Description", "eq", "", [2, 5] },    // empty value is the default (null for strings)
    };

    [Theory]
    [MemberData(nameof(Operators))]
    public void Every_operator_and_alias_selects_the_expected_rows(string field, string op, string? value, int[] expected) =>
        Assert.Equal(expected, Apply(field, op, value));

    public static TheoryData<string, string, string, int[]> TypedValues => new()
    {
        { "Price", "gt", "20.5", [3, 4, 5] },               // decimal, invariant culture
        { "Price", "eq", "30.5", [3] },
        { "Rating", "gte", "4.5", [1, 3] },                  // double
        { "Weight", "lt", "2", [1, 4, 5] },                  // float
        { "Views", "eq", "200", [2] },                       // long
        { "Rank", "eq", "3", [3] },                          // short (Convert.ChangeType path)
        { "IsActive", "eq", "true", [1, 3, 4] },
        { "IsActive", "eq", "1", [1, 3, 4] },
        { "IsActive", "eq", "YES", [1, 3, 4] },
        { "IsActive", "eq", "on", [1, 3, 4] },
        { "IsActive", "eq", "enabled", [1, 3, 4] },
        { "IsActive", "eq", "false", [2, 5] },
        { "IsActive", "eq", "nonsense", [2, 5] },            // anything else is false
        { "Status", "eq", "active", [1, 4] },                // enum, case-insensitive
        { "Status", "eq", "2", [3] },                        // enum by number
        { "Status", "eq", "nope", [2, 5] },                  // unknown enum name -> first value (Draft)
        { "ReleasedAt", "gte", "2030-01-15", [3] },          // DateTime?
        { "ReleasedAt", "lt", "not a date", [] },            // unparsable -> DateTime.MinValue
        { "AvailableFrom", "eq", "2030-02-01", [3] },        // DateOnly?
        { "AvailableFrom", "gt", "bad", [1, 3] },            // unparsable -> DateOnly.MinValue
        { "ExternalId", "eq", "aaaaaaaa-0000-4000-8000-000000000001", [1] }, // Guid?
        { "ExternalId", "eq", "not-a-guid", [] },            // unparsable -> Guid.Empty
        { "Stock", "eq", "abc", [2] },                       // unparsable int -> 0
        { "ParentStock", "eq", "1", [1] },                   // int?
        { "Stock", "in", "x,10", [2, 3] },                   // unparsable set item -> 0
    };

    [Theory]
    [MemberData(nameof(TypedValues))]
    public void Values_are_converted_to_the_property_type(string field, string op, string value, int[] expected) =>
        Assert.Equal(expected, Apply(field, op, value));

    [Theory]
    [InlineData("Stock", "contains", "1")]       // string operators on non-string properties
    [InlineData("Stock", "startswith", "1")]
    [InlineData("Stock", "endswith", "1")]
    [InlineData("Stock", "isnull", null)]         // a non-nullable value type is never null
    [InlineData("Stock", "isempty", null)]        // empty only applies to strings
    [InlineData("Stock", "isnotempty", null)]
    [InlineData("Id", "in", "")]                  // empty set
    [InlineData("Id", "in", " , ,")]
    [InlineData("Missing", "eq", "x")]            // unknown property
    [InlineData("Name", "eq", null)]
    public void Conditions_that_can_never_match_select_nothing(string field, string op, string? value) =>
        Assert.Empty(Apply(field, op, value));

    [Theory]
    [InlineData("Stock", "isnotnull")]
    [InlineData("Id", "notin")]
    public void Conditions_that_always_match_select_everything(string field, string op) =>
        Assert.Equal([1, 2, 3, 4, 5], Apply(field, op, ""));

    [Theory]
    [InlineData("Name;DROP TABLE Products")]
    [InlineData("Name OR 1=1")]
    [InlineData("1Name")]
    [InlineData("_Name")]
    [InlineData("Name--")]
    [InlineData("Na me")]
    [InlineData("Name'")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Category..Name")]
    [InlineData("Category.")]
    [InlineData("Category.Missing")]
    public void Invalid_or_unknown_field_names_are_rejected_safely(string field)
    {
        Assert.Empty(Apply(field, "eq", "Alpha"));
        Assert.Empty(Apply(field, "isnotnull", null));
    }

    [Theory]
    [InlineData("like")]
    [InlineData("between")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void Invalid_operators_throw_with_the_list_of_valid_ones(string? op)
    {
        var ex = Assert.Throws<ArgumentException>(() => Apply("Name", op!, "x"));

        Assert.StartsWith($"Invalid filter operator: '{op}'.", ex.Message);
        Assert.Contains("equals, notequals, contains", ex.Message);
        Assert.Contains("gte, lt, lte, sw, ew", ex.Message);
        Assert.EndsWith("Valid operators: equals, notequals, contains, startswith, endswith, greaterthan, greaterthanorequal, " +
            "lessthan, lessthanorequal, isnull, isnotnull, isempty, isnotempty, in, notin, eq, neq, gt, gte, lt, lte, sw, ew",
            ex.Message);
    }

    [Fact]
    public void Navigation_paths_need_the_opt_in_and_the_model()
    {
        // Nested paths are off by default (see NestedFilterPathTests); with the opt-in and the EF Core model they resolve
        Assert.Empty(Apply("Category.Name", "eq", "Tools"));

        using var host = TestHost.Build();
        var options = new FilterOptions { AllowNestedPaths = true };
        int[] Nested(string field, string op, string value) => Catalog()
            .Where(FilterExpressionBuilder.BuildFilterExpression<Product>(
                new FilterModel { Filters = [new FilterItem { Field = field, Operator = op, Value = value }] }, options, host.Db.Model).Compile())
            .Select(p => p.Id).ToArray();

        Assert.Equal([1, 3, 4], Nested("Category.Name", "eq", "Tools"));
        Assert.Equal([2], Nested("category.name", "sw", "To" + "y"));
        Assert.Equal([5], Nested("Category.Id", "gt", "2"));
    }

    [Theory]
    [InlineData("Ürün", new[] { 7 })]      // non-ASCII identifiers are valid field names
    [InlineData("_Hidden", new[] { 7 })]
    [InlineData("Ürün2", new int[0])]
    public void Field_names_are_identifiers_of_any_script(string field, int[] expected) =>
        Assert.Equal(expected, new[] { new Unicode { Id = 7, Ürün = "x", _Hidden = "x" } }
            .Where(FilterExpressionBuilder.BuildFilterExpression<Unicode>(
                new FilterModel { Filters = [new FilterItem { Field = field, Operator = "eq", Value = "x" }] }).Compile())
            .Select(u => u.Id));

    [Fact]
    public void Search_term_matches_any_string_property_and_combines_with_filters()
    {
        Assert.Equal([1], Apply(new FilterModel { SearchTerm = "first" }));   // Description
        Assert.Equal([1, 3, 4], Apply(new FilterModel
        {
            SearchTerm = "a",
            Filters = [new FilterItem("Stock", FilterOperator.GreaterThan, "1"), new FilterItem("Name", FilterOperator.EndsWith, "a")]
        }));
        Assert.Equal([1, 2, 3, 4, 5], Apply(new FilterModel { SearchTerm = "" }));
        Assert.Equal([1, 2, 3, 4, 5], Apply(new FilterModel()));
    }

    [Fact]
    public void Search_term_on_a_type_without_string_properties_matches_everything()
    {
        var expression = FilterExpressionBuilder.BuildFilterExpression<NoStrings>(new FilterModel { SearchTerm = "x" }).Compile();

        Assert.True(expression(new NoStrings()));
    }

    [Fact]
    public void Groups_combine_with_and_or_logic_and_with_top_level_filters()
    {
        var anyOf = new FilterModel
        {
            FilterGroups = [new FilterGroup { Logic = FilterLogic.Or, Filters = [new FilterItem("Name", FilterOperator.Equals, "Alpha"), new FilterItem("Stock", FilterOperator.Equals, "0")] }]
        };
        var allOf = new FilterModel
        {
            FilterGroups = [new FilterGroup { Logic = FilterLogic.And, Filters = [new FilterItem("IsActive", FilterOperator.Equals, "true"), new FilterItem("Stock", FilterOperator.LessThan, "6")] }]
        };
        var combined = new FilterModel
        {
            Filters = [new FilterItem("Price", FilterOperator.GreaterThan, "15")],
            FilterGroups =
            [
                anyOf.FilterGroups[0],
                new FilterGroup { Logic = FilterLogic.Or, Filters = [] }, // empty groups are skipped
                new FilterGroup { Logic = FilterLogic.Or, Filters = [new FilterItem("Rank", FilterOperator.LessThan, "5")] }
            ]
        };

        Assert.Equal([1, 2], Apply(anyOf));
        Assert.Equal([1, 4], Apply(allOf));
        Assert.Equal([2], Apply(combined));
        Assert.Equal([1, 2, 3, 4, 5], Apply(new FilterModel { FilterGroups = [new FilterGroup()] }));
    }

    [Fact]
    public void Group_with_a_rejected_field_is_false_inside_or_logic()
    {
        var model = new FilterModel
        {
            FilterGroups = [new FilterGroup { Logic = FilterLogic.Or, Filters = [new FilterItem("Name;--", FilterOperator.Equals, "x"), new FilterItem("Id", FilterOperator.Equals, "2")] }]
        };

        Assert.Equal([2], Apply(model));
    }

    [Fact]
    public void Filter_item_defaults_and_operator_strings()
    {
        var item = new FilterItem();
        Assert.Equal(string.Empty, item.Field);
        Assert.Equal("equals", item.Operator);
        Assert.Equal(string.Empty, item.Value);

        Assert.Equal(
            ["equals", "notequals", "contains", "startswith", "endswith", "greaterthan", "greaterthanorequal", "lessthan",
                "lessthanorequal", "isnull", "isnotnull", "isempty", "isnotempty", "in", "notin"],
            Enum.GetValues<FilterOperator>().Select(o => o.ToFilterString()));
        Assert.Throws<ArgumentOutOfRangeException>(() => ((FilterOperator)99).ToFilterString());

        var sort = new SortItem();
        Assert.Equal(string.Empty, sort.Field);
        Assert.Equal(SortDirection.Ascending, sort.Direction);
        Assert.Equal(FilterLogic.And, new FilterGroup().Logic);
    }

    [Theory]
    [InlineData("At", "eq", "2030-01-02T03:04:05+03:00", new[] { 2 })]   // ISO 8601 with an offset (same instant as 00:04:05Z)
    [InlineData("At", "eq", "2030-01-02T00:04:05Z", new[] { 2 })]
    [InlineData("At", "gt", "2030-01-02T00:04:05", new[] { 3 })]         // no offset: taken as UTC
    [InlineData("At", "lt", "2030-01-02", new[] { 1 })]
    [InlineData("Maybe", "eq", "2030-06-01T00:00:00+00:00", new[] { 3 })] // DateTimeOffset?
    [InlineData("At", "gte", "not a date", new[] { 1, 2, 3 })]           // unparsable -> DateTimeOffset.MinValue
    public void DateTimeOffset_values_are_parsed_invariantly_as_ISO_8601(string field, string op, string value, int[] expected)
    {
        // Regression: DateTimeOffset went to Convert.ChangeType, which cannot create one, so the value silently became
        // DateTimeOffset.MinValue and every comparison was against year 1
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            var filter = new FilterModel { Filters = [new FilterItem { Field = field, Operator = op, Value = value }] };
            var predicate = FilterExpressionBuilder.BuildFilterExpression<Stamped>(filter).Compile();
            Assert.Equal(expected, Stamps().Where(predicate).Select(s => s.Id));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static List<Stamped> Stamps() =>
    [
        new() { Id = 1, At = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero) },
        new() { Id = 2, At = new DateTimeOffset(2030, 1, 2, 0, 4, 5, TimeSpan.Zero) },
        new() { Id = 3, At = new DateTimeOffset(2030, 1, 3, 0, 0, 0, TimeSpan.FromHours(2)), Maybe = new DateTimeOffset(2030, 6, 1, 0, 0, 0, TimeSpan.Zero) },
    ];

    private sealed class Stamped
    {
        public int Id { get; set; }
        public DateTimeOffset At { get; set; }
        public DateTimeOffset? Maybe { get; set; }
    }

    private sealed class Unicode
    {
        public int Id { get; set; }
        public string Ürün { get; set; } = "";
        public string _Hidden { get; set; } = "";
    }

    private sealed class NoStrings
    {
        public int Number { get; set; }
    }
}
