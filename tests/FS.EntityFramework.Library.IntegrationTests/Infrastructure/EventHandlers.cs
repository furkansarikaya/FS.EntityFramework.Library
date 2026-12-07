using FS.EntityFramework.Library.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.IntegrationTests.Infrastructure;

/// <summary>Records handled events in order. Registered as a singleton per host, never static.</summary>
public sealed class EventLog
{
    private readonly List<string> _entries = [];

    public IReadOnlyList<string> Entries
    {
        get { lock (_entries) return _entries.ToArray(); }
    }

    public void Add(string entry)
    {
        lock (_entries) _entries.Add(entry);
    }
}

/// <summary>
/// Records the event and whether the order row is already visible to another connection (a context from a new
/// scope), which tells when, relative to the save, the library dispatched the event.
/// </summary>
public sealed class OrderPlacedHandler(EventLog log, IServiceScopeFactory scopes) : IDomainEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var other = scope.ServiceProvider.GetRequiredService<IntegrationDbContext>();
        var visible = await other.Orders.AnyAsync(o => o.Id == domainEvent.OrderId, cancellationToken);
        log.Add($"placed:{domainEvent.Number}:row-visible={visible}");
    }
}

public sealed class OrderLineAddedHandler(EventLog log) : IDomainEventHandler<OrderLineAdded>
{
    public Task Handle(OrderLineAdded domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add($"line:{domainEvent.ItemId}x{domainEvent.Quantity}");
        return Task.CompletedTask;
    }
}

/// <summary>Fails after an await (the default dispatcher isolates handler failures).</summary>
public sealed class FailingOrderPlacedHandler : IDomainEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        throw new InvalidOperationException("handler failure");
    }
}

/// <summary>Post-save handler: records the event and whether another connection already sees the committed row.</summary>
public sealed class PostSaveOrderPlacedHandler(EventLog log, IServiceScopeFactory scopes) : IDomainEventPostSaveHandler<OrderPlaced>
{
    public async Task HandleAfterSave(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var other = scope.ServiceProvider.GetRequiredService<IntegrationDbContext>();
        var visible = await other.Orders.AnyAsync(o => o.Id == domainEvent.OrderId, cancellationToken);
        log.Add($"after:{domainEvent.Number}:row-visible={visible}");
    }
}
