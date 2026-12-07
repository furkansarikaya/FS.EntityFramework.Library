using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Interface for DbContext logging configuration
/// </summary>
public interface IDbContextLoggingConfiguration
{
    /// <summary>Applies the logging configuration to the context options.</summary>
    /// <param name="optionsBuilder">The options builder to configure.</param>
    void Configure(DbContextOptionsBuilder optionsBuilder);
}