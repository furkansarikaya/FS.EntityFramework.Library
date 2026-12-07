using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library;

/// <summary>
/// Extension methods for configuring dependency injection for the Entity Framework library
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Adds the generic Unit of Work pattern implementation to the service collection
    /// </summary>
    /// <typeparam name="TContext">The DbContext type</typeparam>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    /// <remarks>Also registers <see cref="TimeProvider.System"/> as <see cref="TimeProvider"/> unless one is already registered.</remarks>
    public static IServiceCollection AddGenericUnitOfWork<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        services.TryAddSystemTimeProvider();
        services.AddScoped<IUnitOfWork, UnitOfWork>(provider =>
        {
            var context = provider.GetRequiredService<TContext>();
            return new UnitOfWork(context, provider);
        });

        return services;
    }

    /// <summary>
    /// Adds generic Unit of Work with audit interceptor using delegate.
    /// Audit timestamps come from the registered <see cref="TimeProvider"/> and are always UTC.
    /// </summary>
    /// <param name="services">Service collection</param>
    /// <param name="getCurrentUser">Function to get current user identifier</param>
    /// <remarks>Also registers <see cref="TimeProvider.System"/> as <see cref="TimeProvider"/> unless one is already registered.</remarks>
    public static IServiceCollection AddGenericUnitOfWorkWithAudit<TContext>(
        this IServiceCollection services,
        Func<IServiceProvider, string?> getCurrentUser)
        where TContext : DbContext
    {
#pragma warning disable CS0618 // Shares the implementation with the obsolete overload
        return services.AddGenericUnitOfWorkWithAudit<TContext>(getCurrentUser, null);
#pragma warning restore CS0618
    }

    /// <summary>
    /// Adds generic Unit of Work with audit interceptor using delegate
    /// </summary>
    /// <param name="services">Service collection</param>
    /// <param name="getCurrentUser">Function to get current user identifier</param>
    /// <param name="getCurrentTime">
    /// Optional function that returns the audit timestamp. When <see langword="null"/> the registered
    /// <see cref="TimeProvider"/> is used (UTC).
    /// </param>
    [Obsolete(TimeProviderDefaults.AuditTimeFunctionObsoleteMessage)]
    public static IServiceCollection AddGenericUnitOfWorkWithAudit<TContext>(
        this IServiceCollection services,
        Func<IServiceProvider, string?> getCurrentUser,
        Func<IServiceProvider, DateTime>? getCurrentTime = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(getCurrentUser);
        services.TryAddSystemTimeProvider();

        // Add audit interceptor
        services.AddScoped<AuditInterceptor>(provider =>
        {
            Func<DateTime>? timeFunction = getCurrentTime != null ? () => getCurrentTime(provider) : null;
            return new AuditInterceptor(
                () => getCurrentUser(provider),
                timeFunction,
                provider.GetService<FSEntityFrameworkMetrics>(),
                provider.GetService<TimeProvider>());
        });

        // Add Unit of Work
        services.AddScoped<IUnitOfWork, UnitOfWork>(provider =>
        {
            var context = provider.GetRequiredService<TContext>();
            return new UnitOfWork(context, provider);
        });

        return services;
    }

    /// <summary>
    /// Adds generic Unit of Work with audit interceptor using interface
    /// </summary>
    /// <remarks>Also registers <see cref="TimeProvider.System"/> as <see cref="TimeProvider"/> unless one is already registered.</remarks>
    public static IServiceCollection AddGenericUnitOfWorkWithAudit<TContext, TUserContext>(
        this IServiceCollection services)
        where TContext : DbContext
        where TUserContext : class, IUserContext
    {
        services.TryAddSystemTimeProvider();

        // Add audit interceptor
        services.AddScoped<AuditInterceptor>(provider =>
        {
            var userContext = provider.GetRequiredService<TUserContext>();
            return new AuditInterceptor(
                () => userContext.CurrentUser,
                metrics: provider.GetService<FSEntityFrameworkMetrics>(),
                timeProvider: provider.GetService<TimeProvider>());
        });

        // Add Unit of Work
        services.AddScoped<IUnitOfWork, UnitOfWork>(provider =>
        {
            var context = provider.GetRequiredService<TContext>();
            return new UnitOfWork(context, provider);
        });

        return services;
    }
}

/// <summary>
/// Optional interface for user context - implement this if you prefer interface-based approach
/// </summary>
/// <remarks>
/// Register an implementation and call <c>AddGenericUnitOfWorkWithAudit&lt;TContext, TUserContext&gt;()</c>. Core has no
/// HTTP dependency: to read the user from the current request, use <c>UsingHttpContext()</c> from the
/// <c>FS.EntityFramework.Library.AspNetCore</c> package.
/// </remarks>
public interface IUserContext
{
    /// <summary>
    /// The identifier written to <c>CreatedBy</c>, <c>UpdatedBy</c> and <c>DeletedBy</c>, or <see langword="null"/>
    /// when there is no current user (the audit fields are then left <see langword="null"/>).
    /// </summary>
    string? CurrentUser { get; }
}