using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.Models;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// FilterExpressionBuilder (ApplyFilter) translated to real SQL: every operator, every value type, nested navigation
/// paths, LIKE escaping and the null semantics of NOT IN.
/// <para>
/// Case semantics (documented provider difference, not a library choice): Contains/StartsWith/EndsWith/Equals become
/// plain SQL comparisons, so they follow the column collation. SQL Server's default collation
/// (SQL_Latin1_General_CP1_CI_AS) ignores case; PostgreSQL's default collation is deterministic and case-sensitive.
/// </para>
/// Tenant 1 live items: Alpha(1), beta(2), Gamma(3), "Sale 50% off"(6), "Sale 500 off"(7).
/// </summary>
public abstract class FilterScenarios(DatabaseServer server) : ProviderTest(server)
{
    private async Task<int[]> Ids(params FilterItem[] filters) => await Ids(new FilterModel { Filters = [.. filters] });

    private async Task<int[]> Ids(FilterModel filter, FilterOptions? options = null)
    {
        var host = Host();
        return await host.Db.Items.ApplyFilter(filter, options).OrderBy(i => i.Id).Select(i => i.Id).ToArrayAsync(Ct);
    }

    private static readonly FilterOptions Nested = new() { AllowNestedPaths = true };

    private Task<int[]> NestedIds(FilterItem filter) => Ids(new FilterModel { Filters = [filter] }, Nested);

    /// <summary>Items with a category (1, 2, 3) sorted by the model's sorts only, so a skipped key is visible.</summary>
    private async Task<int[]> Sorted(FilterOptions? options, params SortItem[] sorts)
    {
        var host = Host();
        return await host.Db.Items.Where(i => i.Category != null)
            .ApplySort(new FilterModel { Sorts = [.. sorts] }, options).Select(i => i.Id).ToArrayAsync(Ct);
    }

