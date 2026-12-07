using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>Logger provider that keeps every log entry (per instance, never static) for assertions.</summary>
public sealed class LogCapture : ILoggerProvider
{
    private readonly List<LogRecord> _entries = [];

    public IReadOnlyList<LogRecord> Entries
    {
        get { lock (_entries) return _entries.ToArray(); }
    }

    /// <summary>The Error entries of <typeparamref name="TCategory"/>.</summary>
    public IReadOnlyList<LogRecord> Errors<TCategory>() =>
        Entries.Where(e => e.Category == typeof(TCategory).FullName && e.Level == LogLevel.Error).ToList();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (owner._entries)
                owner._entries.Add(new LogRecord(category, logLevel, formatter(state, exception), exception));
        }
    }
}

public sealed record LogRecord(string Category, LogLevel Level, string Message, Exception? Exception);
