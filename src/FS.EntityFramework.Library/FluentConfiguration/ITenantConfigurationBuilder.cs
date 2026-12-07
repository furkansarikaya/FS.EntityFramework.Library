using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Infrastructure;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Chooses where <c>WithMultiTenancy()</c> reads the current tenant from. The ASP.NET Core package adds
/// <c>UsingClaim()</c> and <c>UsingHeader()</c>.
/// </summary>
public interface ITenantConfigurationBuilder
{
    /// <summary>The parent builder.</summary>
    IFSEntityFrameworkBuilder Builder { get; }

    /// <summary>
    /// Reads the current tenant from <typeparamref name="TTenantProvider"/>, registered as a scoped
    /// <see cref="ITenantProvider"/> (replacing an earlier registration).
    /// </summary>
    /// <typeparam name="TTenantProvider">The tenant provider type.</typeparam>
    /// <returns>The parent builder.</returns>
    IFSEntityFrameworkBuilder UsingTenantProvider<[DynamicallyAccessedMembers(TrimAnnotations.Service)] TTenantProvider>() where TTenantProvider : class, ITenantProvider;

    /// <summary>
    /// Reads the current tenant with <paramref name="getCurrentTenant"/>, called with the services of the scope that
    /// resolved the context, every time the tenant is needed (each query on a tenant entity, each save).
    /// </summary>
    /// <param name="getCurrentTenant">Returns the current tenant, or <see langword="null"/> when there is none.</param>
    /// <returns>The parent builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="getCurrentTenant"/> is <see langword="null"/>.</exception>
    IFSEntityFrameworkBuilder UsingTenantResolver(Func<IServiceProvider, string?> getCurrentTenant);
}
