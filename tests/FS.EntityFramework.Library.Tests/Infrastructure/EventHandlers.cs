using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>Records handled events in order. Registered as a singleton per harness, never static.</summary>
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
/// Logs the order number. When the test set a <see cref="DispatchGate"/>, it logs that it started, signals it and
/// waits for the test to release it first (no timers).
/// </summary>
public sealed class OrderPlacedHandler(EventLog log, GateHolder? holder = null) : IDomainEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        if (holder?.Gate is { } gate)
        {
            log.Add("placed-started");
            gate.Started.SetResult();
            await gate.Release.Task;
        }
        else
        {
            await Task.Yield();
        }

        log.Add($"placed:{domainEvent.Number}");
    }
}

public sealed class OrderLineAddedHandler(EventLog log) : IDomainEventHandler<OrderLineAdded>
{
    public Task Handle(OrderLineAdded domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add($"line:{domainEvent.ProductId}x{domainEvent.Quantity}");
        return Task.CompletedTask;
    }
}

public sealed class ShipmentShippedHandler(EventLog log) : IDomainEventHandler<ShipmentShipped>
{
    public Task Handle(ShipmentShipped domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("shipped");
        return Task.CompletedTask;
    }
}

/// <summary>Fails asynchronously (after an await).</summary>
public sealed class FailingAsyncOrderPlacedHandler(EventLog log) : IDomainEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        log.Add("failing-async");
        throw new InvalidOperationException("async handler failure");
    }
}

/// <summary>Fails synchronously (before returning a task).</summary>
public sealed class FailingSyncOrderPlacedHandler(EventLog log) : IDomainEventHandler<OrderPlaced>
{
    public Task Handle(OrderPlaced domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("failing-sync");
        throw new InvalidOperationException("sync handler failure");
    }
}

/// <summary>"Takes" 250 ms of virtual time: advances the fake clock instead of waiting.</summary>
public sealed class SlowShipmentShippedHandler(TimeProvider time) : IDomainEventHandler<ShipmentShipped>
{
    public static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(250);

    public Task Handle(ShipmentShipped domainEvent, CancellationToken cancellationToken = default)
    {
        ((FakeTimeProvider)time).Advance(Duration);
        return Task.CompletedTask;
    }
}

/// <summary>A custom dispatcher written against 10.x: it does not override the synchronous Dispatch.</summary>
public sealed class RecordingDispatcher(EventLog log) : IDomainEventDispatcher
{
    public Task DispatchAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("custom:" + domainEvent.GetType().Name);
        return Task.CompletedTask;
    }

    public async Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
    {
        foreach (var domainEvent in domainEvents)
            await DispatchAsync(domainEvent, cancellationToken);
    }
}

/// <summary>Two completion sources that let a test hold the first handler of a dispatch (no timers).</summary>
public sealed class DispatchGate
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Singleton slot for the gate of the current test's container.</summary>
public sealed class GateHolder
{
    public DispatchGate? Gate { get; set; }
}
