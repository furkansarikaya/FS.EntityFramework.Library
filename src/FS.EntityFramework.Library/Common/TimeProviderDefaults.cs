using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.Common;

/// <summary>
/// Shared helpers for resolving the <see cref="TimeProvider"/> used by the library.
/// </summary>
internal static class TimeProviderDefaults
{
    /// <summary>
    /// Message for the obsolete audit time function hooks.
    /// </summary>
    internal const string AuditTimeFunctionObsoleteMessage =
        "Custom audit time functions are superseded by TimeProvider. Register a TimeProvider in the service " +
        "collection (for example services.AddSingleton<TimeProvider>(myProvider)) instead; audit timestamps " +
        "are taken from TimeProvider.GetUtcNow().UtcDateTime.";

    /// <summary>
    /// Registers <see cref="TimeProvider.System"/> as the <see cref="TimeProvider"/> singleton unless
    /// a <see cref="TimeProvider"/> is already registered, so applications and tests can replace it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection TryAddSystemTimeProvider(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }

    /// <summary>
    /// Resolves the registered <see cref="TimeProvider"/>, falling back to <see cref="TimeProvider.System"/>.
    /// </summary>
    /// <param name="serviceProvider">The service provider.</param>
    /// <returns>The time provider to use.</returns>
    internal static TimeProvider GetTimeProviderOrSystem(this IServiceProvider serviceProvider) =>
        serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;

    /// <summary>
    /// Returns the <see cref="TimeProvider"/> instance registered last in <paramref name="services"/> (the one the
    /// container will resolve), or <see cref="TimeProvider.System"/> when none is registered as an instance.
    /// Used at configuration time, before a service provider exists.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The time provider to use.</returns>
    internal static TimeProvider GetRegisteredTimeProviderOrSystem(this IServiceCollection services) =>
        services.LastOrDefault(d => d.ServiceType == typeof(TimeProvider) && !d.IsKeyedService)?.ImplementationInstance as TimeProvider
        ?? TimeProvider.System;
}
