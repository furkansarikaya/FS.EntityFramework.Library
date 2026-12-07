using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Fluent configuration for optimistic concurrency of aggregate roots.
/// </summary>
public static class OptimisticConcurrencyExtensions
{
    /// <summary>
    /// Maps <c>IAggregateRoot.Version</c> as a concurrency token (unless configured explicitly), sets it to the version
    /// the aggregate was loaded with plus one on every write of an aggregate root (including soft deletes and changes
    /// of its owned entities), and throws
    /// <see cref="FS.EntityFramework.Library.Domain.ConcurrencyConflictException"/> for conflicts. Off by default.
    /// Calling it again replaces the options.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Optional configuration of the <see cref="ConcurrencyOptions"/>.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IFSEntityFrameworkBuilder WithOptimisticConcurrency(
        this IFSEntityFrameworkBuilder builder, Action<ConcurrencyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new ConcurrencyOptions();
        configure?.Invoke(options);
        builder.Services.RemoveAll<ConcurrencyOptions>();
        builder.Services.AddSingleton(options);
        return builder;
    }
}
