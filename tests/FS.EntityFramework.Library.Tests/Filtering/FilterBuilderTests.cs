using FS.EntityFramework.Library.Models;

namespace FS.EntityFramework.Library.Tests.Filtering;

public sealed class FilterBuilderTests
{
    private static (string Field, string Operator, string? Value)[] Items(IEnumerable<FilterItem> items) =>
        items.Select(i => (i.Field, i.Operator, i.Value)).ToArray();

    [Fact]
    public void Non_generic_builder_records_every_condition_with_its_operator()
    {
        var model = FilterBuilder.Create()
            .Search("term")
            .Where("A", FilterOperator.Equals, "1")
            .WhereIf(true, "B", FilterOperator.NotEquals, "2")
            .WhereIf(false, "Skipped", FilterOperator.Equals, "x")
            .WhereEquals("C", "3")
            .WhereNotEquals("D", "4")
            .WhereContains("E", "5")
            .WhereStartsWith("F", "6")
            .WhereEndsWith("G", "7")
            .WhereGreaterThan("H", "8")
            .WhereGreaterThanOrEqual("I", "9")
            .WhereLessThan("J", "10")
            .WhereLessThanOrEqual("K", "11")
            .WhereIsNull("L")
            .WhereIsNotNull("M")
            .WhereIsEmpty("N")
            .WhereIsNotEmpty("O")
            .WhereIn("P", "1,2")
            .WhereNotIn("Q", "3,4")
            .WhereBetween("R", "5", "6")
            .OrderBy("S")
            .OrderByDescending("T")
            .Build();

        Assert.Equal("term", model.SearchTerm);
        Assert.Equal(
        [
            ("A", "equals", "1"), ("B", "notequals", "2"), ("C", "equals", "3"), ("D", "notequals", "4"),
            ("E", "contains", "5"), ("F", "startswith", "6"), ("G", "endswith", "7"), ("H", "greaterthan", "8"),
            ("I", "greaterthanorequal", "9"), ("J", "lessthan", "10"), ("K", "lessthanorequal", "11"),
            ("L", "isnull", null), ("M", "isnotnull", null), ("N", "isempty", null), ("O", "isnotempty", null),
            ("P", "in", "1,2"), ("Q", "notin", "3,4"), ("R", "greaterthanorequal", "5"), ("R", "lessthanorequal", "6")
        ], Items(model.Filters));
        Assert.Equal([("S", SortDirection.Ascending), ("T", SortDirection.Descending)],
            model.Sorts.Select(s => (s.Field, s.Direction)));
        Assert.Empty(model.FilterGroups);
    }

    [Fact]
    public void Non_generic_groups_record_logic_and_conditions()
    {
        var model = FilterBuilder.Create()
            .OrGroup(g => g
                .Where("A", FilterOperator.Contains, "x")
                .WhereEquals("B", "1")
                .WhereNotEquals("C", "2")
                .WhereContains("D", "3")
                .WhereGreaterThan("E", "4")
                .WhereGreaterThanOrEqual("F", "5")
                .WhereLessThan("G", "6")
                .WhereLessThanOrEqual("H", "7")
                .WhereIsNull("I")
                .WhereIsNotNull("J")
                .WhereIn("K", "1")
                .WhereNotIn("L", "2"))
            .AndGroup(g => g.WhereEquals("M", "3"))
            .Build();

        Assert.Equal(FilterLogic.Or, model.FilterGroups[0].Logic);
        Assert.Equal(
        [
            ("A", "contains", "x"), ("B", "equals", "1"), ("C", "notequals", "2"), ("D", "contains", "3"),
            ("E", "greaterthan", "4"), ("F", "greaterthanorequal", "5"), ("G", "lessthan", "6"),
            ("H", "lessthanorequal", "7"), ("I", "isnull", null), ("J", "isnotnull", null), ("K", "in", "1"),
            ("L", "notin", "2")
        ], Items(model.FilterGroups[0].Filters));
        Assert.Equal(FilterLogic.And, model.FilterGroups[1].Logic);
        Assert.Equal([("M", "equals", "3")], Items(model.FilterGroups[1].Filters));
    }

    [Fact]
    public void Build_returns_an_independent_snapshot()
    {
        var builder = FilterBuilder.Create().WhereEquals("A", "1");
        var first = builder.Build();

        builder.WhereEquals("B", "2").OrderBy("A").OrGroup(g => g.WhereEquals("C", "3"));
        first.Filters.Clear();

        Assert.Empty(first.Sorts);
        Assert.Equal(2, builder.Build().Filters.Count);
    }

