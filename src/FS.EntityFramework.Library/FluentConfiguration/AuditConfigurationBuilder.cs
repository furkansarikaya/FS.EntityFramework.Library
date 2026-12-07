using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Interceptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Internal implementation of the audit configuration builder
/// </summary>
internal class AuditConfigurationBuilder : IAuditConfigurationBuilder
{
    /// <summary>
    /// Initializes a new instance of the AuditConfigurationBuilder class
    /// </summary>
    /// <param name="builder">The parent FS.EntityFramework builder</param>
    public AuditConfigurationBuilder(IFSEntityFrameworkBuilder builder)
    {
        Builder = builder;
    }

    /// <summary>
    /// Gets the parent FS.EntityFramework builder
    /// </summary>
    public IFSEntityFrameworkBuilder Builder { get; }

    /// <inheritdoc />
    public IFSEntityFrameworkBuilder UsingUserProvider(Func<IServiceProvider, string?> getCurrentUser)
    {
        ArgumentNullException.ThrowIfNull(getCurrentUser);

        RegisterUser(provider => new DelegateAuditUserAccessor(() => getCurrentUser(provider)));
        Builder.Services.AddScoped<AuditInterceptor>(provider => CreateInterceptor(provider, null));

        return Builder;
    }

    /// <inheritdoc />
    [Obsolete(TimeProviderDefaults.AuditTimeFunctionObsoleteMessage)]
    public IFSEntityFrameworkBuilder UsingUserProvider(
        Func<IServiceProvider, string?> getCurrentUser,
        Func<IServiceProvider, DateTime>? getCurrentTime = null)
    {
        ArgumentNullException.ThrowIfNull(getCurrentUser);

        RegisterUser(provider => new DelegateAuditUserAccessor(() => getCurrentUser(provider)));
        Builder.Services.AddScoped<AuditInterceptor>(provider =>
            CreateInterceptor(provider, getCurrentTime != null ? () => getCurrentTime(provider) : null));

        return Builder;
    }

    /// <summary>
    /// Configures the user provider using an interface-based approach
    /// </summary>
    /// <typeparam name="TUserContext">The user context interface implementation</typeparam>
    /// <returns>The parent builder for method chaining</returns>
    public IFSEntityFrameworkBuilder UsingUserContext<TUserContext>()
        where TUserContext : class, IUserContext
    {
        RegisterUser(provider =>
        {
            var userContext = provider.GetRequiredService<TUserContext>();
            return new DelegateAuditUserAccessor(() => userContext.CurrentUser);
        });
        Builder.Services.AddScoped<AuditInterceptor>(provider => CreateInterceptor(provider, null));

        return Builder;
    }

    /// <summary>
    /// Configures the user provider using a static user ID (typically for testing)
    /// </summary>
    /// <param name="userId">The static user ID to use</param>
    /// <returns>The parent builder for method chaining</returns>
    public IFSEntityFrameworkBuilder UsingStaticUser(string userId)
    {
        RegisterUser(_ => new DelegateAuditUserAccessor(() => userId));
        Builder.Services.AddScoped<AuditInterceptor>(provider => CreateInterceptor(provider, null));

        return Builder;
    }

    /// <summary>
    /// Replaces the user source of an earlier <c>Using…()</c> call (the last call wins) and exposes it as
    /// <see cref="IAuditUserAccessor"/> unless the application registered its own, which always wins (registered before:
    /// the forwarding registration is not added; registered after: it is the last registration).
    /// </summary>
    private void RegisterUser(Func<IServiceProvider, DelegateAuditUserAccessor> factory)
    {
        Builder.Services.RemoveAll<DelegateAuditUserAccessor>();
        Builder.Services.AddScoped(factory);
        Builder.Services.TryAddScoped<IAuditUserAccessor>(ForwardToLibraryUser);
    }

    private static readonly Func<IServiceProvider, IAuditUserAccessor> ForwardToLibraryUser =
        static provider => provider.GetRequiredService<DelegateAuditUserAccessor>();

    /// <summary>
    /// The audit interceptor of the scope; the user is read through the scope's <see cref="IAuditUserAccessor"/>
    /// (the one a <c>Using…()</c> method registered, or the application's own registration), or is
    /// <see langword="null"/> when there is none (<c>WithChangeHistory()</c> without a user source).
    /// </summary>
    private static AuditInterceptor CreateInterceptor(IServiceProvider provider, Func<DateTime>? timeFunction)
    {
        var user = provider.GetService<IAuditUserAccessor>();
        return new AuditInterceptor(
            () => user?.CurrentUser,
            timeFunction,
            provider.GetService<FSEntityFrameworkMetrics>(),
            provider.GetService<TimeProvider>());
    }

    /// <inheritdoc />
    [RequiresUnreferencedCode("Change history serializes entity values with System.Text.Json reflection.")]
    [RequiresDynamicCode("Change history serializes entity values with System.Text.Json reflection.")]
    public IAuditConfigurationBuilder WithChangeHistory(Action<AuditTrailOptions>? configure = null)
    {
        var options = new AuditTrailOptions();
        configure?.Invoke(options);
        Builder.Services.RemoveAll<AuditTrailOptions>();
        Builder.Services.AddSingleton(options);
        Builder.Services.TryAddScoped<AuditTrailInterceptor>();
        // Change history alone (no Using…() call) still needs the audit interceptor: soft delete conversion and the
        // deferred cascade timing depend on it. A later Using…() registration replaces it (last registration wins).
        Builder.Services.TryAddScoped<AuditInterceptor>(provider => CreateInterceptor(provider, null));
        return this;
    }
}

internal sealed class DelegateAuditUserAccessor(Func<string?> getCurrentUser) : IAuditUserAccessor
{
    public string? CurrentUser => getCurrentUser();
}
