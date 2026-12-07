using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

// Intentionally the same namespace as IAuditConfigurationBuilder so existing call sites
// (.WithAudit().UsingHttpContext()) compile unchanged once this package is referenced.
namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// ASP.NET Core extensions for <see cref="IAuditConfigurationBuilder"/>.
/// </summary>
public static class AuditConfigurationBuilderExtensions
{
    /// <summary>
    /// Configures the audit user provider to read the current user from the ambient
    /// <see cref="HttpContext"/> of a web application.
    /// </summary>
    /// <param name="builder">The audit configuration builder.</param>
    /// <param name="claimType">The claim type to extract the user identifier from (defaults to <see cref="ClaimTypes.NameIdentifier"/>).</param>
    /// <returns>The parent builder for method chaining.</returns>
    /// <remarks>
    /// Registers <see cref="IHttpContextAccessor"/> if it is not already registered. The user is the value of the first
    /// <paramref name="claimType"/> claim of an authenticated identity of <c>HttpContext.User</c>
    /// (<see cref="System.Security.Claims.ClaimsIdentity.IsAuthenticated"/>, as the tenant source <c>UsingClaim()</c>);
    /// claims of unauthenticated identities are ignored. It is <see langword="null"/> when there is no current request,
    /// no authenticated identity, or the claim is absent.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="claimType"/> is <see langword="null"/>.</exception>
    public static IFSEntityFrameworkBuilder UsingHttpContext(
        this IAuditConfigurationBuilder builder,
        string claimType = ClaimTypes.NameIdentifier)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(claimType);

        builder.Builder.Services.AddHttpContextAccessor();

        return builder.UsingUserProvider(provider =>
        {
            var user = provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.User;
            return user?.Identities.Where(identity => identity.IsAuthenticated)
                .SelectMany(identity => identity.FindAll(claimType)).Select(claim => claim.Value).FirstOrDefault();
        });
    }
}
