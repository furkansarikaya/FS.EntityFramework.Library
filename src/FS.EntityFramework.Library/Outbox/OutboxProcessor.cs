using System.Linq.Expressions;
using System.Text.Json;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Outbox;

/// <summary>
/// Publishes pending <see cref="OutboxMessage"/> rows through the application's <see cref="IOutboxPublisher"/>.
/// Registered as a singleton by <c>WithOutbox()</c>; the application schedules it (for example from a
/// <c>BackgroundService</c>, see the outbox documentation). Any number of processors, in one process or many, may run
/// against the same table.
/// </summary>
/// <remarks>
/// <para>
/// A message is claimed by writing a new <see cref="OutboxMessage.LockId"/> (a concurrency token) and a lease
/// (<see cref="OutboxMessage.LockedUntil"/>); a processor whose copy of the row is stale gets a concurrency conflict
/// and skips the message, so two processors never publish a message at the same time. The claim needs no
/// provider-specific SQL (no row locks, no <c>SKIP LOCKED</c>). A lease that expires lets another processor claim the
/// message again; the first one then cannot record its result (counted as <c>lease_lost</c>).
/// </para>
/// <para>
/// Delivery is at least once and ordered by <see cref="OutboxMessage.OccurredAt"/> on a best-effort basis: a failed
/// message is retried on a later run while the following ones go ahead, and parallel processors interleave.
/// </para>
/// </remarks>
/// <typeparam name="TContext">The context whose model maps <see cref="OutboxMessage"/> (<c>ApplyOutbox()</c>).</typeparam>
public sealed class OutboxProcessor<TContext> where TContext : DbContext
{
    private const string ActivityName = "fs.efcore.outbox.publish";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOutboxTypeResolver _typeResolver;
    private readonly OutboxOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly FSEntityFrameworkMetrics? _metrics;

    /// <summary>Creates a processor. Normally resolved from the container.</summary>
    /// <param name="scopeFactory">Creates one scope per run, from which the context and the publisher are resolved.</param>
    /// <param name="typeResolver">Maps stored type keys to event types.</param>
    /// <param name="options">The outbox options.</param>
    /// <param name="timeProvider">The clock for leases and timestamps; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <param name="metrics">The library's metrics (<c>WithMetrics()</c>), if registered.</param>
    public OutboxProcessor(
        IServiceScopeFactory scopeFactory,
        IOutboxTypeResolver typeResolver,
        OutboxOptions options,
        TimeProvider? timeProvider = null,
        FSEntityFrameworkMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(typeResolver);
        ArgumentNullException.ThrowIfNull(options);
        _scopeFactory = scopeFactory;
        _typeResolver = typeResolver;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _metrics = metrics;
    }

    /// <summary>
    /// Claims and publishes up to <paramref name="batchSize"/> pending messages (not processed, not dead-lettered,
    /// <see cref="OutboxMessage.LockedUntil"/> not in the future), oldest first. A failure increments
    /// <see cref="OutboxMessage.Attempts"/>, records <see cref="OutboxMessage.LastError"/> and defers the message by
    /// <see cref="OutboxOptions.RetryDelay"/>; at <see cref="OutboxOptions.MaxAttempts"/> failed attempts (or claims
    /// without a recorded result) the message is dead-lettered.
    /// A message whose type key is unknown or whose payload cannot be deserialized is dead-lettered at once.
    /// </summary>
    /// <param name="batchSize">The maximum number of messages to read; positive.</param>
    /// <param name="cancellationToken">Stops the run before the next message and is passed to the publisher. A message
    /// whose publish was cancelled stays leased until its lease expires.</param>
    /// <returns>The number of messages published and recorded as processed by this run.</returns>
    public async Task<int> ProcessPendingAsync(int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = services.GetRequiredService<TContext>();
        OutboxModel.EnsureMapped(context);
        var publisher = services.GetRequiredService<IOutboxPublisher>();
        var tracing = services.GetService<TracingEnabled>() != null;

        var now = OutboxClock.Now(_timeProvider);
        var messages = await context.Set<OutboxMessage>()
            .Where(m => m.ProcessedAt == null && m.DeadLetteredAt == null && (m.LockedUntil == null || m.LockedUntil <= now))
            .OrderBy(m => m.OccurredAt)
            .ThenBy(m => m.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        var published = 0;
        foreach (var message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await ProcessAsync(context, publisher, message, tracing, cancellationToken))
                published++;
        }

        return published;
    }

