using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Attributes;

/// <summary>
/// Attribute to mark domain event handlers for automatic registration
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public class DomainEventHandlerAttribute : Attribute
{
    /// <summary>
    /// Gets or sets the service lifetime for this handler
    /// </summary>
    public ServiceLifetime ServiceLifetime { get; set; } = ServiceLifetime.Scoped;

    /// <summary>
    /// Gets or sets whether this handler should be registered
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the group the handler runs in (default 0; a handler without the attribute is in group 0). The
    /// default dispatcher runs the handlers of one event group by group, lowest <see cref="Order"/> first, and starts a
    /// group only when the previous one has finished. Inside a group the <c>DomainEventDispatchOptions</c> apply as
    /// before (parallel or sequential, registration or type-name order). With <c>OnHandlerError = Propagate</c> a failing
    /// group stops the later groups; with <c>Isolate</c> they still run. The value is read from the run-time type of the
    /// resolved handler (a decorator must carry the attribute itself) however the handler was registered, for
    /// <c>IDomainEventHandler&lt;T&gt;</c> and <c>IDomainEventPostSaveHandler&lt;T&gt;</c> alike. A custom dispatcher ignores it unless it reads it itself.
    /// </summary>
    public int Order { get; set; } = 0;
}
