# ASP.NET Core

The core package has no ASP.NET Core dependency, so it can be used in workers, console apps and class libraries.
HTTP-specific features live in **`FS.EntityFramework.Library.AspNetCore`**, which references ASP.NET Core through the
shared framework (`<FrameworkReference Include="Microsoft.AspNetCore.App" />`) and adds no NuGet dependencies besides
the core package.

```bash
dotnet add package FS.EntityFramework.Library.AspNetCore
```

## `UsingHttpContext()`

Takes the audit user from a claim of the current request's `HttpContext.User`:

```csharp
using FS.EntityFramework.Library.FluentConfiguration;   // the extension is in the same namespace as WithAudit()

builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlServer(cs));
builder.Services.AddFSEntityFramework<AppDbContext>()
    .WithAudit()
        .UsingHttpContext()                         // ClaimTypes.NameIdentifier
        // .UsingHttpContext(ClaimTypes.Email)
        // .UsingHttpContext("sub")                 // JWT without claim type mapping
    .Build();
```

- It registers `IHttpContextAccessor` (`AddHttpContextAccessor()`) and reads the claim from the authenticated identities
  of `HttpContext.User` only (`ClaimsIdentity.IsAuthenticated`, as the tenant source `UsingClaim()`): a claim on an
  identity without an authentication type is ignored.
- Outside a request (background services, startup seeding) or for an anonymous user the value is `null`, so
  `CreatedBy`/`UpdatedBy`/`DeletedBy` stay `null`. Use `UsingUserProvider` with a fallback if you need one:

```csharp
.WithAudit().UsingUserProvider(sp =>
    sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
    ?? "system")
```

(call `builder.Services.AddHttpContextAccessor()` yourself in that case).

## Tenant from the request: `UsingClaim()` / `UsingHeader()`

Sources for [multi-tenancy](configuration/multi-tenancy.md):

```csharp
builder.Services.AddFSEntityFramework<AppDbContext>()
    .WithMultiTenancy().UsingClaim("tenant_id")     // a claim of the authenticated user
    .Build();
```

`UsingHeader("X-Tenant")` reads a request header instead. **The client sends that header**: use it only behind a gateway
that removes it from incoming requests and sets it after authenticating the caller, otherwise any caller can choose any
tenant. Several different values (claims or header values) count as no tenant. See
[multi-tenancy](configuration/multi-tenancy.md#aspnet-core).

## Upgrading from 10.x

In 10.x `UsingHttpContext()` was part of the core package, which referenced `Microsoft.AspNetCore.Http` and
`Microsoft.AspNetCore.Http.Abstractions` 2.3.9 (and through them the vulnerable `Microsoft.AspNetCore.WebUtilities`
2.3.0). In 11.0 add this package; the call site is unchanged. See the [upgrade guide](migration/upgrading.md#3-web-apps-add-the-aspnetcore-package-for-usinghttpcontext).
