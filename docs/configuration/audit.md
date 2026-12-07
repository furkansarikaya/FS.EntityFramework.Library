# Audit

The audit interceptor fills audit columns on every save:

| Interface | Columns | Set when |
|---|---|---|
| `ICreationAuditableEntity` | `CreatedAt` (`DateTime`), `CreatedBy` (`string?`) | the entity is `Added` |
| `IModificationAuditableEntity` | `UpdatedAt` (`DateTime?`), `UpdatedBy` (`string?`) | the entity is `Modified` |
| `ISoftDelete` | `IsDeleted`, `DeletedAt`, `DeletedBy` | the entity is `Deleted` (converted to a soft delete, see [Soft delete](soft-delete.md)) |

`BaseAuditableEntity<TKey>` implements the first two. All timestamps are `TimeProvider.GetUtcNow().UtcDateTime`, so
they are always `DateTimeKind.Utc` and come from the `TimeProvider` registered in the container.

## Configure

`WithAudit()` returns a builder; pick exactly one user source, which also ends the audit configuration:

```csharp
using FS.EntityFramework.Library.FluentConfiguration;

services.AddFSEntityFramework<AppDbContext>()
    .WithAudit()
        .UsingHttpContext()                         // web apps (package FS.EntityFramework.Library.AspNetCore)
    .Build();
```

| Method | User comes from |
|---|---|
| `UsingHttpContext(claimType = ClaimTypes.NameIdentifier)` | the claim of `HttpContext.User`; see [ASP.NET Core](../aspnetcore.md) |
| `UsingUserProvider(Func<IServiceProvider, string?>)` | your function, called on every save with the scope's service provider |
| `UsingUserContext<TUserContext>()` | `TUserContext.CurrentUser`; `TUserContext : class, IUserContext` must be registered |
| `UsingStaticUser(string userId)` | a constant (background jobs, seeding, tests) |

`WithAudit()` without one of these registers nothing.

```csharp
// A function
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingUserProvider(sp => sp.GetService<ICurrentUserService>()?.UserId)
    .Build();

// An IUserContext implementation
public sealed class ApplicationUserContext(ICurrentUserService users) : IUserContext
{
    public string? CurrentUser => users.UserId;
}

services.AddScoped<ApplicationUserContext>();
services.AddFSEntityFramework<AppDbContext>()
    .WithAudit().UsingUserContext<ApplicationUserContext>()
    .Build();
```

`IUserContext` is in the `FS.EntityFramework.Library` namespace. The user function and user context are resolved from
the DI scope that resolved the context (see [How `Build()` works](fluent-configuration.md#how-build-works)), so scoped
services are safe to use. Contexts created by `IDbContextFactory<T>` get a short-lived scope per save, so a scoped
user service is a fresh instance there.

## Time

Register a `TimeProvider` to control the audit clock; `TimeProvider.System` is used otherwise:

```csharp
services.AddSingleton<TimeProvider>(myTimeProvider);   // before or after AddFSEntityFramework
```

In tests, register a `FakeTimeProvider` and the audit columns become exact values; see [Testing](../testing.md).

The 10.x time hooks `UsingUserProvider(getCurrentUser, getCurrentTime)` and
`AddGenericUnitOfWorkWithAudit<TContext>(getCurrentUser, getCurrentTime)` still work but are obsolete. When a time
function is passed it wins over the `TimeProvider`.

## Details

- The interceptor writes the values to the CLR properties before EF Core detects changes, so they are part of the same
  `INSERT`/`UPDATE`.
- `UpdatedAt`/`UpdatedBy` are set for every `Modified` entity, including one marked modified by
  `repository.UpdateAsync(entity)` (which marks the whole entity modified).
- Column types depend on the provider: PostgreSQL stores `timestamp with time zone` (microseconds, read back as
  `Kind = Utc`), SQL Server `datetime2` (every tick, read back as `Kind = Unspecified`). See
  [Database providers](../providers.md#dates-and-times).
- With `WithMetrics()` the interceptor counts audited entities in `fs.efcore.audit.entities` (attribute `fs.efcore.entity.state`).
