using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

// The namespace of ITenantConfigurationBuilder, so .WithMultiTenancy().UsingClaim() needs no extra using
namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// ASP.NET Core tenant sources for <see cref="ITenantConfigurationBuilder"/> (<c>WithMultiTenancy()</c>).
/// </summary>
public static class TenantConfigurationBuilderExtensions
{
    /// <summary>
    /// Reads the current tenant from a claim of the current request's user
    /// (<c>HttpContext.User</c>), for example one issued by your identity provider.
    /// </summary>
    /// <param name="builder">The tenant configuration builder.</param>
    /// <param name="claimType">The claim type (defaults to <c>tenant_id</c>).</param>
    /// <returns>The parent builder.</returns>
    /// <remarks>
    /// Registers <see cref="IHttpContextAccessor"/> if needed. Only claims of authenticated identities count. There is
    /// no tenant outside a request, for an unauthenticated user, when the claim is missing or empty, and when the user carries several different values
    /// for it (ambiguous, so none is chosen).
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="claimType"/> is <see langword="null"/>.</exception>
    public static IFSEntityFrameworkBuilder UsingClaim(this ITenantConfigurationBuilder builder, string claimType = "tenant_id")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(claimType);

        builder.Builder.Services.AddHttpContextAccessor();
        return builder.UsingTenantResolver(provider =>
        {
            var user = provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.User;
            if (user == null)
                return null;
            // Only claims of authenticated identities: an unauthenticated identity added to the principal (for example
            // by a permissive handler) must not choose the tenant
            var values = user.Identities.Where(i => i.IsAuthenticated)
                .SelectMany(i => i.FindAll(claimType)).Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.Ordinal).ToList();
            return values.Count == 1 ? values[0] : null;
        });
    }

    /// <summary>
    /// Reads the current tenant from a request header. <b>The header is sent by the client</b>: use this only behind
    /// a gateway or proxy that removes the header from incoming requests and sets it itself after authenticating the
    /// caller; otherwise any client can read and write another tenant's data by sending the header.
    /// </summary>
    /// <param name="builder">The tenant configuration builder.</param>
    /// <param name="headerName">The header name (defaults to <c>X-Tenant</c>).</param>
    /// <returns>The parent builder.</returns>
    /// <remarks>
    /// Registers <see cref="IHttpContextAccessor"/> if needed. There is no tenant outside a request, when the header is
    /// missing or empty, and when it has several values (ambiguous, so none is chosen).
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="headerName"/> is <see langword="null"/>.</exception>
    public static IFSEntityFrameworkBuilder UsingHeader(this ITenantConfigurationBuilder builder, string headerName = "X-Tenant")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(headerName);

        builder.Builder.Services.AddHttpContextAccessor();
        return builder.UsingTenantResolver(provider =>
        {
            var values = provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Headers[headerName];
            return values is { Count: 1 } && !string.IsNullOrWhiteSpace(values.Value[0]) ? values.Value[0] : null;
        });
    }
}
