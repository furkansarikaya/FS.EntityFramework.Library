# Specifications

A specification names a query: its criteria, includes, ordering, paging, tracking and filter settings. The library has
two kinds:

| Type | Used by | Capabilities |
|---|---|---|
| `DomainSpecification<T>` (`FS.EntityFramework.Library.Domain`) | `IDomainRepository<TAggregate, TKey>` | everything below, composition with `And`/`Or`/`Not`, in-memory `IsSatisfiedBy` |
| `BaseSpecification<T>` (`FS.EntityFramework.Library.Specifications`) | `IRepository<TEntity, TKey>.GetAsync(spec)` | criteria, includes, one sort key, paging, group by |

## `DomainSpecification<T>`

Implement `ToExpression()` (the query predicate) and `IsSatisfiedBy` (the same rule in memory), and configure the rest
in the constructor:

```csharp
using System.Linq.Expressions;
using FS.EntityFramework.Library.Domain;

public sealed class OpenOrdersOfCustomer : DomainSpecification<Order>
{
    private readonly Guid _customerId;

    public OpenOrdersOfCustomer(Guid customerId, decimal? minTotal = null, string? search = null)
    {
        _customerId = customerId;

        AddCriteriaIf(minTotal.HasValue, o => o.Total >= minTotal!.Value);
        if (!string.IsNullOrWhiteSpace(search))
            ApplySearch(search, o => o.Number, o => o.Note);

        Include(o => o.Customer);
        IncludeCollection(o => o.Lines.Where(l => l.Quantity > 0))   // filtered include
            .ThenInclude(l => l.Product);

        AddOrderByDescending(o => o.PlacedAt);
        AddOrderBy(o => o.Id);                                       // ThenBy
        ApplyPagingByIndex(pageIndex: 0, pageSize: 50);              // zero-based
        TagWith("open orders of customer");
    }

    public override bool IsSatisfiedBy(Order candidate) => candidate.CustomerId == _customerId && !candidate.IsClosed;

    public override Expression<Func<Order, bool>> ToExpression() => o => o.CustomerId == _customerId && !o.IsClosed;
}

var orders = serviceProvider.GetRequiredService<IDomainRepository<Order, Guid>>();
var page = await orders.FindPagedAsync(new OpenOrdersOfCustomer(customerId));
```

### Methods

| Area | Methods |
|---|---|
| Criteria | `AddCriteria(predicate)`, `AddCriteriaIf(condition, predicate)`, `ClearCriteria()` — ANDed with `ToExpression()` |
| Includes | `AddInclude(expr)`, `AddInclude(string)`, `AddIncludes(params …)`, `Include(expr).ThenInclude(…)`, `IncludeCollection(expr).ThenInclude(…)` / `.ThenIncludeCollection(…)` (both return an `IIncludeBuilder<T, TProperty>`; the recorded chains are `IncludeExpressionInfo`s), `ClearIncludes()` |
| Ordering | `AddOrderBy(expr)`, `AddOrderByDescending(expr)` (the first is `OrderBy`, the rest `ThenBy`), `ClearOrdering()` |
| Paging | `ApplyPagingByIndex(pageIndex, pageSize)` (zero-based), `ApplyPagingBySkipAndTake(skip, take)`, `ApplyLimit(count)` |
| Search | `ApplySearch(term, params properties)`: case-insensitive `Contains` on the given properties (value types are converted to text; lowercasing is culture-invariant) |
| Projection | `ApplySelector<TResult>(selector)`, executed by `FindWithSelectorAsync<TResult>` |
| Tracking | `AsNoTracking()` (default), `AsTracking()` / `EnableTracking()`, `AsNoTrackingWithIdentityResolution()` |
| Query filters | `ApplyIgnoreSoftDeleteFilter()`, `ApplyIgnoreQueryFilters()` (see below) |
| Other | `EnableSplitQuery()`, `ApplyDistinct()`, `ApplyGroupBy(expr)`, `TagWith(tag)` |