    /// <summary>
    /// Deletes the messages processed before <c>now - olderThan</c> with one set-based delete
    /// (<c>ExecuteDeleteAsync</c>). Pending and dead-lettered messages are kept.
    /// </summary>
    /// <param name="olderThan">The minimum age of the deleted messages; not negative.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The number of deleted rows.</returns>
    public async Task<int> PurgeProcessedAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(olderThan, TimeSpan.Zero);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        OutboxModel.EnsureMapped(context);
        var cutoff = OutboxClock.Now(_timeProvider) - olderThan;
        return await context.Set<OutboxMessage>()
            .Where(m => m.ProcessedAt != null && m.ProcessedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Makes dead-lettered messages pending again (one set-based update): clears <see cref="OutboxMessage.DeadLetteredAt"/>,
    /// <see cref="OutboxMessage.Attempts"/>, <see cref="OutboxMessage.ClaimCount"/> and the lease, and writes a new
    /// <see cref="OutboxMessage.LockId"/>. <see cref="OutboxMessage.LastError"/> is kept. Fix the cause first (register
    /// the type key, repair the consumer); the next run publishes them.
    /// </summary>
    /// <param name="filter">Which dead-lettered messages to requeue (for example by <see cref="OutboxMessage.Type"/>);
    /// all when <see langword="null"/>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The number of requeued messages.</returns>
    public async Task<int> RequeueDeadLetteredAsync(
        Expression<Func<OutboxMessage, bool>>? filter = null, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        OutboxModel.EnsureMapped(context);
        var query = context.Set<OutboxMessage>().Where(m => m.DeadLetteredAt != null);
        if (filter != null)
            query = query.Where(filter);
        Guid? lockId = Guid.NewGuid();
        return await query.ExecuteUpdateAsync(setters => setters
                .SetProperty(m => m.DeadLetteredAt, (DateTime?)null)
                .SetProperty(m => m.Attempts, 0)
                .SetProperty(m => m.ClaimCount, 0)
                .SetProperty(m => m.LockedUntil, (DateTime?)null)
                .SetProperty(m => m.LockId, lockId),
            cancellationToken);
    }

    /// <summary>Claims, publishes and completes one message; <see langword="true"/> when it was published and recorded.</summary>
    private async Task<bool> ProcessAsync(
        TContext context, IOutboxPublisher publisher, OutboxMessage message, bool tracing, CancellationToken cancellationToken)
    {
        // Claim: a new token; a stale copy (another processor claimed or completed it since our read) conflicts.
        // Claims count towards MaxAttempts too: a message that stops the process during its publish (no result is
        // ever recorded) must not be claimed forever.
        message.LockId = Guid.NewGuid();
        message.ClaimCount++;
        if (message.ClaimCount > _options.MaxAttempts)
        {
            message.LastError = $"Claimed {message.ClaimCount - 1} times without a recorded result (the processor stopped " +
                                "or the lease expired during the publish).";
            message.DeadLetteredAt = OutboxClock.Now(_timeProvider);
            message.LockedUntil = null;
            if (await TrySaveAsync(context, message, CancellationToken.None))
                _metrics?.RecordOutboxMessage(OutboxOutcome.DeadLettered, message.Type);
            return false;
        }

        message.LockedUntil = OutboxClock.Now(_timeProvider) + _options.LeaseDuration;
        if (!await TrySaveAsync(context, message, cancellationToken))
            return false;

        IIntegrationEvent integrationEvent;
        try
        {
            integrationEvent = Deserialize(message);
        }
        catch (Exception exception)
        {
            // Unknown type key or unreadable payload: no retry can fix it
            message.Attempts++;
            message.LastError = Describe(exception);
            message.DeadLetteredAt = OutboxClock.Now(_timeProvider);
            message.LockedUntil = null;
            if (await TrySaveAsync(context, message, CancellationToken.None))
                _metrics?.RecordOutboxMessage(OutboxOutcome.DeadLettered, message.Type);
            return false;
        }

        // Stored as UTC; some providers read DateTime back as Unspecified (SQL Server datetime2)
        var occurredAt = DateTime.SpecifyKind(message.OccurredAt, DateTimeKind.Utc);
        var envelope = new OutboxEnvelope(message.Id, message.Type, integrationEvent, occurredAt,
            message.CorrelationId, message.Attempts);
        var started = _timeProvider.GetTimestamp();
        using var activity = FSEntityFrameworkTracing.StartActivity(tracing, ActivityName);
        activity?.SetTag(FSEntityFrameworkMetrics.OutboxMessageTypeTag, message.Type);
        activity?.SetTag(FSEntityFrameworkMetrics.OutboxMessageIdTag, message.Id.ToString());

        Exception? failure = null;
        try
        {
            await publisher.PublishAsync(envelope, cancellationToken);
        }
        catch (OperationCanceledException cancelled) when (cancellationToken.IsCancellationRequested)
        {
            _metrics?.RecordOutboxPublishDuration(message.Type, _timeProvider.GetElapsedTime(started).TotalSeconds,
                FSEntityFrameworkTracing.ErrorType(cancelled));
            throw;
        }
        catch (Exception exception)
        {
            failure = exception;
            activity?.SetError(exception);
        }

        _metrics?.RecordOutboxPublishDuration(message.Type, _timeProvider.GetElapsedTime(started).TotalSeconds,
            failure == null ? null : FSEntityFrameworkTracing.ErrorType(failure));

        string outcome;
        // Released for the next run; on a retryable failure not before the retry delay
        message.LockedUntil = null;
        if (failure == null)
        {
            message.ProcessedAt = OutboxClock.Now(_timeProvider);
            outcome = OutboxOutcome.Published;
        }
        else
        {
            message.Attempts++;
            message.LastError = Describe(failure);
            if (message.Attempts >= _options.MaxAttempts)
            {
                message.DeadLetteredAt = OutboxClock.Now(_timeProvider);
                outcome = OutboxOutcome.DeadLettered;
            }
            else
            {
                var delay = RetryDelay(message.Attempts);
                if (delay > TimeSpan.Zero)
                    message.LockedUntil = OutboxClock.Now(_timeProvider) + delay;
                outcome = OutboxOutcome.Failed;
            }
        }

        // LockId stays, so a processor still holding an older copy cannot write it. The result is recorded even when
        // the caller cancels now: losing a success means publishing it again.
        if (!await TrySaveAsync(context, message, CancellationToken.None))
        {
            _metrics?.RecordOutboxMessage(OutboxOutcome.LeaseLost, message.Type);
            return false;
        }

        _metrics?.RecordOutboxMessage(outcome, message.Type);
        return failure == null;
    }

    private IIntegrationEvent Deserialize(OutboxMessage message)
    {
        var type = _typeResolver.ResolveType(message.Type);
        if (!typeof(IIntegrationEvent).IsAssignableFrom(type))
            throw new InvalidOperationException($"The outbox type key '{message.Type}' resolves to {type.FullName}, which is not an IIntegrationEvent.");

        return JsonSerializer.Deserialize(message.Payload, _options.JsonSerializerOptions.GetTypeInfo(type)) as IIntegrationEvent
               ?? throw new JsonException($"The payload of outbox message {message.Id} is null.");
    }

    /// <summary>
    /// Saves the change to <paramref name="message"/>; on a concurrency conflict (another processor owns the row now)
    /// detaches it and returns <see langword="false"/>.
    /// </summary>
    private static async Task<bool> TrySaveAsync(TContext context, OutboxMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            context.Entry(message).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>
    /// <see cref="OutboxOptions.RetryDelay"/> limited to 0 to <see cref="OutboxOptions.MaxRetryDelay"/>; a delegate that
    /// throws falls back to <see cref="OutboxOptions.DefaultRetryDelay"/>, so the failure is still recorded.
    /// </summary>
    private TimeSpan RetryDelay(int attempts)
    {
        TimeSpan delay;
        try
        {
            delay = _options.RetryDelay(attempts);
        }
        catch (Exception)
        {
            delay = OutboxOptions.DefaultRetryDelay(attempts);
        }

        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay > OutboxOptions.MaxRetryDelay ? OutboxOptions.MaxRetryDelay : delay;
    }

    /// <summary>Exception type and message only: no stack trace, no inner exceptions; cut to the column length.</summary>
    internal static string Describe(Exception exception)
    {
        var text = $"{FSEntityFrameworkTracing.ErrorType(exception)}: {exception.Message}";
        if (text.Length <= OutboxMessage.MaxErrorLength)
            return text;

        var length = OutboxMessage.MaxErrorLength;
        if (char.IsHighSurrogate(text[length - 1]))
            length--; // never cut a surrogate pair in half
        return text[..length];
    }
}

/// <summary>Values of <c>fs.efcore.outbox.outcome</c>.</summary>
internal static class OutboxOutcome
{
    public const string Published = "published";
    public const string Failed = "failed";
    public const string DeadLettered = "dead_lettered";
    public const string LeaseLost = "lease_lost";
}
