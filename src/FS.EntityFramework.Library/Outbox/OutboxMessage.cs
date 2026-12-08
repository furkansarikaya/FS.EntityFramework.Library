namespace FS.EntityFramework.Library.Outbox;

/// <summary>
/// One integration event written by the save that raised it (same context, same transaction). Map it with
/// <c>modelBuilder.ApplyOutbox()</c>. All times are UTC, truncated to whole microseconds (the finest precision every
/// supported provider stores).
/// </summary>
public sealed class OutboxMessage
{
    /// <summary>Maximum length of <see cref="Type"/> (the registered type key).</summary>
    public const int MaxTypeLength = 256;

    /// <summary>Maximum length of <see cref="LastError"/>; longer descriptions are cut.</summary>
    public const int MaxErrorLength = 2000;

    /// <summary>Message identifier (GUID v7), also the idempotency key handed to the publisher.</summary>
    public Guid Id { get; set; }

    /// <summary>The stable type key of the event (<see cref="OutboxOptions.RegisterType{TEvent}"/>).</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>The event serialized with System.Text.Json (<see cref="OutboxOptions.JsonSerializerOptions"/>).</summary>
    public string Payload { get; set; } = string.Empty;

    /// <summary>
    /// When the save wrote the message, from the registered <see cref="TimeProvider"/>. Strictly increasing per
    /// <see cref="TimeProvider"/> instance (process), so it orders the messages of one process in the order they were
    /// written, also within one save.
    /// </summary>
    public DateTime OccurredAt { get; set; }

    /// <summary>When the publisher succeeded; <see langword="null"/> while pending.</summary>
    public DateTime? ProcessedAt { get; set; }

    /// <summary>Number of failed publish attempts.</summary>
    public int Attempts { get; set; }

    /// <summary>
    /// The last failure: exception type and message, without stack trace or inner exceptions, cut to
    /// <see cref="MaxErrorLength"/> characters.
    /// </summary>
    public string? LastError { get; set; }

    /// <summary>Correlation identifier from <see cref="IIntegrationEvent.CorrelationId"/>.</summary>
    public Guid? CorrelationId { get; set; }

    /// <summary>
    /// When the message was given up: after <see cref="OutboxOptions.MaxAttempts"/> failed attempts, or at once when its
    /// type key cannot be resolved or its payload cannot be deserialized. Dead-lettered messages are never published.
    /// </summary>
    public DateTime? DeadLetteredAt { get; set; }

    /// <summary>
    /// Number of claims (publish attempts started). Counts towards <see cref="OutboxOptions.MaxAttempts"/> like
    /// <see cref="Attempts"/>, so a message whose publish never records a result (it stops the process, or always
    /// outlives its lease) is dead-lettered instead of being claimed forever.
    /// </summary>
    public int ClaimCount { get; set; }

    /// <summary>
    /// "Not available before": no processor takes the message until this time. Set to the end of the lease when a
    /// processor claims the message, and to the retry time (<see cref="OutboxOptions.RetryDelay"/>) after a failed
    /// publish; <see langword="null"/> when the message is available.
    /// </summary>
    public DateTime? LockedUntil { get; set; }

    /// <summary>
    /// Concurrency token: a new value for every claim, kept by the claimant's later writes. A processor whose stale
    /// copy carries another value cannot claim or complete the message.
    /// </summary>
    public Guid? LockId { get; set; }
}