    private int[] CaseInsensitiveOnly(params int[] ids) => Server.CaseInsensitiveStringComparison ? ids : [];

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await SeedAsync(Seed.Items);
    }

    [Fact]
    public async Task Equals_and_NotEquals_on_strings_follow_the_collation()
    {
        AssertIds([1], await Ids(new FilterItem("Name", FilterOperator.Equals, "Alpha")));
        AssertIds(CaseInsensitiveOnly(1), await Ids(new FilterItem("Name", FilterOperator.Equals, "ALPHA")));
        AssertIds([2, 3, 6, 7], await Ids(new FilterItem("Name", FilterOperator.NotEquals, "Alpha")));
    }

    [Fact]
    public async Task Contains_StartsWith_EndsWith_case_semantics_per_provider()
    {
        AssertIds([6, 7], await Ids(new FilterItem("Name", FilterOperator.Contains, "ale")));
        // "Alpha" matches "al" only when case is ignored; "Sale ..." matches on both
        AssertIds(Server.CaseInsensitiveStringComparison ? [1, 6, 7] : [6, 7], await Ids(new FilterItem("Name", FilterOperator.Contains, "al")));
        AssertIds(CaseInsensitiveOnly(1, 6, 7), await Ids(new FilterItem("Name", FilterOperator.Contains, "AL")));

        AssertIds([3], await Ids(new FilterItem("Name", FilterOperator.StartsWith, "G")));
        AssertIds(CaseInsensitiveOnly(3), await Ids(new FilterItem("Name", FilterOperator.StartsWith, "g")));

        AssertIds([1, 2, 3], await Ids(new FilterItem("Name", FilterOperator.EndsWith, "a")));
        AssertIds(CaseInsensitiveOnly(1, 2, 3), await Ids(new FilterItem("Name", FilterOperator.EndsWith, "A")));
    }

    [Fact]
    public async Task LIKE_wildcards_in_values_are_matched_literally()
    {
        AssertIds([6], await Ids(new FilterItem("Name", FilterOperator.Contains, "50%")));
        AssertIds([6], await Ids(new FilterItem("Name", FilterOperator.StartsWith, "Sale 50%")));
        AssertIds([6], await Ids(new FilterItem("Description", FilterOperator.Contains, "_")));
        AssertIds([6], await Ids(new FilterItem("Description", FilterOperator.EndsWith, "_a")));
    }

    [Fact]
    public async Task Comparison_operators_on_decimal_and_int()
    {
        AssertIds([3], await Ids(new FilterItem("Price", FilterOperator.Equals, "30.25")));
        AssertIds([2, 3], await Ids(new FilterItem("Price", FilterOperator.GreaterThan, "10.5")));
        AssertIds([1, 2, 3], await Ids(new FilterItem("Price", FilterOperator.GreaterThanOrEqual, "10.5")));
        AssertIds([6], await Ids(new FilterItem("Price", FilterOperator.LessThan, "6")));
        AssertIds([6, 7], await Ids(new FilterItem("Price", FilterOperator.LessThanOrEqual, "6")));
        AssertIds([1, 3], await Ids(new FilterItem("Stock", FilterOperator.GreaterThanOrEqual, "5")));
        AssertIds([1, 3], await Ids(new FilterItem("IsActive", FilterOperator.Equals, "true")));
    }

    [Fact]
    public async Task In_and_NotIn_on_int_enum_and_string()
    {
        AssertIds([2, 3], await Ids(new FilterItem("Stock", FilterOperator.In, "0, 10")));
        AssertIds([1, 6, 7], await Ids(new FilterItem("Stock", FilterOperator.NotIn, "0,10")));

        AssertIds([3], await Ids(new FilterItem("Status", FilterOperator.Equals, "discontinued")));
        AssertIds([2, 3, 7], await Ids(new FilterItem("Status", FilterOperator.In, "Draft,Discontinued")));
        AssertIds([2, 3, 7], await Ids(new FilterItem("Status", FilterOperator.NotIn, "Active")));

        AssertIds([1, 3], await Ids(new FilterItem("Name", FilterOperator.In, "Alpha,Gamma,Nope")));
    }

    [Fact]
    public async Task Guid_values_and_NotIn_keeps_null_rows_like_LINQ()
    {
        var alpha = Seed.AlphaExternalId.ToString();
        var beta = Seed.BetaExternalId.ToString();

        AssertIds([1], await Ids(new FilterItem("ExternalId", FilterOperator.Equals, alpha)));
        AssertIds([1, 2], await Ids(new FilterItem("ExternalId", FilterOperator.In, $"{alpha},{beta}")));

        // !list.Contains(x.ExternalId) is true for NULL in LINQ; EF Core compensates SQL's NOT IN null semantics
        AssertIds([2, 3, 6, 7], await Ids(new FilterItem("ExternalId", FilterOperator.NotIn, alpha)));
        AssertIds([2, 6, 7], await Ids(new FilterItem("CategoryId", FilterOperator.NotIn, "1")));
    }

    [Fact]
    public async Task Null_and_empty_operators()
    {
        AssertIds([2], await Ids(new FilterItem("Description", FilterOperator.IsNull)));
        AssertIds([1, 3, 6, 7], await Ids(new FilterItem("Description", FilterOperator.IsNotNull)));
        AssertIds([2, 3], await Ids(new FilterItem("Description", FilterOperator.IsEmpty)));
        AssertIds([1, 6, 7], await Ids(new FilterItem("Description", FilterOperator.IsNotEmpty)));
        AssertIds([6, 7], await Ids(new FilterItem("CategoryId", FilterOperator.IsNull)));
    }

    // Stored DateTime values are UTC (2030-01-01 and 2030-02-01; PostgreSQL timestamptz stores nothing else). A filter
    // value must mean the same instant on every machine, whatever its time zone.

    [Fact]
    public async Task DateTime_value_with_UTC_designator()
    {
        AssertIds([1], await Ids(new FilterItem("ReleasedAt", FilterOperator.Equals, "2030-01-01T00:00:00Z")));
        AssertIds([3], await Ids(new FilterItem("ReleasedAt", FilterOperator.GreaterThan, "2030-01-15T00:00:00Z")));
    }

    [Fact]
    public async Task DateTime_value_without_designator()
    {
        AssertIds([3], await Ids(new FilterItem("ReleasedAt", FilterOperator.GreaterThan, "2030-01-15")));
        AssertIds([1], await Ids(new FilterItem("ReleasedAt", FilterOperator.LessThan, "2030-01-15T00:00:00")));
    }

    [Fact]
    public async Task DateTimeOffset_values_in_UTC_and_with_an_offset()
    {
        AssertIds([3], await Ids(new FilterItem("ListedAt", FilterOperator.GreaterThan, "2030-01-15T00:00:00Z")));
        AssertIds([1], await Ids(new FilterItem("ListedAt", FilterOperator.Equals, "2030-01-01T00:00:00Z")));
        // The same instant as 2030-02-01T00:00:00Z, written with a +03:00 offset
        AssertIds([3], await Ids(new FilterItem("ListedAt", FilterOperator.Equals, "2030-02-01T03:00:00+03:00")));
    }

    [Fact]
    public async Task Nested_navigation_paths_translate_to_joins()
    {
        // Nested paths are opt-in (FilterOptions.AllowNestedPaths / WithNestedFilterPaths)
        AssertIds([1, 3], await NestedIds(new FilterItem("Category.Name", FilterOperator.Equals, "Tools")));
        AssertIds([2], await NestedIds(new FilterItem("Category.Department.Name", FilterOperator.Equals, "Toys")));
        AssertIds([2], await NestedIds(new FilterItem("category.department.name", FilterOperator.StartsWith, "To")));
        AssertIds([1, 3], await NestedIds(new FilterItem("Category.Department.Id", FilterOperator.In, "1")));
        // Rows without a category: the LEFT JOIN yields NULL, and NULL <> 'Tools' is true under EF Core's C# null semantics
        AssertIds([2, 6, 7], await NestedIds(new FilterItem("Category.Name", FilterOperator.NotEquals, "Tools")));

        // Sort through a navigation, then by id: Tools(3, 1), Games(2)
        var sorted = await Sorted(Nested, new SortItem("Category.Name", SortDirection.Descending), new SortItem("Id", SortDirection.Descending));
        Assert.Equal([3, 1, 2], sorted);
    }

    [Fact]
    public async Task Nested_paths_are_rejected_by_default()
    {
        // Without the opt-in a nested filter item is false (no rows, no error) and a nested sort key is skipped
        AssertIds([], await Ids(new FilterItem("Category.Name", FilterOperator.Equals, "Tools")));
        AssertIds([], await Ids(new FilterItem("Category.Name", FilterOperator.NotEquals, "Tools")));
        AssertIds([], await Ids(new FilterItem("Category.Department.Id", FilterOperator.In, "1")));
        AssertIds([1, 3], await Ids(new FilterModel
        {
            Filters = [new FilterItem("Stock", FilterOperator.GreaterThanOrEqual, "5")],
            FilterGroups = [new FilterGroup { Logic = FilterLogic.Or, Filters = [new FilterItem("Category.Name", FilterOperator.Equals, "Games"), new FilterItem("IsActive", FilterOperator.Equals, "true")] }]
        }));

        var sorted = await Sorted(null, new SortItem("Category.Name", SortDirection.Descending), new SortItem("Id", SortDirection.Descending));
        Assert.Equal([3, 2, 1], sorted);
        // Even when enabled, collection navigations and unmapped members are rejected
        AssertIds([], await Ids(new FilterModel { Filters = [new FilterItem("Category.Items.Count", FilterOperator.GreaterThan, "0")] }, Nested));
    }

    [Fact]
    public async Task Filter_groups_and_search_term()
    {
        var model = new FilterModel
        {
            Filters = [new FilterItem("Price", FilterOperator.LessThan, "100")],
            FilterGroups =
            [
                new FilterGroup
                {
                    Logic = FilterLogic.Or,
                    Filters = [new FilterItem("Name", FilterOperator.Equals, "Alpha"), new FilterItem("Stock", FilterOperator.Equals, "0")]
                }
            ]
        };
        AssertIds([1, 2], await Ids(model));

        AssertIds([1], await Ids(new FilterModel { SearchTerm = "item" }));
        AssertIds(CaseInsensitiveOnly(1), await Ids(new FilterModel { SearchTerm = "ITEM" }));
    }

    [Fact]
    public async Task Paged_filter_with_sorts_from_the_model()
    {
        var items = Host().UnitOfWork.GetRepository<Item, int>();
        var filter = new FilterModel
        {
            Filters = [new FilterItem("Price", FilterOperator.GreaterThan, "5")],
            Sorts = [new SortItem("Price", SortDirection.Descending)]
        };

        var first = await items.GetPagedWithFilterAsync(filter, 0, 2, cancellationToken: Ct);
        var second = await items.GetPagedWithFilterAsync(filter, 1, 2, cancellationToken: Ct);

        Assert.Equal(4, first.Count);
        Assert.Equal(2, first.Pages);
        Assert.Equal([3, 2], first.Items.Select(i => i.Id));
        Assert.Equal([1, 7], second.Items.Select(i => i.Id));
    }
}

