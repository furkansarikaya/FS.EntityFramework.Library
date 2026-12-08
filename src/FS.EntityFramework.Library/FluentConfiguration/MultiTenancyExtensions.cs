using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Opt-in multi-tenancy: the named tenant query filter <see cref="TenantQueryFilter.Name"/> on every
/// <see cref="ITenantEntity"/>, tenant stamping of added entities and cross-tenant write checks on save.
/// </summary>
public static class MultiTenancyExtensions
{
    /// <summary>
    /// Enables multi-tenancy; choose the tenant source on the returned builder (<c>UsingTenantProvider&lt;T&gt;()</c>,
    /// <c>UsingTenantResolver(...)</c>, or <c>UsingClaim()</c>/<c>UsingHeader()</c> from the ASP.NET Core package).
    /// </summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="configure">Changes the <see cref="TenantOptions"/> defaults.</param>
    /// <returns>The tenant source builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <c>Build()</c> throws when no <see cref="ITenantProvider"/> is registered. <see cref="FSDbContext"/> applies the
    /// query filter itself; other contexts call <c>modelBuilder.ApplyTenantQueryFilters(this)</c> in
    /// <c>OnModelCreating</c>.
    /// </remarks>
    public static ITenantConfigurationBuilder WithMultiTenancy(this IFSEntityFrameworkBuilder builder, Action<TenantOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new TenantOptions();
        configure?.Invoke(options);
        builder.Services.RemoveAll<TenantOptions>();
        builder.Services.AddSingleton(options);
        return new TenantConfigurationBuilder(builder);
    }

    /// <summary>
    /// Enables multi-tenancy with <typeparamref name="TTenantProvider"/> as the scoped tenant source. Same as
    /// <c>WithMultiTenancy(configure).UsingTenantProvider&lt;TTenantProvider&gt;()</c>.
    /// </summary>
    /// <typeparam name="TTenantProvider">The tenant provider type.</typeparam>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="configure">Changes the <see cref="TenantOptions"/> defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IFSEntityFrameworkBuilder WithMultiTenancy<[DynamicallyAccessedMembers(TrimAnnotations.Service)] TTenantProvider>(this IFSEntityFrameworkBuilder builder, Action<TenantOptions>? configure = null)
        where TTenantProvider : class, ITenantProvider =>
        builder.WithMultiTenancy(configure).UsingTenantProvider<TTenantProvider>();

    /// <summary>
    /// Enables multi-tenancy with a resolver called with the services of the context's scope. Same as
    /// <c>WithMultiTenancy(configure).UsingTenantResolver(getCurrentTenant)</c>.
    /// </summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="getCurrentTenant">Returns the current tenant, or <see langword="null"/> when there is none.</param>
    /// <param name="configure">Changes the <see cref="TenantOptions"/> defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="getCurrentTenant"/> is <see langword="null"/>.</exception>
    public static IFSEntityFrameworkBuilder WithMultiTenancy(this IFSEntityFrameworkBuilder builder,
        Func<IServiceProvider, string?> getCurrentTenant, Action<TenantOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(getCurrentTenant);
        return builder.WithMultiTenancy(configure).UsingTenantResolver(getCurrentTenant);
    }

    private sealed class TenantConfigurationBuilder(IFSEntityFrameworkBuilder builder) : ITenantConfigurationBuilder
    {
        public IFSEntityFrameworkBuilder Builder { get; } = builder;

        public IFSEntityFrameworkBuilder UsingTenantProvider<[DynamicallyAccessedMembers(TrimAnnotations.Service)] TTenantProvider>() where TTenantProvider : class, ITenantProvider
        {
            Builder.Services.RemoveAll<ITenantProvider>();
            Builder.Services.AddScoped<ITenantProvider, TTenantProvider>();
            return Builder;
        }

        public IFSEntityFrameworkBuilder UsingTenantResolver(Func<IServiceProvider, string?> getCurrentTenant)
        {
            ArgumentNullException.ThrowIfNull(getCurrentTenant);
            Builder.Services.RemoveAll<ITenantProvider>();
            Builder.Services.AddScoped<ITenantProvider>(sp => new DelegateTenantProvider(sp, getCurrentTenant));
            return Builder;
        }
    }

    /// <summary>Reads the tenant on every access, from the scope it was resolved in.</summary>
    private sealed class DelegateTenantProvider(IServiceProvider services, Func<IServiceProvider, string?> getCurrentTenant) : ITenantProvider
    {
        public string? CurrentTenantId => getCurrentTenant(services);
    }
}
