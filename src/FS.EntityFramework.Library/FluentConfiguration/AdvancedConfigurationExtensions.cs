using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Interceptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Advanced configuration extensions for specialized scenarios
/// </summary>
public static class AdvancedConfigurationExtensions
{
    /// <summary>
    /// Enables tracing: repository operations, unit of work saves and transactions, and domain event dispatches create
    /// activities on <see cref="FSEntityFrameworkTracing.ActivitySource"/> (<c>FS.EntityFramework.Library</c>).
    /// Default: tracing is OFF. Even when enabled, no activity is created while nobody listens to the source.
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder.</param>
    /// <returns>The builder for method chaining.</returns>
    public static IFSEntityFrameworkBuilder WithTracing(this IFSEntityFrameworkBuilder builder)
    {
        builder.Services.TryAddSingleton<TracingEnabled>();

        // Create the source now, before the application registers its tracer: a listener that compares with
        // FSEntityFrameworkTracing.ActivitySource would otherwise trigger its creation from inside its own callback
        FSEntityFrameworkTracing.EnsureCreated();
        return builder;
    }

    /// <summary>
    /// Enables OpenTelemetry-compatible production metrics for FS.EntityFramework.Library.
    /// Metrics are collected via System.Diagnostics.Metrics and can be consumed by any
    /// OpenTelemetry-compatible collector. Default: metrics are OFF.
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <returns>The builder for method chaining</returns>
    public static IFSEntityFrameworkBuilder WithMetrics(this IFSEntityFrameworkBuilder builder)
    {
        builder.Services.AddSingleton<FSEntityFrameworkMetrics>();
        return builder;
    }

    /// <summary>
    /// Configures soft delete: the global query filter that hides soft-deleted <c>ISoftDelete</c> entities, and the
    /// conversion of their deletes into soft deletes on save (<c>IsDeleted</c>, <c>DeletedAt</c> from the registered
    /// <see cref="TimeProvider"/>), with or without <c>WithAudit()</c>.
    /// </summary>
    /// <remarks>
    /// <c>DeletedBy</c> comes from a registered <see cref="FS.EntityFramework.Library.Common.IAuditUserAccessor"/> when available. The model query filter
    /// is applied automatically by <see cref="FS.EntityFramework.Library.Common.FSDbContext"/>; other contexts can call
    /// <c>ApplySoftDeleteQueryFilters()</c> in <c>OnModelCreating</c>. <c>WithAudit()</c> without
    /// <c>WithSoftDelete()</c> still converts deletes but adds no query filter. Loaded dependents are kept;
    /// <c>HardDeleteAsync</c> still deletes physically.
    /// </remarks>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <returns>The builder for method chaining</returns>
    public static IFSEntityFrameworkBuilder WithSoftDelete(this IFSEntityFrameworkBuilder builder)
    {
        // Register soft delete configuration as a service so it can be applied in OnModelCreating
        builder.Services.AddSingleton<ISoftDeleteConfiguration, SoftDeleteConfiguration>();
        
        // Register a service that will be used to apply soft delete configuration automatically
        builder.Services.AddScoped<ISoftDeleteSetup, SoftDeleteSetup>();

        // Deletes of ISoftDelete entities become soft deletes also without WithAudit() (run by the save bridge)
        builder.Services.TryAddScoped<SoftDeleteInterceptor>();
        
        return builder;
    }

    /// <summary>
    /// Enables detailed logging for Entity Framework operations
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="enableSensitiveDataLogging">Whether to log sensitive data</param>
    /// <returns>The builder for method chaining</returns>
    public static IFSEntityFrameworkBuilder WithDetailedLogging(
        this IFSEntityFrameworkBuilder builder,
        bool enableSensitiveDataLogging = false)
    {
        // Configure logging for the specific DbContext type
        builder.Services.Configure<DbContextLoggerOptions>(options =>
        {
            options.EnableDetailedErrors = true;
            options.EnableSensitiveDataLogging = enableSensitiveDataLogging;
        });

        // Add a configuration service that will apply these settings
        builder.Services.AddSingleton<IDbContextLoggingConfiguration, DbContextLoggingConfiguration>();
        
        return builder;
    }
}

/// <summary>Registered by <see cref="AdvancedConfigurationExtensions.WithTracing"/>: its presence turns tracing on.</summary>
internal sealed class TracingEnabled;
