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

Arguments are validated before any query runs: a page size of 0 or less, a negative index or `from` (`ApplyPaging`:
an index below 1) and an offset (`index * size`) larger than `int.MaxValue` throw `ArgumentOutOfRangeException`
(`ParamName` is the method's parameter name). The same rules apply to `DomainSpecification.ApplyPagingByIndex`,
`BaseSpecification.ApplyPaging(skip, take)` (`skip >= 0`, `take > 0`) and to `FindPagedAsync` with a custom
specification (`Skip >= 0`, `Take > 0`). `Pages` is `ceil(Count / Size)`.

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

`IPaginate<T>`: `Items`, `Index`, `Size`, `Count` (total rows), `Pages`, `From`, `HasPrevious`, `HasNext`. The
implementation is `Paginate<T>`; `Paginate.Empty<T>()` returns an empty page. Cursor results are
`CursorPaginate<T, TCursor>`, which you can also create yourself (`init` properties), for example for a cached page.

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
- The cursor value is sent as a query parameter (one SQL text and plan for every page), and `FirstCursor`/`LastCursor`
  are read by the query itself, so the cursor selector may use a navigation that is not included or a nested lambda
  (`c => c.Products.Count(p => p.IsActive)`).

## Composite keyset paging

`GetKeysetPagedAsync` pages by several keys, each ascending or descending, with an opaque string cursor. The primary
key is appended as the last key (tie-breaker) unless it is already one of the keys, so the order is total even when
the keys repeat.

```csharp
var first = await products.GetKeysetPagedAsync(20, afterCursor: null, beforeCursor: null,
    keys => keys.Descending(p => p.CreatedAt).Ascending(p => p.Name),
    predicate: p => p.IsActive);

var next = await products.GetKeysetPagedAsync(20, first.LastCursor, null,
    keys => keys.Descending(p => p.CreatedAt).Ascending(p => p.Name), p => p.IsActive);

var previous = await products.GetKeysetPagedAsync(20, null, next.FirstCursor,
    keys => keys.Descending(p => p.CreatedAt).Ascending(p => p.Name), p => p.IsActive);
```

The `keys` argument is a `KeysetBuilder<T>`: chain `Ascending(selector)` and `Descending(selector)` in sort order.
The result is an `ICursorPaginate<T, string>` (`HasNext`, `HasPrevious`, `FirstCursor`, `LastCursor`, as above).
Pass the same keys (and filter) on every page.

Overloads:

| Call | Rows |
|---|---|
| `IRepository.GetKeysetPagedAsync(pageSize, after, before, keys, predicate)` | the predicate |
| `IRepository.GetKeysetPagedAsync(BaseSpecification<T>, ...)` | the specification's criteria and includes |
| `IRepository.GetKeysetPagedAsync(ISpecification<T>, ...)`, `IDomainRepository.FindKeysetPagedAsync(spec, ...)` | everything the `DomainSpecification<T>` configures except ordering and paging: criteria, search, includes, tracking, filter bypasses, split query, tag |
| `IRepository.GetKeysetPagedWithFilterAsync(FilterModel, pageSize, after, before)` | the filter model; its `Sorts` are the keys |

The keys define the order and the page, so a specification that orders, groups, pages or sets a limit is rejected
(`ArgumentException`).

Keys:

- Mapped, non-nullable scalar properties of the entity itself: numbers (not `bool`/`char`), `decimal`, `string`,
  `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan` and enums. A key selector must be a direct
  property access (`p => p.Name`).
- Rejected with `ArgumentException` that names the reason: nullable properties (providers sort `NULL` first or last
  differently, so pages would skip or repeat rows), properties with a value converter (the database order is the
  converted value's), shadow properties and unsupported types.
- `GetKeysetPagedWithFilterAsync` follows the dynamic filtering rules for untrusted input: a sort field that is
  unknown, not in `FilterOptions.SortableProperties`, excluded with `ExcludeFromFiltering()`, nested or not a supported
  key is **skipped** (as `ApplyFilter` skips it); more than `MaxSortItems` sorts throws `ArgumentException`, a page size
  above `MaxPageSize` throws `ArgumentOutOfRangeException`. The filters, search term and groups apply as in
  [Filtering](filtering.md).

Cursors:

- A cursor is Base64Url-encoded JSON: a version, the key values of the row and a checksum over the entity type, the
  key names and directions and the values. A cursor that is malformed, longer than 4096 characters, edited, or issued
  for other keys or another entity type throws `ArgumentException` (parameter `afterCursor` or `beforeCursor`).
- **The checksum is not a signature and the cursor is not secret.** It catches accidental edits and cursors reused with
  other keys, but anyone can decode the values and compute a valid checksum for values of their choice. A forged cursor
  only moves the starting point: values are decoded to the property types and bound as query **parameters** (never SQL
  text), and the query keeps your predicate, specification and query filters (soft delete, tenant). Do not put
  information in keys that a client must not see, and do not rely on cursors for authorization; sign or encrypt them in
  your API layer if you need either.
- Values compare as the database compares them: strings follow the column collation and `Guid` keys follow the
  server's `uuid`/`uniqueidentifier` order (see [Database providers](../providers.md#guid-ordering)); a walk follows
  the server's own `ORDER BY` on every provider.

`GetCursorPagedAsync` remains for a single unique cursor of any comparable type, with a typed cursor value.

The keyset methods carry `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]` (expressions and generic calls are built
over the run-time key types), as dynamic filtering does.

## Streaming

`IRepository.StreamAsync(predicate, orderBy)`, `StreamAsync(predicate, selector, orderBy)` (projection),
`StreamAsync(BaseSpecification<T>)`, `StreamAsync(ISpecification<T>)` and `IDomainRepository.StreamAsync(spec)` return
an `IAsyncEnumerable<T>` that reads rows as they are consumed (`AsAsyncEnumerable()`), instead of a list:

```csharp
await foreach (var product in products.StreamAsync(p => p.IsActive, q => q.OrderBy(p => p.Id), cancellationToken))
    await writer.WriteAsync(product);
```

- Nothing runs until the enumeration starts; each enumeration runs the query again.
- `StreamAsync(predicate, ...)` does not track; the specification overloads track as the specification says.
- The token passed to `StreamAsync` and the one passed to `WithCancellation` both cancel the enumeration.
- The `stream` operation ([metrics](metrics.md), tracing) is measured from the first `MoveNextAsync` until the
  enumeration ends: completed, abandoned (`break`), canceled or failed (with `error.type`). Time spent by your loop body
  between rows is included.
- The connection stays in use until the enumeration ends: do not run other queries on the same context inside the loop.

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
