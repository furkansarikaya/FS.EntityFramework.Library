# Filtering and sorting

A `FilterModel` describes a search term, filter conditions, OR/AND groups and sort keys. Build it in code with
`FilterBuilder<T>`, or deserialize it from a request, and apply it with a repository or directly to any `IQueryable<T>`.

```csharp
using FS.EntityFramework.Library.Extensions;   // ApplyFilter, ApplySort
using FS.EntityFramework.Library.Models;       // FilterBuilder, FilterModel, FilterOperator

var filter = FilterBuilder<Product>.Create()
    .Search(request.SearchTerm)
    .WhereIf(request.MinPrice.HasValue, p => p.Price, FilterOperator.GreaterThanOrEqual, request.MinPrice)
    .WhereIf(request.MaxPrice.HasValue, p => p.Price, FilterOperator.LessThanOrEqual, request.MaxPrice)
    .WhereIsNull(p => p.DiscontinuedAt)
    .OrderByDescending(p => p.CreatedAt)
    .OrderBy(p => p.Name)                       // ThenBy
    .Build();

// Through a repository (pageIndex is zero-based)
var page = await uow.GetRepository<Product, int>().GetPagedWithFilterAsync(filter, pageIndex: 0, pageSize: 20);

// Or on any query
var rows = await db.Products.ApplyFilter(filter).ApplySort(filter).ToListAsync();
```

## How a `FilterModel` is evaluated

```
SearchTerm  AND  Filters[0] AND Filters[1] ...  AND  (Group 1)  AND  (Group 2) ...
```

