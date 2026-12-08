using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Service for applying fluent configurations to DbContext
/// </summary>
public interface IFluentConfigurationApplier
{
    /// <summary>Applies the registered soft delete and logging configuration to a context being configured.</summary>
    /// <param name="modelBuilder">The model builder that receives the soft delete query filter.</param>
    /// <param name="optionsBuilder">The options builder that receives the logging configuration.</param>
    void ApplyConfigurations(ModelBuilder modelBuilder, DbContextOptionsBuilder optionsBuilder);
}