using System.Security.Claims;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.AspNetCore;

public sealed class UsingHttpContextTests
{
    private static async Task<string?> SaveAs(TestHarness host, ClaimsPrincipal? user)
    {
        var accessor = host.Root.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = user == null ? null : new DefaultHttpContext { User = user };
        try
        {
            var db = host.FreshContext();
            var product = new Product { Name = "x" };
            db.Products.Add(product);
            await db.SaveChangesAsync(Ct);
            return product.CreatedBy;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public async Task Current_request_user_is_read_from_the_name_identifier_claim()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingHttpContext());

        Assert.Equal("user-42", await SaveAs(host, Principal(new Claim(ClaimTypes.NameIdentifier, "user-42"), new Claim(ClaimTypes.Email, "a@b.c"))));
        Assert.Null(await SaveAs(host, Principal(new Claim(ClaimTypes.Email, "a@b.c")))); // claim missing
        Assert.Null(await SaveAs(host, new ClaimsPrincipal()));                             // anonymous request
        Assert.Null(await SaveAs(host, null));                                              // outside a request
    }

    [Fact]
    public async Task A_custom_claim_type_can_be_used()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingHttpContext("sub"));

        Assert.Equal("subject-1", await SaveAs(host, Principal(new Claim("sub", "subject-1"), new Claim(ClaimTypes.NameIdentifier, "other"))));
        Assert.Equal(1, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public void Arguments_are_validated()
    {
        var audit = new ServiceCollection().AddFSEntityFramework<TestDbContext>().WithAudit();

        Assert.Throws<ArgumentNullException>(() => ((IAuditConfigurationBuilder)null!).UsingHttpContext());
        Assert.Throws<ArgumentNullException>(() => audit.UsingHttpContext(null!));
        Assert.Same(audit.Builder, audit.UsingHttpContext());
        Assert.Contains(audit.Builder.Services, d => d.ServiceType == typeof(IHttpContextAccessor));
    }
}