### Query filters

| Method | Effect |
|---|---|
| `ApplyIgnoreSoftDeleteFilter()` | ignores only the soft delete filter `"FS.SoftDelete"`; tenant and other named filters stay active |
| `ApplyIgnoreQueryFilters()` | ignores **every** query filter (all tenants, deleted rows) |

Prefer `ApplyIgnoreSoftDeleteFilter()` to show deleted rows; `ApplyIgnoreQueryFilters()` crosses tenant boundaries.
Custom `ISpecification<T>` implementations get `IgnoreSoftDeleteFilter => false` from a default interface member.

### Split queries

`EnableSplitQuery()` makes EF Core load collection includes with one SQL command each instead of one joined query (no
cartesian explosion). The commands are separate reads: with EF Core 11, if the data changes between them, EF Core
can throw `DbQueryConcurrencyException`; the library does not catch it. Use it for read models where that is acceptable,
or inside a transaction with a suitable isolation level.

### Grouping

`ApplyGroupBy(o => o.CustomerId)` orders the result by the group key first, then by the specification's ordering, so
rows of a group are adjacent. It does not return `IGrouping`s.

### Composition

```csharp
ISpecification<Order> bigOpen     = new OpenOrdersOfCustomer(customerId).And(new OrdersAbove(1000m));
ISpecification<Order> openOrFlagged = new FlaggedOrders().Or(new OpenOrdersOfCustomer(customerId));
ISpecification<Order> notFlagged  = new FlaggedOrders().Not();
```

`And`, `Or` and `Not` are defined on `DomainSpecification<T>` and return `ISpecification<T>` (which has no `And`/`Or`
itself, so the left operand of each call is a `DomainSpecification<T>`). The combined predicate
includes each operand's `ToExpression()` **and** its `AddCriteria` conditions. Settings combine as follows:
`IgnoreQueryFilters`, `IgnoreSoftDeleteFilter`, `AsSplitQuery` and identity resolution are on when any operand sets
them; the result is tracked when any operand is tracked; includes are the union in operand order; `Not` keeps its
operand's settings. Ordering, paging, limit, selector, distinct, grouping, search and tag are **not** carried: put them
on a specification you execute directly.

## Executing specifications

`IDomainRepository<TAggregate, TKey>`:

| Method | Returns |
|---|---|
| `FindAsync(spec)` | `IReadOnlyList<TAggregate>` |
| `FindAsync(spec, selector)`, `FindWithSelectorAsync<TResult>(spec)` | projections |
| `FirstOrDefaultAsync(spec)`, `FirstOrDefaultAsync(spec, selector)`, `SingleOrDefaultAsync(spec)` | one item or `null` |
| `AnyAsync(spec)`, `CountAsync(spec)` | `bool`, `int` |
| `FindPagedAsync(spec)`, `FindPagedAsync(spec, selector)` | `IPaginate<T>` (needs `ApplyPagingByIndex`/`ApplyPagingBySkipAndTake`) |

All of them honor the specification's filter settings. See [Domain modeling](../domain-modeling.md#domain-repositories)
for registering domain repositories.

## `BaseSpecification<T>`

The simpler specification for the generic repository:

```csharp
using FS.EntityFramework.Library.Specifications;

public sealed class CheapProducts : BaseSpecification<Product>
{
    public CheapProducts(decimal max)
    {
        AddCriteria(p => p.Price <= max);
        AddInclude(p => p.Category);
        ApplyOrderBy(p => p.Price);
        ApplyPaging(skip: 0, take: 20);
    }
}

var cheap = await uow.GetRepository<Product, int>().GetAsync(new CheapProducts(10m));
```

`AddCriteria` sets the single criteria (a second call replaces it). A `BaseSpecification<T>` has one sort key: the last of `ApplyOrderBy`/`ApplyOrderByDescending` wins. Use
`DomainSpecification<T>` for several keys.
