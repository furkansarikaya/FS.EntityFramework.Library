using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Implementation of fluent configuration applier
/// </summary>
public class FluentConfigurationApplier(IServiceProvider serviceProvider) : IFluentConfigurationApplier
{
    /// <summary>
    /// Resolves <see cref="ISoftDeleteSetup"/> and <see cref="IDbContextLoggingConfiguration"/> from a new scope each
    /// and applies whichever is registered. Does nothing for a configuration that is not registered.
    /// </summary>
    /// <param name="modelBuilder">The model builder that receives the soft delete query filter.</param>
    /// <param name="optionsBuilder">The options builder that receives the logging configuration.</param>
    public void ApplyConfigurations(ModelBuilder modelBuilder, DbContextOptionsBuilder optionsBuilder)
    {
        // Apply soft delete configuration if registered
        var softDeleteSetup = serviceProvider.CreateScope().ServiceProvider.GetService<ISoftDeleteSetup>();
        softDeleteSetup?.ApplyConfiguration(modelBuilder);

        // Apply logging configuration if registered
        var loggingConfig = serviceProvider.CreateScope().ServiceProvider.GetService<IDbContextLoggingConfiguration>();
        loggingConfig?.Configure(optionsBuilder);
    }
}