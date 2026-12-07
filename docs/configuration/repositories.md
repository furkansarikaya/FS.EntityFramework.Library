# Repositories and unit of work

`IUnitOfWork` hands out repositories that share one context and saves them together. Every repository method is
asynchronous, takes a `CancellationToken` and does not save unless you ask it to.

## Unit of work

`AddFSEntityFramework<TContext>()` registers `IUnitOfWork` (scoped) over your context, and `IUnitOfWork<TContext>`
(the same instance). It hands out repositories that share that context, saves, and controls transactions. With several
contexts, `IUnitOfWork` is the first configured context's; inject `IUnitOfWork<TContext>` for the others (see
[multiple contexts](fluent-configuration.md#multiple-contexts)).

```csharp
using FS.EntityFramework.Library.UnitOfWorks;

public sealed class ProductService(IUnitOfWork uow)
{
    public async Task<int> CreateAsync(string name, decimal price, CancellationToken ct)
    {
        var products = uow.GetRepository<Product, int>();
        var product = await products.AddAsync(new Product { Name = name, Price = price }, cancellationToken: ct);
        await uow.SaveChangesAsync(ct);
        return product.Id;
    }
}
```

| Member | Purpose |
|---|---|
| `GetRepository<TEntity, TKey>()` | the registered `IRepository<TEntity, TKey>`, or a generic `BaseRepository<TEntity, TKey>`; cached per unit of work |
| `GetRepository<TRepository>()` | a custom repository registered in DI; throws `InvalidOperationException` when not registered |
| `SaveChangesAsync()` / `SaveChangesAsync(ct)` | saves the context (interceptors run here) |
| `BeginTransactionAsync(ct)`, `CommitTransactionAsync(ct)`, `RollbackTransactionAsync(ct)` (also without a token) | explicit transaction; the token is passed to EF Core |
| `ExecuteInTransactionAsync(Func<CancellationToken, Task>, ct)`, `ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>>, ct)` | begin, run, save and commit, passing `ct` to the operation, the begin and the commit; roll back and rethrow on failure (the real commit error surfaces; the rollback is not canceled) |
| `HasChanges`, `DetachAllEntities()`, `Entry(entity)` | change tracker helpers |

`ExecuteInTransactionAsync` runs through the context's execution strategy, so it works with a retrying strategy
(`EnableRetryOnFailure()`). On a transient failure such a strategy rolls back and runs the whole operation again, after
`ChangeTracker.Clear()`: load or create the entities the operation changes inside it and do not rely on entities
tracked before the call (they are Detached after a retry). With a retrying strategy the call throws
`InvalidOperationException` before anything runs when the context has pending changes: save or discard them first.
When the connection fails during the commit, the strategy cannot tell whether the commit succeeded and runs the
operation again, so it must be idempotent (EF Core's `verifySucceeded` is not available here). With the default strategy
it runs once, nothing is cleared and pending changes made before the call are saved by the commit. A nested call throws
`InvalidOperationException` and leaves the outer transaction alone. `ExecuteInTransactionAsync(Func<Task<T>>)` (no
token, `T : IEquatable<T>`) is obsolete. `CommitTransactionAsync()` saves pending changes before committing and rolls back if that fails (also when it is
canceled; the rollback itself is not canceled). Errors swallowed while a unit of work is disposed (a failed rollback)
are logged through `ILogger<UnitOfWork>`; when the rollback after a failed commit fails too, it is logged and the
commit's exception is rethrown. A custom `IUnitOfWork` implementation that does not override the token overloads
inherits default interface members that call the overloads without a token and drop it.

```csharp
var orderId = await uow.ExecuteInTransactionAsync(async ct =>
{
    var orders = uow.GetRepository<Order, Guid>();
    var order = await orders.AddAsync(new Order { Number = "A-1" }, cancellationToken: ct);
    return order.Id;            // the commit saves; on an exception everything is rolled back
}, cancellationToken);
```

### Ownership and disposal

The context belongs to whoever created it — normally the DI scope (or the pool). `UnitOfWork.Dispose()` does **not**
dispose the context. It rolls back and disposes a transaction begun through it that is still open (counted as a
`rollback` in `fs.efcore.unit_of_work.transactions`) and disposes only repositories it created itself; repositories resolved from
DI are left to the container. After `Dispose()`, repository access through the unit of work throws
`ObjectDisposedException`. If you construct `new UnitOfWork(context, serviceProvider)` yourself, dispose the context
yourself.

## Repository API

`IRepository<TEntity, TKey>` (`FS.EntityFramework.Library.Interfaces`), for any `TEntity : BaseEntity<TKey>`:

| Area | Methods |
|---|---|
| Read | `GetByIdAsync(id, includes, disableTracking)`, `GetAllAsync(...)`, `FindAsync(predicate, ...)`, `FirstOrDefaultAsync(...)`, `SingleOrDefaultAsync(...)`, `ExistsAsync`, `AnyAsync`, `CountAsync`, `GetWithIncludesAsync`, `GetWithIncludeStringAsync`, `GetAsync(BaseSpecification<T>)`, `GetAsync(ISpecification<T>)`, `GetByIdsAsync(ids)`, `MaxByAsync(selector)`, `MinByAsync(selector)`, `GetQueryable(disableTracking = true)` |
| Projection | `GetByIdAsync<TResult>`, `GetAllAsync<TResult>`, `FindAsync<TResult>`, `FirstOrDefaultAsync<TResult>`, `SingleOrDefaultAsync<TResult>`, `GetPagedAsync<TResult>`, `GetPagedWithFilterAsync<TResult>`, `GetAsync<TResult>(spec, selector)` |
| Paging | `GetPagedAsync`, `GetPagedWithFilterAsync`, `GetCursorPagedAsync`, `GetKeysetPagedAsync`, `GetKeysetPagedWithFilterAsync` — see [Paging](paging.md) |
| Streaming | `StreamAsync(predicate, orderBy)`, `StreamAsync(predicate, selector, orderBy)`, `StreamAsync(spec)` — see [Paging](paging.md#streaming) |
| Write | `AddAsync`, `UpdateAsync`, `DeleteAsync(entity or id)`, `HardDeleteAsync(entity or id)`, `RestoreAsync(entity or id)` |
| Bulk | `BulkInsertAsync(entities)`, `BulkUpdateAsync(entities)`, `BulkDeleteAsync(predicate)` (`BulkUpdate` is obsolete) |
| Set-based | `SoftDeleteWhereAsync`, `RestoreWhereAsync`, `PurgeDeletedAsync`, `ExecuteDeleteWhereAsync`, `HardDeleteWhereAsync`, `ExecuteUpdateWhereAsync`: one SQL command each, no change tracker — see [Set-based operations](#set-based-operations) |
| Save | `SaveChangesAsync()` |

Write methods take `saveChanges = false`: by default they only change the change tracker, and you save once through
the unit of work. Pass `saveChanges: true` to save immediately.

Notes:

- Read methods are untracked by default (`disableTracking: true`), including `FirstOrDefaultAsync` and
  `SingleOrDefaultAsync`; only `GetByIdAsync` is tracked by default. Pass `disableTracking: false` to track.
- `GetByIdAsync` always queries, with the query filters (tenant, soft delete, yours); it never uses `DbSet.Find`,
  which would return an entity the context already tracks without the filters. A tracked result is the instance the
  context already tracks (identity resolution).
- `FindAsync` returns `IReadOnlyList<TEntity>` (`IReadOnlyList<TResult>` for projections).
- `UpdateAsync(entity)` marks the whole entity `Modified` (every column is written).
- `DeleteAsync` on an `ISoftDelete` entity is a soft delete when `WithSoftDelete()` or `WithAudit()` is configured; see
  [Soft delete](soft-delete.md). `BulkDeleteAsync` loads the matching rows and deletes them through the change tracker
  (soft for `ISoftDelete`), it is not an `ExecuteDelete`.
- `SingleOrDefaultAsync` throws when more than one row matches.

## Custom repositories

```csharp
public interface IProductRepository : IRepository<Product, int>
{
    Task<IReadOnlyList<Product>> GetBestSellersAsync(int count, CancellationToken ct = default);
}

public sealed class ProductRepository(AppDbContext context, TimeProvider time)
    : BaseRepository<Product, int>(context, timeProvider: time), IProductRepository
{
    public async Task<IReadOnlyList<Product>> GetBestSellersAsync(int count, CancellationToken ct = default) =>
        await GetQueryable().OrderByDescending(p => p.SoldCount).Take(count).ToListAsync(ct);
}

services.AddFSEntityFramework<AppDbContext>()
    .WithCustomRepository<Product, int, ProductRepository>()   // IRepository<Product, int> → ProductRepository
    .Build();
services.AddScoped<IProductRepository, ProductRepository>();

// uow.GetRepository<Product, int>() now returns ProductRepository;
// uow.GetRepository<IProductRepository>() returns the registered IProductRepository
```

`WithRepositoriesFromAssembly(assembly)` and `WithRepositories(assembly, filter)` register every class implementing
`IRepository<,>` in an assembly.

For aggregate roots and specifications, see [Domain modeling](../domain-modeling.md#domain-repositories).

## Set-based operations

`SoftDeleteWhereAsync`, `RestoreWhereAsync`, `PurgeDeletedAsync`, `ExecuteDeleteWhereAsync`, `HardDeleteWhereAsync` and
`ExecuteUpdateWhereAsync` issue one database command (`ExecuteUpdate`/`ExecuteDelete`) and do not load the matching
entities:

```csharp
var products = uow.GetRepository<Product, int>();
await products.SoftDeleteWhereAsync(p => p.Discontinued, ct);                         // UPDATE … SET IsDeleted = 1
await products.ExecuteUpdateWhereAsync(p => p.CategoryId == 7,
    s => s.SetProperty(p => p.Price, p => p.Price * 1.1m), cancellationToken: ct);
```

They bypass the change tracker and the save interceptors (no domain events, change history or tenant write checks);
query filters still apply. Audit stamps, `Version` increments and the other rules are in
[Set-based repository operations](soft-delete.md#set-based-repository-operations).

## Queryable helpers

The extension methods on `IQueryable<T>` (namespaces `FS.EntityFramework.Library.Extensions` and
`FS.EntityFramework.Library.Paging`) are what the repositories use; they work on any query:

| Method | Does |
|---|---|
| `ApplyFilter(filter, options)`, `ApplySort(filter, options)` | a `FilterModel`'s filters and sorts ([Filtering](filtering.md)) |
| `ApplySpecification(predicate)` | `Where` when the predicate is not `null` |
| `ApplyInclude(includes)`, `ApplyInclude(includeString)` | `Include` for each expression, or a dotted include string |
| `ApplyOrder(orderBy)` | `orderBy(query)` when not `null` |
| `ApplyPaging(pageIndex, pageSize)` | `Skip`/`Take` with a **one-based** page index ([Paging](paging.md#index-bases)) |
| `ToPaginateAsync(index, size, from = 0)`, `ToPaginate(...)` | an `IPaginate<T>` page with total count |

## Batch reads

- `GetByIdsAsync(ids)` reads the entities with the given keys in one query (`WHERE Id IN (...)`, the keys bound as
  parameters, never SQL text; how they are bound is EF Core's and the provider's choice), untracked by default, in no
  particular order; missing keys are left out.
- `MaxByAsync(selector, predicate)` / `MinByAsync(selector, predicate)` return the entity with the greatest/smallest
  selector value (one row), or `null` when nothing matches. Rows whose selector value is `null` are skipped, as by
  LINQ's `MaxBy`/`MinBy` (providers sort NULL first or last differently).
- `GetAsync(ISpecification<T>)` runs a `DomainSpecification<T>` with everything it configures (criteria, search,
  includes, ordering, paging, tracking, filter bypasses), exactly as `IDomainRepository.FindAsync` does.
