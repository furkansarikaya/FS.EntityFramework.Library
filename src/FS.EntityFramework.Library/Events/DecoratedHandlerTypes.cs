using System.Runtime.CompilerServices;

namespace FS.EntityFramework.Library.Events;

/// <summary>
/// The handler type behind each decorator instance created by <c>AddDomainEventHandlersWithDecorator</c>, so the
/// dispatcher reads <see cref="Attributes.DomainEventHandlerAttribute.Order"/> and the type-name order from the decorated
/// handler, not from the decorator. Keyed by instance (weak): decorators and their scopes stay collectable.
/// </summary>
internal static class DecoratedHandlerTypes
{
    private static readonly ConditionalWeakTable<object, Type> HandlerTypes = new();

    /// <summary>Records that <paramref name="decorator"/> wraps a handler of type <paramref name="handlerType"/>.</summary>
    public static void Bind(object decorator, Type handlerType) => HandlerTypes.AddOrUpdate(decorator, handlerType);

    /// <summary>The decorated handler type of <paramref name="handler"/>, or its own type when it is not a decorator.</summary>
    public static Type Of(object handler) => HandlerTypes.TryGetValue(handler, out var type) ? type : handler.GetType();
}
