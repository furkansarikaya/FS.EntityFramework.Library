using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Interceptors;
using Microsoft.Extensions.DependencyInjection;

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

        Builder.Services.AddScoped<AuditInterceptor>(provider => new AuditInterceptor(
            () => getCurrentUser(provider),
            metrics: provider.GetService<FSEntityFrameworkMetrics>(),
            timeProvider: provider.GetService<TimeProvider>()));

        return Builder;
    }

    /// <inheritdoc />
    [Obsolete(TimeProviderDefaults.AuditTimeFunctionObsoleteMessage)]
    public IFSEntityFrameworkBuilder UsingUserProvider(
        Func<IServiceProvider, string?> getCurrentUser,
        Func<IServiceProvider, DateTime>? getCurrentTime = null)
    {
        ArgumentNullException.ThrowIfNull(getCurrentUser);

        Builder.Services.AddScoped<AuditInterceptor>(provider =>
        {
            Func<DateTime>? timeFunction = getCurrentTime != null ? () => getCurrentTime(provider) : null;
            return new AuditInterceptor(
                () => getCurrentUser(provider),
                timeFunction,
                provider.GetService<FSEntityFrameworkMetrics>(),
                provider.GetService<TimeProvider>());
        });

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
        Builder.Services.AddScoped<AuditInterceptor>(provider =>
        {
            var userContext = provider.GetRequiredService<TUserContext>();
            return new AuditInterceptor(
                () => userContext.CurrentUser,
                metrics: provider.GetService<FSEntityFrameworkMetrics>(),
                timeProvider: provider.GetService<TimeProvider>());
        });

        return Builder;
    }

    /// <summary>
    /// Configures the user provider using a static user ID (typically for testing)
    /// </summary>
    /// <param name="userId">The static user ID to use</param>
    /// <returns>The parent builder for method chaining</returns>
    public IFSEntityFrameworkBuilder UsingStaticUser(string userId)
    {
        Builder.Services.AddScoped<AuditInterceptor>(provider => new AuditInterceptor(
            () => userId,
            metrics: provider.GetService<FSEntityFrameworkMetrics>(),
            timeProvider: provider.GetService<TimeProvider>()));

        return Builder;
    }
}
