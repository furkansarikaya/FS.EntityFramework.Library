using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.UlidGenerator.Generators;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.UlidGenerator.Extensions;

/// <summary>
/// Fluent configuration extensions for ULID ID generation
/// </summary>
public static class UlidConfigurationExtensions
{
    /// <summary>
    /// Configures automatic ULID generation for entities. The ULID timestamp comes from the
    /// <see cref="TimeProvider"/> registered in the service collection (<see cref="TimeProvider.System"/> unless replaced).
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <returns>The builder for method chaining</returns>
    /// <remarks>
    /// <para>
    /// After <c>Build()</c>, keys of entities deriving from <c>BaseEntity&lt;TKey&gt;</c> are generated when the entity
    /// is added (<c>Add()</c>), through an EF Core value generator; keys the application sets itself are kept.
    /// Keys configured with <c>ValueGeneratedNever()</c> are generated when the changes are saved instead.
    /// Because such keys are "generated on add", EF Core's <c>Update()</c>/<c>Attach()</c> treat an entity whose key is
    /// still the default as new (<c>Added</c>) and generate its key, as EF Core always did for <c>Guid</c> keys.
    /// </para>
    /// <para>
    /// Not applied when the context uses <c>UseInternalServiceProvider(...)</c>: EF Core then does not apply the
    /// library's options extension, so keys are generated only when the changes are saved (and EF Core's own random
    /// <c>Guid</c> wins for <c>Guid</c> keys). Contexts created with <c>new</c> or with
    /// <c>IDbContextFactory&lt;TContext&gt;</c> also generate keys only at save.
    /// </para>
    /// </remarks>
    public static IFSEntityFrameworkBuilder WithUlid(this IFSEntityFrameworkBuilder builder)
    {
        // Add ID generation support if not already added
        var idGenerationBuilder = builder.WithIdGeneration();
        
        // Register ULID generator with the registered TimeProvider (TimeProvider.System otherwise)
        builder.Services.AddScoped<IIdGenerator<Ulid>>(
            provider => new Generators.UlidGenerator(provider.GetService<TimeProvider>() ?? TimeProvider.System));
        
        return idGenerationBuilder.Complete();
    }

    /// <summary>
    /// Configures ULID generation with custom timestamp provider
    /// </summary>
    /// <remarks>Obsolete: register a <see cref="TimeProvider"/> and call <see cref="WithUlid(IFSEntityFrameworkBuilder)"/>.</remarks>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="timestampProvider">Function to provide timestamp for ULID generation</param>
    /// <returns>The builder for method chaining</returns>
    [Obsolete("Register a TimeProvider in the service collection (for example services.AddSingleton<TimeProvider>(myProvider)) and call WithUlid() instead.")]
    public static IFSEntityFrameworkBuilder WithUlid(
        this IFSEntityFrameworkBuilder builder,
        Func<DateTimeOffset> timestampProvider)
    {
        ArgumentNullException.ThrowIfNull(timestampProvider);
        var idGenerationBuilder = builder.WithIdGeneration();
        
        // Register custom timestamped ULID generator
#pragma warning disable CS0618 // Obsolete overload keeps using the obsolete generator
        builder.Services.AddScoped<IIdGenerator<Ulid>>(
            _ => new TimestampedUlidGenerator(timestampProvider));
#pragma warning restore CS0618
        
        return idGenerationBuilder.Complete();
    }

    /// <summary>
    /// Configures ULID generation with service provider based timestamp
    /// </summary>
    /// <remarks>Obsolete: register a <see cref="TimeProvider"/> and call <see cref="WithUlid(IFSEntityFrameworkBuilder)"/>.</remarks>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <param name="timestampProvider">Function to provide timestamp using service provider</param>
    /// <returns>The builder for method chaining</returns>
    [Obsolete("Register a TimeProvider in the service collection (for example services.AddSingleton<TimeProvider>(myProvider)) and call WithUlid() instead.")]
    public static IFSEntityFrameworkBuilder WithUlid(
        this IFSEntityFrameworkBuilder builder,
        Func<IServiceProvider, DateTimeOffset> timestampProvider)
    {
        ArgumentNullException.ThrowIfNull(timestampProvider);
        var idGenerationBuilder = builder.WithIdGeneration();
        
#pragma warning disable CS0618 // Obsolete overload keeps using the obsolete generator
        builder.Services.AddScoped<IIdGenerator<Ulid>>(
            provider => new TimestampedUlidGenerator(() => timestampProvider(provider)));
#pragma warning restore CS0618
        
        return idGenerationBuilder.Complete();
    }
}