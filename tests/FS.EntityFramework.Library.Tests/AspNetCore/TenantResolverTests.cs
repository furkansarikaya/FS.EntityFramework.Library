using System.Security.Claims;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Tests.MultiTenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static FS.EntityFramework.Library.Tests.MultiTenancy.TenantHost;

namespace FS.EntityFramework.Library.Tests.AspNetCore;

/// <summary><c>WithMultiTenancy().UsingClaim()</c> / <c>UsingHeader()</c> over the current <see cref="HttpContext"/>.</summary>
public sealed class TenantResolverTests
{
    private static string? TenantOf(TenantHarness<TenantDbContext> host, HttpContext? request)
    {
        var accessor = host.Root.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = request;
        try
        {
            return host.Scope(null).ServiceProvider.GetRequiredService<ITenantProvider>().CurrentTenantId;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static HttpContext WithClaims(params Claim[] claims) =>
        new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };

    private static HttpContext WithHeader(string name, params string[] values)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[name] = values;
        return context;
    }

    [Fact]
    public void UsingClaim_reads_one_unambiguous_claim_of_an_authenticated_user()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy().UsingClaim());

        Assert.Equal(A, TenantOf(host, WithClaims(new Claim("tenant_id", A), new Claim(ClaimTypes.NameIdentifier, "u"))));
        Assert.Equal(A, TenantOf(host, WithClaims(new Claim("tenant_id", A), new Claim("tenant_id", A)))); // same value twice
        Assert.Null(TenantOf(host, WithClaims(new Claim("tenant_id", A), new Claim("tenant_id", B))));      // ambiguous
        Assert.Null(TenantOf(host, WithClaims(new Claim("tenant_id", " "))));
        Assert.Null(TenantOf(host, WithClaims(new Claim(ClaimTypes.NameIdentifier, "u"))));                 // missing
        Assert.Null(TenantOf(host, new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", A)])) })); // not authenticated
        Assert.Null(TenantOf(host, null));                                                                    // outside a request

        // a claim on an unauthenticated identity next to an authenticated one does not count
        var mixed = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u")], "test"));
        mixed.AddIdentity(new ClaimsIdentity([new Claim("tenant_id", B)]));
        Assert.Null(TenantOf(host, new DefaultHttpContext { User = mixed }));
        mixed.AddIdentity(new ClaimsIdentity([new Claim("tenant_id", A)], "second"));
        Assert.Equal(A, TenantOf(host, new DefaultHttpContext { User = mixed }));
    }

    [Fact]
    public async Task UsingClaim_with_a_custom_claim_type_isolates_queries_end_to_end()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy().UsingClaim("org"));
        var accessor = host.Root.GetRequiredService<IHttpContextAccessor>();
        SeedInvoices(host.Context(null));

        accessor.HttpContext = WithClaims(new Claim("org", B), new Claim("tenant_id", A));
        try
        {
            Assert.Equal(["B-1"], await host.Context(null).Invoices.Select(i => i.Number).ToListAsync(Ct));
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    [Fact]
    public void UsingHeader_reads_one_non_empty_header_value()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy().UsingHeader());

        Assert.Equal(A, TenantOf(host, WithHeader("X-Tenant", A)));
        Assert.Equal(A, TenantOf(host, WithHeader("x-tenant", A))); // header names are case-insensitive
        Assert.Null(TenantOf(host, WithHeader("X-Tenant", A, B)));  // ambiguous
        Assert.Null(TenantOf(host, WithHeader("X-Tenant", "")));
        Assert.Null(TenantOf(host, WithHeader("X-Other", A)));
        Assert.Null(TenantOf(host, null));

        using var custom = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy(o => o.RequireTenant = false).UsingHeader("X-Org"));
        Assert.Equal(B, TenantOf(custom, WithHeader("X-Org", B)));
        Assert.Null(TenantOf(custom, WithHeader("X-Tenant", B)));
    }

    [Fact]
    public void Arguments_are_validated()
    {
        var tenancy = new ServiceCollection().AddFSEntityFramework<TenantDbContext>().WithMultiTenancy();

        Assert.Throws<ArgumentNullException>(() => ((ITenantConfigurationBuilder)null!).UsingClaim());
        Assert.Throws<ArgumentNullException>(() => ((ITenantConfigurationBuilder)null!).UsingHeader());
        Assert.Throws<ArgumentNullException>(() => tenancy.UsingClaim(null!));
        Assert.Throws<ArgumentNullException>(() => tenancy.UsingHeader(null!));
        Assert.Same(tenancy.Builder, tenancy.UsingClaim());
        Assert.Contains(tenancy.Builder.Services, d => d.ServiceType == typeof(IHttpContextAccessor));
    }
}
