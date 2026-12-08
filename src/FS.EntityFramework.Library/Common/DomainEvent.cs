namespace FS.EntityFramework.Library.Common;

/// <summary>
/// Base implementation for domain events
/// </summary>
/// <remarks>
/// <see cref="OccurredOn"/> is the moment the event was raised (constructed), not the moment it is dispatched,
/// which happens later during <c>SaveChangesAsync</c>. Domain events are created by domain code without
/// dependency injection, so the parameterless constructor reads <see cref="TimeProvider.System"/>; pass the
/// occurrence time to <see cref="DomainEvent(DateTime)"/> (for example from an injected
/// <see cref="TimeProvider"/>) to make it deterministic.
/// </remarks>
public abstract class DomainEvent : IDomainEvent
{
    /// <summary>
    /// Initializes a new instance of the DomainEvent class that occurred now, according to
    /// <see cref="TimeProvider.System"/> (UTC).
    /// </summary>
    protected DomainEvent()
        : this(TimeProvider.System.GetUtcNow())
    {
    }

    /// <summary>
    /// Initializes a new instance of the DomainEvent class that occurred at the given time.
    /// </summary>
    /// <param name="occurredOn">
    /// When the event occurred. A <see cref="DateTimeKind.Utc"/> value is stored as is, a
    /// <see cref="DateTimeKind.Local"/> value is converted to UTC, and a <see cref="DateTimeKind.Unspecified"/>
    /// value is treated as UTC. <see cref="EventId"/> is a version 7 GUID whose timestamp is this time.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="occurredOn"/> is before the Unix epoch (1970-01-01).</exception>
    protected DomainEvent(DateTime occurredOn)
        : this(new DateTimeOffset(ToUtc(occurredOn)))
    {
    }

    private DomainEvent(DateTimeOffset occurredOnUtc)
    {
        EventId = Guid.CreateVersion7(occurredOnUtc);
        OccurredOn = occurredOnUtc.UtcDateTime;
    }

    /// <summary>
    /// Gets the unique identifier of the event (a version 7 GUID that embeds <see cref="OccurredOn"/>).
    /// </summary>
    /// <remarks>
    /// <c>init</c> is public so System.Text.Json (reflection and source-generated contexts) restores it on
    /// deserialization, for example of an outbox payload. It can also be set by the application (an id coming from
    /// elsewhere, for idempotency); such a value is kept as is and need not embed <see cref="OccurredOn"/>.
    /// </remarks>
    public Guid EventId { get; init; }

    /// <summary>
    /// Gets the date and time (UTC) when the event occurred
    /// </summary>
    /// <remarks>
    /// <c>init</c> is public so System.Text.Json (reflection and source-generated contexts) restores it on
    /// deserialization, for example of an outbox payload. A value set this way is normalized like the constructor's
    /// (<see cref="DateTimeKind.Local"/> converted to UTC, <see cref="DateTimeKind.Unspecified"/> treated as UTC).
    /// </remarks>
    public DateTime OccurredOn { get => _occurredOn; init => _occurredOn = ToUtc(value); }

    private readonly DateTime _occurredOn;

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
