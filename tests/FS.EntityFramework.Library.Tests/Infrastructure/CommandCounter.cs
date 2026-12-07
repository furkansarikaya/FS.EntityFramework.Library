using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>Counts the SQL commands one harness executes (per instance, never static) and keeps their text.</summary>
public sealed class CommandCounter : DbCommandInterceptor
{
    private readonly List<string> _commands = [];
    private readonly List<object?> _parameterValues = [];

    public IReadOnlyList<string> Commands
    {
        get { lock (_commands) return _commands.ToArray(); }
    }

    /// <summary>The values of every parameter the recorded commands sent, in order.</summary>
    public IReadOnlyList<object?> ParameterValues
    {
        get { lock (_commands) return _parameterValues.ToArray(); }
    }

    /// <summary>Number of SELECT commands executed since the last <see cref="Reset"/>.</summary>
    public int Queries => Commands.Count(c => c.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));

    public void Reset()
    {
        lock (_commands)
        {
            _commands.Clear();
            _parameterValues.Clear();
        }
    }

    private void Record(DbCommand command)
    {
        lock (_commands)
        {
            _commands.Add(command.CommandText);
            foreach (DbParameter parameter in command.Parameters)
                _parameterValues.Add(parameter.Value);
        }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    // Set-based operations (ExecuteUpdate/ExecuteDelete) run as non-queries
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }
}
