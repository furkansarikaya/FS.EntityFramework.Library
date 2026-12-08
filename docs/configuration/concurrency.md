# Optimistic concurrency

Two requests load the same order, both change it, both save: without a concurrency token the second save silently
overwrites the first. `WithOptimisticConcurrency()` turns the `Version` of every aggregate root into a concurrency
token that the library maintains for you, and reports conflicts as `ConcurrencyConflictException`.

`Version` is not a concurrency token by default. Map it yourself
(`b.Property(o => o.Version).IsConcurrencyToken()`): it then changes only when your code changes it
(`RaiseDomainEvent` increments it), so changes that raise no event do not advance the token and are not protected
from concurrent updates. Or turn on the library's handling, `WithOptimisticConcurrency()`, which changes the token on
every write. The integration suite verifies both on PostgreSQL and SQL Server.

```csharp
services.AddFSEntityFramework<AppDbContext>()
    .WithOptimisticConcurrency()   // or .WithOptimisticConcurrency(o => o.TranslateConcurrencyExceptions = false)
    .Build();
```

- **Model.** A convention marks the mapped `Version` of every aggregate root as a concurrency token. Explicit
  configuration wins (`IsConcurrencyToken(false)`, `[ConcurrencyCheck]`). The convention runs when the model is built
  from options configured by `Build()`. A compiled model (`dotnet ef dbcontext optimize`) carries the token only if the
  design-time context was created that way too; an `IDesignTimeDbContextFactory` that builds its own options outside
  the container produces a model without it. For compiled models, configure `IsConcurrencyToken()` explicitly.
- **Saves.** Every aggregate root the save writes gets `Version` = the version it was loaded with plus one, and that
  loaded version as the concurrency check: modified, soft-deleted (a soft delete is an update) and deleted roots, and
  unchanged roots whose owned entities (`OwnsOne`/`OwnsMany`) were added, changed or removed. Other related entities
  (children with their own table and key, such as order lines) are entities of their own: changing them does not
  change the root's `Version`. Exactly one per successful save, whatever happened in memory: `RaiseDomainEvent`
  increments not saved yet are replaced, not added. Inserts keep the version they were created with (`1` unless events
  were raised). It runs after soft delete conversion and after domain event handlers (aggregates they change are
  versioned too), in the synchronous and the asynchronous save. `ConcurrencyOptions.IncrementVersionOnModify = false`
  keeps the token and leaves `Version` to your code.
- **Disconnected aggregates.** `AggregateRoot<TKey>` counts the `RaiseDomainEvent`/`IncrementVersion()` increments no
  save accounted for yet, so the loaded version is known also when the aggregate was attached after them
  (`Update`, `Attach`, `Entry(...).State = Modified`, `IRepository.UpdateAsync`): no false conflict. An original
  version the application sets itself (`Entry(order).Property(o => o.Version).OriginalValue = dto.Version`, the client's
  token) is kept. Aggregates that implement `IAggregateRoot` without deriving from `AggregateRoot<TKey>` use the original
  value. Inserts account for the increments raised before them (a constructor that raises an event), so the next
  update of the same instance, in this context or another, is not a false conflict. `ClearDomainEvents()` does not
  forget the increments: dispatch clears the events inside the save, before the versions are set. A save that failed
  and is retried writes the same version again; it does not count attempts. Do not `Reload()` an aggregate or
  overwrite its current values (`CurrentValues.SetValues(...)`) while it has unsaved increments: the count no longer
  matches the values. After a failed save you do not retry as it is, load the aggregate again in a new context.
- **Conflicts.** When a save fails because an aggregate root was changed or deleted since it was loaded,
  `SaveChanges`/`SaveChangesAsync` throw `ConcurrencyConflictException` with `AggregateType`, `Id` and `ErrorCode`
  (`CONCURRENCY_CONFLICT`). It derives from EF Core's `DbUpdateConcurrencyException`, **not** from `DomainException`:
  existing `catch (DbUpdateConcurrencyException)` blocks still catch it, and `Entries` holds every conflicting entry
  (the same entries as EF Core's exception, which is its `InnerException`). Nothing of the save was written (EF Core
  rolls back its transaction, or to its savepoint inside yours). Conflicts without an aggregate root stay a plain
  `DbUpdateConcurrencyException`. `ConcurrencyOptions.TranslateConcurrencyExceptions = false` keeps EF Core's
  exception.
- **Suppressing a conflict.** An interceptor that suppresses the conflict in `ThrowingConcurrencyException` wins over
  the translation when it runs before it: interceptors added in the `AddDbContext` options action and
  `WithInterceptor<T>()` interceptors of any lifetime. Interceptors added in `OnConfiguring` run after the translation
  and cannot suppress a conflict that involves an aggregate root.

To retry with the current database values as the new originals:

```csharp
catch (DbUpdateConcurrencyException conflict) // ConcurrencyConflictException included
{
    foreach (var entry in conflict.Entries)
        entry.OriginalValues.SetValues((await entry.GetDatabaseValuesAsync(ct))!);
    await db.SaveChangesAsync(ct); // writes database version + 1, or conflicts again
}
```

With `SaveChanges(acceptAllChangesOnSuccess: false)`, accept the changes before saving the same entries again, as with
any concurrency token.

## See also

- [Domain modeling](../domain-modeling.md#aggregate-roots): `AggregateRoot<TKey>`, `Version`, `RaiseDomainEvent`
- [Set-based operations](soft-delete.md#set-based-repository-operations) increment `Version` too
- [Database providers](../providers.md): what the integration suite verifies on PostgreSQL and SQL Server
