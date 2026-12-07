using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.Factories;
using FS.EntityFramework.Library.Interceptors;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Extensions for configuring ID generation strategies.
/// This is the entry point for the ID generation functionality.
/// </summary>
public static class IdGenerationExtensions
{
    /// <summary>
    /// Configures automatic ID generation for entities.
    /// This method sets up the core infrastructure needed for ID generation.
    /// </summary>
    /// <param name="builder">The FS.EntityFramework builder</param>
    /// <returns>ID generation configuration builder for further customization</returns>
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
    public static IIdGenerationConfigurationBuilder WithIdGeneration(this IFSEntityFrameworkBuilder builder)
    {
        // Register the factory service - this is the central registry for all generators
        // The factory will be used by the interceptor to find the right generator for each entity type
        builder.Services.AddScoped<IIdGeneratorFactory, IdGeneratorFactory>();
        
        // Register the interceptor that handles automatic ID generation during SaveChanges
        // This interceptor will examine all new entities and generate IDs where appropriate
        builder.Services.AddScoped<IdGenerationInterceptor>();
        
        // Return the configuration builder so users can register specific generators
        return new IdGenerationConfigurationBuilder(builder);
    }
}