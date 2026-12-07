namespace FS.EntityFramework.Library.Events;

/// <summary>
/// Dispatch policies for domain events, set with <c>WithDomainEvents(options =&gt; ...)</c> or
/// <c>WithDispatchOptions(...)</c>. The defaults are the behavior of earlier versions: one dispatch pass, handlers of
/// one event in parallel in registration order, handler failures isolated.
/// </summary>
/// <remarks>
/// <para>
/// The instance is registered as a container-wide singleton: it applies to every context resolved from the container.
/// <see cref="MaxDispatchPasses"/> is applied by <c>DomainEventInterceptor</c> with any dispatcher; the other options
/// are applied by the default <see cref="DomainEventDispatcher"/> (a custom dispatcher can read them from DI).
/// </para>
/// </remarks>
public sealed class DomainEventDispatchOptions
{
    /// <summary>
    /// Runs the handlers of one event concurrently (default <see langword="true"/>). With <see langword="false"/> each
    /// handler finishes before the next one starts. Events are always dispatched one after the other.
    /// </summary>
    public bool RunHandlersInParallel { get; set; } = true;

    /// <summary>
    /// What a failing <see cref="IDomainEventHandler{TDomainEvent}"/> does (default
    /// <see cref="DomainEventHandlerErrorBehavior.Isolate"/>). Post-save handlers
    /// (<see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>) are always isolated: their save is already committed.
    /// </summary>
    public DomainEventHandlerErrorBehavior OnHandlerError { get; set; } = DomainEventHandlerErrorBehavior.Isolate;

    /// <summary>
    /// Runs the handlers of one event ordered by their full type name (ordinal) instead of registration order
    /// (default <see langword="false"/>). Mostly useful with <see cref="RunHandlersInParallel"/> off.
    /// </summary>
    public bool OrderHandlersByTypeName { get; set; }

    /// <summary>
    /// How many times one save collects and dispatches pending events (default 1, at least 1).
    /// </summary>
    /// <remarks>
    /// <para>
    /// With 1, events that handlers raise on tracked entities are dispatched by the next save, as in earlier versions.
    /// With more, the save collects again after each pass and dispatches the new events in the same save (in the same
    /// transaction, before the rows are written). When events are still pending after the last pass, the save throws
    /// <see cref="InvalidOperationException"/> (a handler cycle, or too few passes): nothing is written and the
    /// remaining events stay on their entities.
    /// </para>
    /// <para>
    /// The synchronous <c>SaveChanges()</c> applies the same passes, but the default dispatcher refuses (throws before
    /// anything is changed) any event that has a handler, so only a custom synchronous dispatcher can raise new events.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxDispatchPasses
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = 1;
}

/// <summary>What happens when a domain event handler throws.</summary>
public enum DomainEventHandlerErrorBehavior
{
    /// <summary>
    /// The failure is logged and counted (<c>fs.efcore.domain_event.handler.errors</c>); the other handlers and the save
    /// continue. The default.
    /// </summary>
    Isolate = 0,

    /// <summary>
    /// The exception propagates: <c>SaveChangesAsync()</c> throws it and nothing is written. Handlers that already
    /// started run to completion first; handlers that had not started do not run (with sequential handlers, the ones
    /// after the failing handler; with parallel handlers, the ones after a handler that throws before returning a task).
    /// The events dispatched in the failed save are not restored on their entities.
    /// </summary>
    Propagate = 1
}
