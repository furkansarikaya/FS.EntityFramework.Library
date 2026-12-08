using FS.EntityFramework.Library.Common;

namespace FS.EntityFramework.Library.Outbox;

/// <summary>
/// A domain event that also leaves the process: with <c>WithOutbox()</c>, every pending integration event of a tracked
/// entity is serialized into an <see cref="OutboxMessage"/> row in the same <c>SaveChanges</c> as the business changes,
/// and published later by <see cref="OutboxProcessor{TContext}"/>.
/// </summary>
/// <remarks>
/// An integration event is an <see cref="IDomainEvent"/>, so aggregates raise it with the existing API
/// (<c>RaiseDomainEvent</c>/<c>AddDomainEvent</c>), and with <c>WithDomainEvents()</c> its in-process handlers run
/// during the save like those of any domain event. Being written to the outbox does not depend on handlers: the outbox
/// takes the events before the domain event interceptor clears them, plus those that handlers raise during the
/// dispatch. Every integration event type needs a stable type key (<see cref="OutboxOptions.RegisterType{TEvent}"/>).
/// </remarks>
public interface IIntegrationEvent : IDomainEvent
{
    /// <summary>
    /// Optional correlation identifier, stored in <see cref="OutboxMessage.CorrelationId"/> and passed to the publisher
    /// in <see cref="OutboxEnvelope.CorrelationId"/>. <see langword="null"/> unless the event implements it.
    /// </summary>
    Guid? CorrelationId => null;
}
