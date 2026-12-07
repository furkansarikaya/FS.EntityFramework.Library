# Repositories and unit of work

## Set-based repository operations

`IRepository<TEntity,TKey>` exposes `SoftDeleteWhereAsync`, `RestoreWhereAsync`, `PurgeDeletedAsync`,
`ExecuteDeleteWhereAsync`, `HardDeleteWhereAsync` and `ExecuteUpdateWhereAsync`. They issue one database command and do not load matching
entities. For the soft-delete filter behavior, audit stamps, concurrency-token guidance, and limitations of bypassing
the change tracker, see [Set-based repository operations](soft-delete.md#set-based-repository-operations).

## Unit of work

`AddFSEntityFramework<TContext>()` registers `IUnitOfWork` (scoped) over your context. It hands out repositories that
share that context, saves, and controls transactions.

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
| `ExecuteInTransactionAsync<T>(Func<Task<T>>)` | begin, run, save and commit; roll back and rethrow on failure (the real commit error surfaces) |
| `HasChanges`, `DetachAllEntities()`, `Entry(entity)` | change tracker helpers |

`CommitTransactionAsync()` saves pending changes before committing and rolls back if that fails (also when it is
canceled; the rollback itself is not canceled). Errors swallowed while a unit of work is disposed (a failed rollback)
are logged through `ILogger<UnitOfWork>`; when the rollback after a failed commit fails too, it is logged and the
commit's exception is rethrown. A custom `IUnitOfWork` implementation that does not override the token overloads
inherits default interface members that call the overloads without a token and drop it.

```csharp
var orderId = await uow.ExecuteInTransactionAsync(async () =>
{
    var orders = uow.GetRepository<Order, Guid>();
    var order = await orders.AddAsync(new Order { Number = "A-1" });
    return order.Id;            // the commit saves; on an exception everything is rolled back
});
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
| Read | `GetByIdAsync(id, includes, disableTracking)`, `GetAllAsync(...)`, `FindAsync(predicate, ...)`, `FirstOrDefaultAsync(...)`, `SingleOrDefaultAsync(...)`, `ExistsAsync`, `AnyAsync`, `CountAsync`, `GetWithIncludesAsync`, `GetWithIncludeStringAsync`, `GetAsync(BaseSpecification<T>)`, `GetQueryable(disableTracking = true)` |
| Projection | `GetByIdAsync<TResult>`, `GetAllAsync<TResult>`, `FindAsync<TResult>`, `FirstOrDefaultAsync<TResult>`, `SingleOrDefaultAsync<TResult>`, `GetPagedAsync<TResult>`, `GetPagedWithFilterAsync<TResult>`, `GetAsync<TResult>(spec, selector)` |
| Paging | `GetPagedAsync`, `GetPagedWithFilterAsync`, `GetCursorPagedAsync` — see [Paging](paging.md) |
| Write | `AddAsync`, `UpdateAsync`, `DeleteAsync(entity or id)`, `HardDeleteAsync(entity or id)`, `RestoreAsync(entity or id)` |
| Bulk | `BulkInsertAsync(entities)`, `BulkUpdate(entities)`, `BulkDeleteAsync(predicate)` |
| Save | `SaveChangesAsync()` |

Write methods take `saveChanges = false`: by default they only change the change tracker, and you save once through
the unit of work. Pass `saveChanges: true` to save immediately.

Notes:

- Read methods are untracked by default (`disableTracking: true`), including `FirstOrDefaultAsync` and
  `SingleOrDefaultAsync`; only `GetByIdAsync` is tracked by default. Pass `disableTracking: false` to track.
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
