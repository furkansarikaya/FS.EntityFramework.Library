# Paging

## Index bases

Most paging APIs are **zero-based**; one is one-based. Check this first when a page is off by one.

| API | First page |
|---|---|
| `IRepository.GetPagedAsync(pageIndex, …)` and its projection overload | `0` |
| `IRepository.GetPagedWithFilterAsync(filter, pageIndex, …)` and its projection overload | `0` |
| `IQueryable.ToPaginate(index, size, from = 0)` / `ToPaginateAsync` | `from` (default `0`) |
| `DomainSpecification.ApplyPagingByIndex(pageIndex, pageSize)` | `0` |
| `QueryableExtensions.ApplyPaging(pageIndex, pageSize)` | **`1`** |

APIs that receive one-based page numbers from clients should pass `page - 1` to the zero-based methods.

## Offset paging

```csharp
using FS.EntityFramework.Library.Paging;

var products = uow.GetRepository<Product, int>();

IPaginate<Product> page = await products.GetPagedAsync(
    pageIndex: 0,
    pageSize: 20,
    predicate: p => p.IsActive,
    orderBy: q => q.OrderBy(p => p.Name).ThenBy(p => p.Id),   // a total order: pages never overlap
    includes: [p => p.Category]);

// Projection
IPaginate<ProductListItem> dtos = await products.GetPagedAsync(
    selector: p => new ProductListItem(p.Id, p.Name, p.Category.Name),
    pageIndex: 0,
    pageSize: 20,
    orderBy: q => q.OrderBy(p => p.Name));
```

`IPaginate<T>`: `Items`, `Index`, `Size`, `Count` (total rows), `Pages`, `From`, `HasPrevious`, `HasNext`.

Always order by a unique key last (`ThenBy(p => p.Id)`): with ties, the database may return the tied rows in a
different order per query, and pages overlap or skip rows. Paged queries are untracked by default
(`disableTracking: true`); pass `false` to track the results.

`GetPagedWithFilterAsync(filter, pageIndex, pageSize, orderBy, includes, …)` applies a [`FilterModel`](filtering.md)
first; without an explicit `orderBy` it sorts by `filter.Sorts`.

Any `IQueryable<T>` can be paged with `ToPaginateAsync`:

```csharp
var page = await db.Products.Where(p => p.IsActive).OrderBy(p => p.Id).ToPaginateAsync(index: 0, size: 20);
```

## Cursor paging

Cursor (keyset) paging seeks from the last seen key instead of counting skipped rows, so it stays fast on large tables
and does not shift when rows are inserted.

```csharp
// First page: null means "no cursor" (value-type cursors use the TCursor? overload, here int?)
var first = await products.GetCursorPagedAsync<int>(
    pageSize: 20,
    afterCursor: null,
    beforeCursor: null,
    cursorSelector: p => p.Id,
    predicate: p => p.IsActive);

// Next page
var next = await products.GetCursorPagedAsync<int>(20, afterCursor: first.LastCursor, beforeCursor: null, p => p.Id);

// Previous page (the items right before the cursor)
var previous = await products.GetCursorPagedAsync<int>(20, afterCursor: null, beforeCursor: next.FirstCursor, p => p.Id);

// Descending: the same calls with an order; the first page starts at the greatest key
var newest = await products.GetCursorPagedAsync<int>(20, null, null, p => p.Id,
    orderBy: q => q.OrderByDescending(p => p.Id));
```

`ICursorPaginate<T, TCursor>`: `Items`, `Size`, `Count` (items on this page), `FirstCursor`, `LastCursor`,
`HasNext`, `HasPrevious`.

Rules:

- The cursor must be unique and is usually the key (`p => p.Id`); `TCursor : IComparable<TCursor>`. String cursors are
  supported and follow the database collation.
- `null` is "no cursor": the first page, with `HasPrevious = false`. `afterCursor` wins when both are set; backward
  paging is used when only `beforeCursor` is set. Value-type cursors (`int`, `long`, `Guid`, `DateTime`) get `null`
  through the overloads that take `TCursor?` (`where TCursor : struct`); pass `int?` values or `null`.
- The older overload with non-nullable value-type cursors (`afterCursor: 0`) treats every `afterCursor` as a cursor,
  the default included: `0` means "after 0", so `HasPrevious` is `true` on the first page and a descending first page
  is empty. There, a default `beforeCursor` is ignored, and backward paging needs a default `afterCursor`.
- Ordering: the default is ascending by the cursor. With `orderBy: q => q.OrderByDescending(p => p.Id)` (optionally
  followed by `ThenBy`), `after` means "smaller key" and `before` means "greater key".
- A projection overload exists: `GetCursorPagedAsync<TResult, TCursor>(selector, pageSize, after, before, cursorSelector, …)`.

## Specification paging

```csharp
public sealed class OrdersPage : DomainSpecification<Order>
{
    public OrdersPage(int pageIndex, int pageSize)
    {
        AddOrderByDescending(o => o.PlacedAt);
        AddOrderBy(o => o.Id);
        ApplyPagingByIndex(pageIndex, pageSize);     // zero-based
    }

    public override bool IsSatisfiedBy(Order candidate) => true;
    public override Expression<Func<Order, bool>> ToExpression() => o => true;
}

// orders: IDomainRepository<Order, Guid>
IPaginate<Order> page = await orders.FindPagedAsync(new OrdersPage(0, 20));
```

See [Specifications](specifications.md).