    [Fact]
    public void Generic_builder_extracts_property_paths_and_formats_values_invariantly()
    {
        object?[] inValues = [1, 3];
        var arraySet = FilterBuilder<Product>.Create().WhereIn(p => p.Id, inValues).Build();
        Assert.Equal("1,3", arraySet.Filters.Single().Value);

        var date = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var model = FilterBuilder<Product>.Create()
            .Search("s")
            .Where(p => p.Name, FilterOperator.Equals, "Alpha")
            .WhereIf(true, p => p.Stock, FilterOperator.GreaterThan, 5)
            .WhereIf(false, p => p.Stock, FilterOperator.LessThan, 1)
            .WhereEquals(p => p.Price, 20.5m)
            .WhereNotEquals(p => p.IsActive, true)
            .WhereContains(p => p.Name, "a")
            .WhereStartsWith(p => p.Name, "A")
            .WhereEndsWith(p => p.Name, "z")
            .WhereGreaterThan(p => p.Rating, 4.25)
            .WhereGreaterThanOrEqual(p => p.ReleasedAt, date)
            .WhereLessThan(p => p.Weight, 1.5f)
            .WhereLessThanOrEqual(p => p.Status, ProductStatus.Active)
            .WhereIsNull(p => p.Description)
            .WhereIsNotNull(p => p.ExternalId)
            .WhereIsEmpty(p => p.Description)
            .WhereIsNotEmpty(p => p.Category!.Name)
            .WhereIn(p => p.Id, 1, null!, 3)
            .WhereNotIn(p => p.Status, ProductStatus.Draft, ProductStatus.Discontinued)
            .WhereBetween(p => p.Views, 10L, 20L)
            .WhereDateRange(p => p.ReleasedAt, date, date.AddDays(1))
            .Where(p => p.ExternalId, FilterOperator.Equals, Seed.AlphaExternalId)
            .Where(p => p.Description, FilterOperator.Equals, null)
            .Where(p => p.Name, FilterOperator.Equals, new Plain())
            .OrderBy(p => p.Category!.Name)
            .OrderByDescending(p => p.Price)
            .Build();

        Assert.Equal("s", model.SearchTerm);
        Assert.Equal(
        [
            ("Name", "equals", "Alpha"), ("Stock", "greaterthan", "5"), ("Price", "equals", "20.5"),
            ("IsActive", "notequals", "True"), ("Name", "contains", "a"), ("Name", "startswith", "A"),
            ("Name", "endswith", "z"), ("Rating", "greaterthan", "4.25"),
            ("ReleasedAt", "greaterthanorequal", "01/02/2030 03:04:05"), ("Weight", "lessthan", "1.5"),
            ("Status", "lessthanorequal", "Active"), ("Description", "isnull", null), ("ExternalId", "isnotnull", null),
            ("Description", "isempty", null), ("Category.Name", "isnotempty", null), ("Id", "in", "1,3"),
            ("Status", "notin", "Draft,Discontinued"), ("Views", "greaterthanorequal", "10"),
            ("Views", "lessthanorequal", "20"), ("ReleasedAt", "greaterthanorequal", "01/02/2030 03:04:05"),
            ("ReleasedAt", "lessthanorequal", "01/03/2030 03:04:05"),
            ("ExternalId", "equals", "aaaaaaaa-0000-4000-8000-000000000001"), ("Description", "equals", null),
            ("Name", "equals", "plain")
        ], Items(model.Filters));
        Assert.Equal([("Category.Name", SortDirection.Ascending), ("Price", SortDirection.Descending)],
            model.Sorts.Select(s => (s.Field, s.Direction)));
    }

    [Fact]
    public void Generic_groups_record_logic_and_conditions()
    {
        var model = FilterBuilder<Product>.Create()
            .OrGroup(g => g
                .Where(p => p.Name, FilterOperator.Equals, "A")
                .WhereEquals(p => p.Stock, 1)
                .WhereNotEquals(p => p.Stock, 2)
                .WhereContains(p => p.Name, "b")
                .WhereStartsWith(p => p.Name, "c")
                .WhereEndsWith(p => p.Name, "d")
                .WhereGreaterThan(p => p.Stock, 3)
                .WhereGreaterThanOrEqual(p => p.Stock, 4)
                .WhereLessThan(p => p.Stock, 5)
                .WhereLessThanOrEqual(p => p.Stock, 6)
                .WhereIsNull(p => p.Description)
                .WhereIsNotNull(p => p.Description)
                .WhereIsEmpty(p => p.Description)
                .WhereIsNotEmpty(p => p.Description)
                .WhereIn(p => p.Id, 1, 2)
                .WhereNotIn(p => p.Id, 3))
            .AndGroup(g => g.WhereEquals(p => p.IsActive, false))
            .Build();

        Assert.Equal(FilterLogic.Or, model.FilterGroups[0].Logic);
        Assert.Equal(
        [
            ("Name", "equals", "A"), ("Stock", "equals", "1"), ("Stock", "notequals", "2"), ("Name", "contains", "b"),
            ("Name", "startswith", "c"), ("Name", "endswith", "d"), ("Stock", "greaterthan", "3"),
            ("Stock", "greaterthanorequal", "4"), ("Stock", "lessthan", "5"), ("Stock", "lessthanorequal", "6"),
            ("Description", "isnull", null), ("Description", "isnotnull", null), ("Description", "isempty", null),
            ("Description", "isnotempty", null), ("Id", "in", "1,2"), ("Id", "notin", "3")
        ], Items(model.FilterGroups[0].Filters));
        Assert.Equal([("IsActive", "equals", "False")], Items(model.FilterGroups[1].Filters));
    }

    [Fact]
    public void Generic_builder_rejects_expressions_that_are_not_property_accesses()
    {
        var builder = FilterBuilder<Product>.Create();

        var ex = Assert.Throws<ArgumentException>(() => builder.Where(p => p.Name.ToUpper(), FilterOperator.Equals, "A"));
        Assert.Contains("does not refer to a property", ex.Message);
        Assert.Throws<ArgumentException>(() => builder.OrderBy(p => 42));
    }

    [Fact]
    public void Scopes_add_reusable_conditions()
    {
        var model = FilterBuilder<Product>.Create().ApplyScope(new ActiveScope()).WhereEquals(p => p.Name, "Alpha").Build();

        Assert.Equal([("IsActive", "equals", "True"), ("Name", "equals", "Alpha")], Items(model.Filters));
        Assert.Equal([1], FilterExpressionBuilderTests.Apply(model));
    }

    private sealed class ActiveScope : IFilterScope<Product>
    {
        public void Apply(FilterBuilder<Product> builder) => builder.WhereEquals(p => p.IsActive, true);
    }

    private sealed class Plain
    {
        public override string ToString() => "plain";
    }
}