public sealed class PostgresFilterTests(DatabaseServers servers) : FilterScenarios(servers.Postgres);

public sealed class SqlServerFilterTests(DatabaseServers servers) : FilterScenarios(servers.SqlServer);

/// <summary>
/// <see cref="FilterOptions.DateTimeKind"/> against a PostgreSQL <c>timestamp without time zone</c> column (SQL Server:
/// <c>datetime2</c>, which accepts every kind). Seed: Shift 1 at 2030-01-02 03:04:05, Shift 2 a day later.
/// </summary>
public abstract class DateTimeKindScenarios(DatabaseServer server) : ProviderTest(server)
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await SeedAsync(db => db.Shifts.AddRange(
            new Shift { Id = 1, StartsAt = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Unspecified) },
            new Shift { Id = 2, StartsAt = new DateTime(2030, 1, 3, 3, 4, 5, DateTimeKind.Unspecified) }));
    }

    private static readonly FilterModel AtShiftOne = new() { Filters = [new FilterItem("StartsAt", FilterOperator.Equals, "2030-01-02T03:04:05Z")] };
    private static readonly FilterModel AfterShiftOne = new() { Filters = [new FilterItem("StartsAt", FilterOperator.GreaterThan, "2030-01-02T03:04:05")] };

    private async Task<int[]> Ids(FilterModel filter, FilterOptions? options) =>
        await Host().Db.Shifts.ApplyFilter(filter, options).OrderBy(s => s.Id).Select(s => s.Id).ToArrayAsync(Ct);

    [Fact]
    public async Task Unspecified_kind_filters_a_timestamp_without_time_zone_column()
    {
        var unspecified = new FilterOptions { DateTimeKind = DateTimeKind.Unspecified };

        AssertIds([1], await Ids(AtShiftOne, unspecified));
        AssertIds([2], await Ids(AfterShiftOne, unspecified));
    }

    [Fact]
    public async Task The_default_Utc_kind_is_refused_by_Npgsql_for_timestamp_without_time_zone()
    {
        if (Server is PostgresServer)
        {
            // Documented provider constraint: why FilterOptions.DateTimeKind exists
            var error = await Assert.ThrowsAnyAsync<Exception>(() => Ids(AtShiftOne, null));
            Assert.Contains("Kind=UTC", error.ToString());
        }
        else
        {
            AssertIds([1], await Ids(AtShiftOne, null));
        }
    }
}

public sealed class PostgresDateTimeKindTests(DatabaseServers servers) : DateTimeKindScenarios(servers.Postgres);

public sealed class SqlServerDateTimeKindTests(DatabaseServers servers) : DateTimeKindScenarios(servers.SqlServer);
