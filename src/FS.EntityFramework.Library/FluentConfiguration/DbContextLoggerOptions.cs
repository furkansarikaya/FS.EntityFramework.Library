using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Configuration options for DbContext logging
/// </summary>
public class DbContextLoggerOptions
{
    /// <summary>
    /// Calls <c>EnableDetailedErrors()</c> on the context options, which adds property details to EF Core's
    /// data-reading exceptions at a small performance cost. Default <see langword="true"/>.
    /// </summary>
    public bool EnableDetailedErrors { get; set; } = true;

    /// <summary>
    /// Calls <c>EnableSensitiveDataLogging()</c>, which includes parameter and key values in EF Core's log and
    /// exception messages. Default <see langword="false"/>; enable it only in development, because it can write
    /// personal data to the log.
    /// </summary>
    public bool EnableSensitiveDataLogging { get; set; } = false;

    /// <summary>
    /// The minimum level of the console output. Used only when <see cref="LogToConsole"/> is
    /// <see langword="true"/>. Default <see cref="LogLevel.Information"/>.
    /// </summary>
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Writes EF Core's log to the console (<c>LogTo(Console.WriteLine, MinimumLevel)</c>) instead of the application's
    /// <see cref="ILoggerFactory"/>. Default <see langword="false"/>: the log goes to the <see cref="ILoggerFactory"/>
    /// registered in the container, filtered by the application's logging configuration. <see cref="MinimumLevel"/>
    /// applies only to the console output.
    /// </summary>
    public bool LogToConsole { get; set; }
}