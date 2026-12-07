using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using FS.EntityFramework.Library.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>Fluent configuration of the transactional outbox.</summary>
public static class OutboxConfigurationExtensions
{
    /// <summary>
    /// Enables the transactional outbox: every save writes the pending <see cref="IIntegrationEvent"/>s of tracked
    /// entities into <see cref="OutboxMessage"/> rows of the same context and transaction, and
    /// <see cref="OutboxProcessor{TContext}"/> (registered as a singleton) publishes them through the application's
    /// <see cref="IOutboxPublisher"/>. The context must map the table (<c>modelBuilder.ApplyOutbox()</c>); every
    /// integration event type needs a key (<see cref="OutboxOptions.RegisterType{TEvent}"/>). A second call replaces
    /// the options of the first. Payloads are serialized with System.Text.Json reflection unless
    /// <see cref="OutboxOptions.JsonSerializerOptions"/> gets a <c>TypeInfoResolver</c> (a source-generated
    /// <c>JsonSerializerContext</c>), which trimmed and native AOT applications need.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Configures type keys, retries, leases and serialization.</param>
    /// <returns>The builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="OutboxOptions.MaxAttempts"/> or
    /// <see cref="OutboxOptions.LeaseDuration"/> is not positive.</exception>
    [RequiresUnreferencedCode("Without a source-generated TypeInfoResolver the outbox serializes integration events with System.Text.Json reflection.")]
    [RequiresDynamicCode("Without a source-generated TypeInfoResolver the outbox serializes integration events with System.Text.Json reflection.")]
    public static IFSEntityFrameworkBuilder WithOutbox(this IFSEntityFrameworkBuilder builder, Action<OutboxOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new OutboxOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxAttempts, "options.MaxAttempts");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.LeaseDuration, TimeSpan.Zero, "options.LeaseDuration");
        ArgumentNullException.ThrowIfNull(options.RetryDelay, "options.RetryDelay");
        // Payloads go through JsonTypeInfo (trim/AOT-safe with a source-generated resolver); reflection otherwise
        options.JsonSerializerOptions.TypeInfoResolver ??= new DefaultJsonTypeInfoResolver();

        var services = builder.Services;
        services.RemoveAll<OutboxOptions>();
        services.AddSingleton(options);
        services.TryAddSingleton<IOutboxTypeResolver>(sp => new OutboxTypeResolver(sp.GetRequiredService<OutboxOptions>()));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<OutboxWriter>();
        services.TryAddSingleton(typeof(OutboxProcessor<>));
        return builder;
    }
}
