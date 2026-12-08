using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Generators;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.GuidV7.Extensions;

/// <summary>Fluent configuration extensions for GUID version 7 generation.</summary>
public static class GuidV7ConfigurationExtensions
{
    /// <summary>Configures GUID version 7 generation for Guid keys.</summary>
    /// <param name="builder">The FS.EntityFramework builder.</param>
    /// <returns>The builder for method chaining.</returns>
    public static IFSEntityFrameworkBuilder WithGuidV7(this IFSEntityFrameworkBuilder builder) => Configure(builder, false);

    /// <summary>Configures GUID version 7 generation for Guid keys with the given options.</summary>
    /// <param name="builder">The FS.EntityFramework builder.</param>
    /// <param name="options">Generation options; the values are read when this method is called.</param>
    /// <returns>The builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException">The builder or options is null.</exception>
    public static IFSEntityFrameworkBuilder WithGuidV7(this IFSEntityFrameworkBuilder builder, GuidV7Options options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return Configure(builder, options.Monotonic);
    }

    private static IFSEntityFrameworkBuilder Configure(IFSEntityFrameworkBuilder builder, bool monotonic)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var idGenerationBuilder = builder.WithIdGeneration();
        builder.Services.AddSingleton<IIdGenerator<Guid>>(provider =>
            new GuidV7Generator(provider.GetRequiredService<TimeProvider>(), monotonic));
        return idGenerationBuilder.Complete();
    }
}

/// <summary>Options for GUID version 7 generation.</summary>
public sealed class GuidV7Options
{
    /// <summary>Gets or sets whether IDs increase strictly within a process for equal or regressing clock milliseconds.</summary>
    public bool Monotonic { get; set; }
}
