using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Implementation of DbContext logging configuration
/// </summary>
/// <remarks>
/// EF Core's log goes to the application's <see cref="ILoggerFactory"/> when one is available. The console is used only
/// when <see cref="DbContextLoggerOptions.LogToConsole"/> is set (before 11.0 it was always the console).
/// </remarks>
public class DbContextLoggingConfiguration : IDbContextLoggingConfiguration
{
    private readonly DbContextLoggerOptions _options;
    private readonly ILoggerFactory? _loggerFactory;

    /// <summary>Creates the configuration without a logger factory (console only when opted in).</summary>
    /// <param name="options">The logging options.</param>
    public DbContextLoggingConfiguration(IOptions<DbContextLoggerOptions> options)
        : this(options, null)
    {
    }

    /// <summary>Creates the configuration that logs to the application's <paramref name="loggerFactory"/>.</summary>
    /// <param name="options">The logging options.</param>
    /// <param name="loggerFactory">The application's logger factory, or <see langword="null"/>.</param>
    public DbContextLoggingConfiguration(IOptions<DbContextLoggerOptions> options, ILoggerFactory? loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _loggerFactory = loggerFactory;
    }

    /// <summary>
    /// Applies the <see cref="DbContextLoggerOptions"/> to <paramref name="optionsBuilder"/>: detailed errors, sensitive
    /// data logging, then either console output (<see cref="DbContextLoggerOptions.LogToConsole"/>) or the
    /// application's <see cref="ILoggerFactory"/> when one was supplied.
    /// </summary>
    /// <param name="optionsBuilder">The options builder to configure.</param>
    public void Configure(DbContextOptionsBuilder optionsBuilder)
    {
        if (_options.EnableDetailedErrors)
        {
            optionsBuilder.EnableDetailedErrors();
        }

        if (_options.EnableSensitiveDataLogging)
        {
            optionsBuilder.EnableSensitiveDataLogging();
        }

        if (_options.LogToConsole)
            optionsBuilder.LogTo(Console.WriteLine, _options.MinimumLevel);
        else if (_loggerFactory != null)
            optionsBuilder.UseLoggerFactory(_loggerFactory);
    }
}