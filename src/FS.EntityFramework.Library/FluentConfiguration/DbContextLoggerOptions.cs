using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Configuration options for DbContext logging
/// </summary>
public class DbContextLoggerOptions
{
    public bool EnableDetailedErrors { get; set; } = true;
    public bool EnableSensitiveDataLogging { get; set; } = false;
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Writes EF Core's log to the console (<c>LogTo(Console.WriteLine, MinimumLevel)</c>) instead of the application's
    /// <see cref="ILoggerFactory"/>. Default <see langword="false"/>: the log goes to the <see cref="ILoggerFactory"/>
    /// registered in the container, filtered by the application's logging configuration. <see cref="MinimumLevel"/>
    /// applies only to the console output.
    /// </summary>
    public bool LogToConsole { get; set; }
}