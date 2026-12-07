using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace FS.EntityFramework.Library.Diagnostics;

/// <summary>
/// Observes repository operations (<c>BaseRepository</c>, <c>DomainRepository</c>) the same way: one count, one
/// duration and, on failure, one error with <c>error.type</c> (metrics), plus one activity (tracing). When neither a
/// metric listener nor a sampled tracing listener is active the operation runs as is, without measurement work.
/// Operations nested in another one (the save of <c>AddAsync(saveChanges: true)</c>, the lookup of
/// <c>DeleteAsync(id)</c>, ...) get their own activity but no metrics, so each call is counted once.
/// </summary>
internal sealed class RepositoryOperationObserver(
    FSEntityFrameworkMetrics? metrics,
    TimeProvider timeProvider,
    bool tracingEnabled,
    Type entityType)
{
    private readonly string _entityTypeName = FSEntityFrameworkTracing.TypeName(entityType);

    /// <summary>
    /// Creates an observer from the context's application service provider (metrics, <see cref="TimeProvider"/>,
    /// <c>WithTracing()</c>); explicit values win.
    /// </summary>
    internal static RepositoryOperationObserver ForContext(
        DbContext context,
        Type entityType,
        FSEntityFrameworkMetrics? metrics = null,
        TimeProvider? timeProvider = null,
        bool? tracingEnabled = null,
        bool resolveMetrics = true) =>
        Create(
            () => context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider,
            entityType, metrics, timeProvider, tracingEnabled, resolveMetrics);

    /// <summary>
    /// Creates an observer; <paramref name="services"/> is called (once) only when a value is neither given nor
    /// already known, so a fully configured repository does no service lookup.
    /// </summary>
    internal static RepositoryOperationObserver Create(
        Func<IServiceProvider?> services,
        Type entityType,
        FSEntityFrameworkMetrics? metrics,
        TimeProvider? timeProvider,
        bool? tracingEnabled,
        bool resolveMetrics)
    {
        var needsServices = (resolveMetrics && metrics is null) || timeProvider is null || tracingEnabled is null;
        var provider = needsServices ? services() : null;
        if (resolveMetrics)
            metrics ??= provider?.GetService(typeof(FSEntityFrameworkMetrics)) as FSEntityFrameworkMetrics;
        timeProvider ??= provider?.GetTimeProviderOrSystem() ?? TimeProvider.System;
        var tracing = tracingEnabled ?? provider?.GetService(typeof(TracingEnabled)) != null;
        return new RepositoryOperationObserver(metrics, timeProvider, tracing, entityType);
    }

    /// <summary>Whether an operation started now would be measured or traced.</summary>
    internal bool IsObserved =>
        metrics is { RepositoryEnabled: true } ||
        (tracingEnabled && FSEntityFrameworkTracing.ActivitySource.HasListeners());

    /// <summary>Runs and observes an operation without a result.</summary>
    internal Task Measure(string operation, Func<Task> action) =>
        IsObserved ? MeasureCore(operation, async () => { await action(); return true; }) : action();

    /// <summary>Runs and observes an operation.</summary>
    internal Task<TResult> Measure<TResult>(string operation, Func<Task<TResult>> action) =>
        IsObserved ? MeasureCore(operation, action) : action();

    /// <summary>
    /// Runs and observes an operation whose arguments are passed as <paramref name="state"/>: with a static lambda the
    /// unobserved path allocates nothing for the measurement (no closure, no extra state machine).
    /// </summary>
    internal Task<TResult> Measure<TState, TResult>(string operation, TState state, Func<TState, Task<TResult>> action) =>
        IsObserved ? MeasureState(operation, state, action) : action(state);

    // Separate method: the capturing lambda's closure is allocated only on the observed path
    private Task<TResult> MeasureState<TState, TResult>(string operation, TState state, Func<TState, Task<TResult>> action) =>
        MeasureCore(operation, () => action(state));

    private async Task<TResult> MeasureCore<TResult>(string operation, Func<Task<TResult>> action)
    {
        // Started here, inside the async method, so Activity.Current and the nesting flag are restored for the caller
        using var activity = FSEntityFrameworkTracing.StartActivity(tracingEnabled, "fs.efcore.repository." + operation);
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag(FSEntityFrameworkMetrics.OperationTag, operation);
            activity.SetTag(FSEntityFrameworkTracing.EntityTypeTag, _entityTypeName);
        }

        var recordMetrics = metrics is { RepositoryEnabled: true } && !RepositoryOperationScope.Active;
        var start = recordMetrics ? timeProvider.GetTimestamp() : 0L;
        RepositoryOperationScope.Active = true;
        string? errorType = null;
        try
        {
            return await action();
        }
        catch (Exception exception)
        {
            errorType = FSEntityFrameworkTracing.ErrorType(exception);
            activity?.SetError(exception);
            if (recordMetrics)
                metrics!.RecordRepositoryError(operation, errorType);
            throw;
        }
        finally
        {
            if (recordMetrics)
            {
                metrics!.RecordRepositoryOperation(operation);
                metrics.RecordRepositoryDuration(operation, timeProvider.GetElapsedTime(start).TotalSeconds, errorType);
            }
        }
    }
}