- `SearchTerm`: `Contains` on the entity's searchable string properties, combined with OR (null-safe), with one
  parameter for the term. In an EF Core query these are the string properties **mapped** in the model (never
  `[NotMapped]`/computed, shadow or navigation members); without a model, every public `string` property. Restrict
  them with `FilterOptions.SearchableProperties` (see [Searchable properties](#searchable-properties)). If the
  allow-list names none of the entity's string properties, the search matches no rows (fails closed); without an
  allow-list, an entity with no string property is not filtered by the term.
- Projections in an EF Core query: the fields are the members the query's last `Select` assigns, read from that
  `Select` (operators after it that keep the element type keep them: `Where`, `OrderBy`, `Skip`, `Take`, and EF Core's
  `AsNoTracking`, `TagWith`, `IgnoreQueryFilters`, `AsSplitQuery`, ...): object initializer members (`new Dto { A = x.A }`) and
  anonymous type members. Members passed only to a constructor (`new Dto(x.A, x.B)`, positional records) are unknown
  fields, because EF Core cannot translate them back: a filter on one matches nothing, a sort on one is skipped and
  the search does not use it (a search with no searchable member does not filter, as for an entity without string
  properties). Computed getters and `[NotMapped]` members match nothing. Nothing throws. To filter a positional
  record, set the members in an object initializer (`new Dto(x.A, x.B) { C = x.C }` uses `C`) or filter before the
  `Select`. When the element type is not mapped and the query has no recognisable projection (a conditional
  `Select(x => c ? new Dto { ... } : new Dto { ... })`, or a source other than `Select` such as
  `Database.SqlQuery<Dto>(...)`), every field is unknown in the same way (fails closed, even for members with setters). Nested paths (`Inner.Name`) on a projection match nothing: nested paths need a mapped type.
- `Filters`: combined with AND.
- `FilterGroups`: each group combines its filters with its `Logic` (`FilterLogic.And` / `FilterLogic.Or`); groups are
  ANDed with the rest.
- `Sorts`: applied in order (`OrderBy`, then `ThenBy`). Repository methods use them only when you pass no explicit
  `orderBy`.

Values are bound as **SQL parameters** (`in`/`notin` as a single collection parameter), never inlined into the SQL
text: one query plan serves every value, and values appear in logs only with sensitive data logging on. `%` and `_`
in `contains`/`startswith`/`endswith` values are matched literally.

## Security limits and allow-lists

`FilterOptions` can restrict client controlled fields and request size. `FilterableProperties` and
`SortableProperties` accept complete field paths (for example, `Customer.Email`); `null` preserves the default of all
mapped fields, while an empty list rejects every field. A rejected filter matches no rows and a rejected sort is
skipped. **`FilterableProperties` does not restrict `SearchTerm`**: search is controlled only by `SearchableProperties`
(and by `ExcludeFromFiltering()`), so set both when you restrict the fields.

```csharp
var options = new FilterOptions
{
    FilterableProperties = ["Number", "Priority", "Customer.Email"],
    SortableProperties = ["Number", "CreatedAt"],
    SearchableProperties = ["Number"],
    MaxFilterItems = 12,
    MaxInValues = 100,
    MaxSortItems = 3,
    MaxPageSize = 200
};
```

`MaxFilterItems` counts top-level conditions and conditions in groups. `MaxInValues` limits values in each `in` or
`notin` condition, `MaxSortItems` the number of sort items. Exceeding any of them throws `ArgumentException` with a generic message. `MaxPageSize` is enforced by
both `GetPagedWithFilterAsync` overloads and throws `ArgumentOutOfRangeException` when the requested page is too large.

Exclude sensitive mapped properties in `OnModelCreating` with `builder.Property(x => x.Secret).ExcludeFromFiltering()`.
The annotation excludes a property from direct filtering, sorting, and search, including when the corresponding
allow-lists are `null`. It also applies to nested paths (`Customer.PasswordHash`) and to queries that project the
property into a DTO or an anonymous type, including a renamed member (`new { H = c.PasswordHash }`). For a property
of a complex type, configure it on the complex property builder:

```csharp
builder.ComplexProperty(o => o.BillingAddress, a => a.Property(x => x.City).ExcludeFromFiltering());
```

The exclusion is read from the EF Core model, so it does not apply to a plain in-memory `IQueryable` (for example
`list.AsQueryable()`), which has no model; use the allow-lists there.

A query that contains a projection or combination (`Select`, `SelectMany`, `Join`, `GroupJoin`, `GroupBy`, or a set
operator such as `Concat` and `Union`) and touches an excluded property anywhere (any member access in any argument,
inner lambda or captured query, `EF.Property` with an excluded name, or `EF.Property` with a name that is not a constant)
cannot be filtered, sorted or searched: every filter matches no rows, sorts are skipped and the search matches nothing,
because the source of its fields can no longer be traced. Queries captured in variables or held by field/property chains or constants are scanned too (only those chains are
read, by reflection, never by running user code). Everything else that may produce a query inside the query (an array or
list element, a coalesce, a conditional, an invocation, a user method, a collection of queries) is not evaluated and
closes the query; LINQ, `EF` and EF Core's own operators (recognised by type identity and signing key, not by name) do not.
A raw SQL query (`FromSql`, `FromSqlRaw`, `FromSqlInterpolated`, `SqlQuery`, `SqlQueryRaw`) can select any column under any
name, so it is closed whenever the model excludes a property. A `SqlQuery`/`SqlQueryRaw` root carries no model; it is
closed once any model in the process has called `ExcludeFromFiltering()` (a process-wide flag that only turns on when the
annotation is configured) and stays filterable before that. A query without a projection, or a projection that never touches an excluded property, keeps
the normal rules. A search whose candidate string properties are all excluded matches nothing.

A captured collection of collections (`List<List<string>>`, `string[][]`) may carry queries and closes the query as
well: capture a flat list instead.

**A closed query returns no rows** for any filter: it does not throw. Request limits (`MaxFilterItems`, ...) are still
validated. The check is deliberately conservative and has false positives: a `Where` that uses an excluded property
followed by a clean projection (`Customers.Where(c => c.PasswordHash != "").Select(c => new { c.Name })`) is closed, and
members are matched by name and CLR type, so a same-named member of another type assignable to or from the excluded
property's type, or a type mapped both as owned and as complex type with one excluded member, can be rejected. Filter
before adding the condition, or move the excluded-property condition out of the query, to avoid it.

`FilterExpressionBuilder.BuildFilterExpression` does not see the query, so it does not apply the projection rule (only
`ApplyFilter` and `ApplySort` do). With a model that excludes properties it makes every condition false when the element
type is not mapped.

## Operators

| `FilterOperator` | String (alias) | Value |
|---|---|---|
| `Equals` | `equals` (`eq`) | one value |
| `NotEquals` | `notequals` (`neq`) | one value |
| `Contains` | `contains` | string |
| `StartsWith` | `startswith` (`sw`) | string |
| `EndsWith` | `endswith` (`ew`) | string |
| `GreaterThan` | `greaterthan` (`gt`) | one value |
| `GreaterThanOrEqual` | `greaterthanorequal` (`gte`) | one value |
| `LessThan` | `lessthan` (`lt`) | one value |
| `LessThanOrEqual` | `lessthanorequal` (`lte`) | one value |
| `IsNull` / `IsNotNull` | `isnull` / `isnotnull` | none |
| `IsEmpty` / `IsNotEmpty` | `isempty` / `isnotempty` | none |
| `In` / `NotIn` | `in` / `notin` | comma-separated list, e.g. `"1,2,3"` |

Operator strings are case-insensitive. An unknown operator throws `ArgumentException` listing the valid ones.
`FilterOperator.ToFilterString()` returns the canonical string of an operator (for example to build a `FilterModel`
for a client).
`NotIn` keeps rows whose value is `NULL`, like LINQ's `!list.Contains(x)` (EF Core compensates SQL's `NOT IN` semantics).

String comparisons (`equals`, `contains`, …) follow the database collation: case-insensitive on SQL Server's default
collation, case-sensitive on PostgreSQL's. See [Database providers](../providers.md#string-comparison-and-ordering).

### Value conversion

Values are strings in the model and converted to the property type with the invariant culture:

| Property type | Accepted value | Notes |
|---|---|---|
| numbers, `bool`, `Guid`, enums, `DateOnly`, `string` | invariant text | enums by name (case-insensitive) or number |
| `DateTime` | ISO 8601 | parsed as UTC: `Z`/offset values become the UTC instant, values without a designator are taken as UTC; `Kind = Utc`, or `Unspecified` (same wall-clock time) with `FilterOptions.DateTimeKind` |
| `DateTimeOffset` | ISO 8601 | no offset means UTC; normalized to offset 0 (same instant) before binding |
| `TimeOnly` | `HH:mm[:ss]` | invariant |

A value that cannot be parsed does not throw: dates and times become their `MinValue` (`DateTime` with `Kind = Utc`),
`Guid` becomes `Guid.Empty`, an enum its first value, and other types their default (`0`, `false`, `null`). Because
dates are UTC, send UTC instants or values with
an explicit offset; a local time without a designator is interpreted as UTC.

For PostgreSQL `timestamp without time zone` columns, which reject `Kind = Utc` parameters, set
`new FilterOptions { DateTimeKind = DateTimeKind.Unspecified }` (see [Database providers](../providers.md)).

`gt`/`gte`/`lt`/`lte` need an ordered type: numbers, dates and times, `Guid`, enums (by underlying value), or a type
with comparison operators. On `string`, `bool` or another type without ordering the item matches nothing (`false`);
it does not throw. Use `startswith`/`in` for strings.

## Building filters

### `FilterBuilder<T>` (type-safe)

Field names come from lambdas, so they are checked by the compiler.

```csharp
var filter = FilterBuilder<Product>.Create()
    .WhereEquals(p => p.IsActive, true)
    .WhereBetween(p => p.Price, 100m, 999m)                         // >= and <=
    .WhereDateRange(p => p.CreatedAt, from, to)                      // DateTime range, inclusive
    .WhereIn(p => p.Status, ProductStatus.Draft, ProductStatus.Live)
    .WhereNotIn(p => p.CategoryId, 5, 10)
    .OrGroup(g => g                                                  // AND ( Price > 1000 OR IsFeatured )
        .WhereGreaterThan(p => p.Price, 1000m)
        .WhereEquals(p => p.IsFeatured, true))
    .Build();
```

Also available: `Where(field, op, value)`, `WhereIf(condition, field, op, value)`, `WhereNotEquals`, `WhereContains`,
`WhereStartsWith`, `WhereEndsWith`, `WhereGreaterThan[OrEqual]`, `WhereLessThan[OrEqual]`, `WhereIsNull`,
`WhereIsNotNull`, `WhereIsEmpty`, `WhereIsNotEmpty`, `AndGroup`, `OrderBy`, `OrderByDescending`, `ApplyScope`.

A lambda through a navigation (`p => p.Category.Name`) produces the nested path `"Category.Name"`, which needs the
[opt-in](#nested-paths).

### Reusable scopes

```csharp
public sealed class ActiveProductScope : IFilterScope<Product>
{
    public void Apply(FilterBuilder<Product> builder) =>
        builder.WhereEquals(p => p.IsActive, true).WhereIsNull(p => p.DiscontinuedAt);
}

var filter = FilterBuilder<Product>.Create()
    .ApplyScope(new ActiveProductScope())
    .WhereGreaterThan(p => p.Price, 100m)
    .Build();
```

### `FilterBuilder` (string field names)

For field names that arrive as strings (an API that lets clients pick fields):

```csharp
var filter = FilterBuilder.Create()
    .Search("laptop")
    .WhereGreaterThanOrEqual(nameof(Product.Price), "500")
    .OrGroup(g => g.WhereEquals("CategoryId", "1").WhereEquals("CategoryId", "2"))
    .OrderByDescending(nameof(Product.CreatedAt))
    .Build();
```

### `FilterModel` directly (JSON)

```csharp
var filter = new FilterModel
{
    SearchTerm = "laptop",
    Filters =
    [
        new FilterItem(nameof(Product.Price), FilterOperator.GreaterThanOrEqual, "500"),
        new FilterItem { Field = "Status", Operator = "in", Value = "1,2,3" },
        new FilterItem { Field = "Price", Operator = "lte", Value = "999" }
    ],
    FilterGroups = [new FilterGroup { Logic = FilterLogic.Or, Filters = [ /* ... */ ] }],
    Sorts = [new SortItem("CreatedAt", SortDirection.Descending)]
};
```

## Field names and safety

A `FilterModel` is often built from untrusted input. Field resolution is therefore strict, and **an invalid or unknown
field never throws and never echoes type names**: the filter item becomes `false` (matches nothing) and the sort key
is skipped. Only an invalid operator throws.

- Each dotted segment must be an identifier: Unicode letters, digits and `_`, not starting with a digit
  (`Ürün` is fine); the whole path is at most 256 characters; `..` or a trailing dot are rejected.
- Names are matched case-insensitively; an ambiguous name is rejected.
- In an EF Core query the field must be **mapped** in the model: an unmapped property (a computed getter,
  `[NotMapped]`) is rejected. For an in-memory `IQueryable` (no model) public properties are used.

## Nested paths

Dotted paths through navigations (`"Category.Name"`, `"Customer.Address.City"`) are **off by default**: without the
opt-in such a filter item matches nothing and such a sort key is skipped. This keeps clients from probing the columns
of related tables.

Turn them on for every repository call:

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithNestedFilterPaths(maxDepth: 2)    // registers FilterOptions { AllowNestedPaths = true, MaxNavigationDepth = 2 }
    .Build();
```

Or per query:

```csharp
var options = new FilterOptions { AllowNestedPaths = true, MaxNavigationDepth = 1 };
var rows = await db.Products.ApplyFilter(filter, options).ApplySort(filter, options).ToListAsync();
```

With the opt-in a path is accepted only when:

- it has at most `MaxNavigationDepth` navigation hops (`"Category.Name"` is 1; default 2; must be ≥ 1);
- every intermediate segment is an EF-mapped **reference** navigation, owned type or complex property;
- the last segment is a mapped scalar property;
- no segment is a collection navigation, indexer, method, `[NotMapped]`/unmapped or shadow member.

Nested paths need the EF Core model, so they are resolved only for EF Core queries (or when a model is passed to
`FilterExpressionBuilder.BuildFilterExpression<T>(filter, options, model)`). They translate to joins; a row with no
related entity has `NULL` there, so `Category.Name neq "Tools"` also returns rows without a category (EF Core's C#
null semantics).

`GetPagedWithFilterAsync` reads the `FilterOptions` registered in the application container and falls back to
`FilterOptions.Default` (nested paths off).

`WithNestedFilterPaths()` and `WithFilterOptions()` register one container-wide singleton: it applies to every
repository of every context type resolved from that container, not only to the context of the builder you called it
on. For different policies per context or endpoint, pass `FilterOptions` per query (`ApplyFilter(filter, options)`).

## Searchable properties

By default `SearchTerm` searches every mapped string property. For entities with columns a client must not be able to
probe (password hashes, tokens, internal notes), list the searchable properties:

```csharp
// For every repository (GetPagedWithFilterAsync)
services.AddFSEntityFramework<AppDbContext>()
    .WithFilterOptions(new FilterOptions { SearchableProperties = ["Name", "Description"] })
    .Build();

// Or per query
var options = new FilterOptions { SearchableProperties = ["Name", "Category.Name"], AllowNestedPaths = true };
var rows = await db.Products.ApplyFilter(filter, options).ToListAsync();
```

Each entry is resolved like a filter field (so a dotted entry needs `AllowNestedPaths`); entries that are rejected,
unknown or not strings are ignored, so one list can serve several entity types; for an entity where none of them
applies, a search term matches no rows. `WithNestedFilterPaths()` after
`WithFilterOptions()` keeps the other settings.
