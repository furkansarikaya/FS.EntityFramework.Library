namespace FS.EntityFramework.Library.Outbox;

/// <summary>
/// Sends outbox messages to the application's transport (message broker, HTTP endpoint, ...). Implemented and
/// registered by the application; <see cref="OutboxProcessor{TContext}"/> resolves it from a new scope per run.
/// </summary>
/// <remarks>
/// Delivery is at least once: a message is published again when the processor cannot record the success (a crash or a
/// failed save after <see cref="PublishAsync"/> returned, or a lease that expired during the publish). Make the
/// publisher and the consumers idempotent, for example by deduplicating on <see cref="OutboxEnvelope.MessageId"/>.
/// </remarks>
public interface IOutboxPublisher
{
    /// <summary>Publishes one message. Throw to report a failure; the message is retried on a later run.</summary>
    /// <param name="envelope">The deserialized event and its message metadata.</param>
    /// <param name="cancellationToken">The token passed to <see cref="OutboxProcessor{TContext}.ProcessPendingAsync"/>.</param>
    /// <returns>A task that completes when the transport accepted the message.</returns>
    ValueTask PublishAsync(OutboxEnvelope envelope, CancellationToken cancellationToken);
}

/// <summary>An outbox message handed to <see cref="IOutboxPublisher"/>.</summary>
/// <param name="MessageId">The message identifier; stable across retries, use it to deduplicate.</param>
/// <param name="Type">The stable type key.</param>
/// <param name="Message">The deserialized integration event.</param>
/// <param name="OccurredAt">When the save wrote the message (UTC).</param>
/// <param name="CorrelationId">The event's correlation identifier, if any.</param>
/// <param name="Attempts">Failed attempts before this one (0 on the first attempt).</param>
public sealed record OutboxEnvelope(
    Guid MessageId,
    string Type,
    IIntegrationEvent Message,
    DateTime OccurredAt,
    Guid? CorrelationId,
    int Attempts);
