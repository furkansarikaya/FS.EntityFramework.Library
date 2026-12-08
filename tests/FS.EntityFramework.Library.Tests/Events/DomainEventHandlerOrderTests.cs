using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Attributes;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Events;

/// <summary>An event of these tests only, so that assembly-wide handler discovery in other tests does not see them.</summary>
public sealed class HandlerOrderProbe() : DomainEvent(TestHost.Start.UtcDateTime);

[DomainEventHandler(Order = 0)]
public sealed class GroupZeroHandler(EventLog log, GateHolder holder) : IDomainEventHandler<HandlerOrderProbe>
{
    public async Task Handle(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("0-started");
        if (holder.Gate is { } gate)
        {
            gate.Started.SetResult();
            await gate.Release.Task;
        }

        log.Add("0-finished");
    }
}

[DomainEventHandler(Order = 1)]
public sealed class GroupOneHandler(EventLog log) : IDomainEventHandler<HandlerOrderProbe>
{
    public Task Handle(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("1");
        return Task.CompletedTask;
    }
}

[DomainEventHandler(Order = 2)]
public sealed class GroupTwoHandler(EventLog log) : IDomainEventHandler<HandlerOrderProbe>
{
    public Task Handle(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("2");
        return Task.CompletedTask;
    }
}

/// <summary>Group 1 like <see cref="GroupOneHandler"/>; waits on the gate.</summary>
[DomainEventHandler(Order = 1)]
public sealed class GatedGroupOneHandler(EventLog log, GateHolder holder) : IDomainEventHandler<HandlerOrderProbe>
{
    public async Task Handle(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("1-started");
        var gate = holder.Gate!;
        gate.Started.SetResult();
        await gate.Release.Task.WaitAsync(cancellationToken);
        log.Add("1-finished");
    }
}

/// <summary>Group 1; releases the gate the other group 1 handler waits on.</summary>
[DomainEventHandler(Order = 1)]
public sealed class ReleasingGroupOneHandler(EventLog log, GateHolder holder) : IDomainEventHandler<HandlerOrderProbe>
{
    public Task Handle(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("1-releasing");
        holder.Gate!.Release.SetResult();
        return Task.CompletedTask;
    }
}

[DomainEventHandler(Order = 0)]
public sealed class FailingGroupZeroHandler(EventLog log) : IDomainEventHandler<HandlerOrderProbe>
{
    public async Task Handle(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        log.Add("0-failing");
        throw new InvalidOperationException("group 0 failed");
    }
}

/// <summary>Order 1 with a name that sorts first: the order wins over the type name.</summary>
[DomainEventHandler(Order = 1)]
public sealed class AaaGroupOneHandler(EventLog log) : IDomainEventHandler<HandlerOrderProbe>
{
    public Task Handle(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("Aaa:1");
        return Task.CompletedTask;
    }
}

[DomainEventHandler(Order = 1)]
public sealed class PostSaveGroupOneHandler(EventLog log) : IDomainEventPostSaveHandler<HandlerOrderProbe>
{
    public Task HandleAfterSave(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("after:1");
        return Task.CompletedTask;
    }
}

[DomainEventHandler(Order = -1)]
public sealed class PostSaveEarlyHandler(EventLog log) : IDomainEventPostSaveHandler<HandlerOrderProbe>
{
    public Task HandleAfterSave(HandlerOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("after:-1");
        return Task.CompletedTask;
    }
}

/// <summary><c>[DomainEventHandler(Order = n)]</c>: handler groups, run one after the other.</summary>
public sealed class DomainEventHandlerOrderTests
{
    private static readonly HandlerOrderProbe Placed = new();

    private static TestHarness Host(Action<IDomainEventsConfigurationBuilder> handlers, Action<DomainEventDispatchOptions>? options = null) =>
        TestHost.Build(b =>
        {
            var events = (options == null ? b.WithDomainEvents() : b.WithDomainEvents(options)).UsingDefaultDispatcher();
            handlers(events);
            events.Complete();
        });

    private static Task Dispatch(TestHarness host) =>
        host.Services.GetRequiredService<IDomainEventDispatcher>().DispatchAsync(Placed, Ct);

    [Fact]
    public async Task Groups_run_in_ascending_order_and_a_group_starts_after_the_previous_one_finished()
    {
        using var host = Host(e => e.WithHandler<HandlerOrderProbe, GroupTwoHandler>()
            .WithHandler<HandlerOrderProbe, GroupZeroHandler>()
            .WithHandler<HandlerOrderProbe, GroupOneHandler>());
        var gate = new DispatchGate();
        host.Root.GetRequiredService<GateHolder>().Gate = gate;

        var dispatch = Dispatch(host);
        await gate.Started.Task;
        Assert.Equal(["0-started"], host.Events.Entries); // groups 1 and 2 wait for group 0
        Assert.False(dispatch.IsCompleted);

        gate.Release.SetResult();
        await dispatch;
        Assert.Equal(["0-started", "0-finished", "1", "2"], host.Events.Entries);
    }

    [Fact(Timeout = 60_000)] // guards against a hang only: run one after the other, the first handler would wait forever
    public async Task With_parallel_handlers_the_handlers_of_one_group_run_concurrently()
    {
        // Both in group 1: the first waits for the gate that only the second one opens
        using var host = Host(e => e.WithHandler<HandlerOrderProbe, GatedGroupOneHandler>()
            .WithHandler<HandlerOrderProbe, ReleasingGroupOneHandler>()
            .WithHandler<HandlerOrderProbe, GroupTwoHandler>(), o => o.RunHandlersInParallel = true);
        host.Root.GetRequiredService<GateHolder>().Gate = new DispatchGate();

        await host.Services.GetRequiredService<IDomainEventDispatcher>().DispatchAsync(Placed, TestContext.Current.CancellationToken);

        Assert.Equal(["1-started", "1-releasing", "1-finished", "2"], host.Events.Entries);
    }

    [Fact]
    public async Task By_default_the_handlers_of_one_group_run_one_after_another()
    {
        // Both in group 1: the second handler starts only after the first one finished
        using var host = Host(e => e.WithHandler<HandlerOrderProbe, GatedGroupOneHandler>()
            .WithHandler<HandlerOrderProbe, GroupOneHandler>());
        var gate = new DispatchGate();
        host.Root.GetRequiredService<GateHolder>().Gate = gate;

        var dispatch = Dispatch(host);
        await gate.Started.Task;
        Assert.Equal(["1-started"], host.Events.Entries);

        gate.Release.SetResult();
        await dispatch;
        Assert.Equal(["1-started", "1-finished", "1"], host.Events.Entries);
    }

    [Fact]
    public async Task Type_name_order_applies_inside_a_group_only()
    {
        using var host = Host(e => e.WithHandler<HandlerOrderProbe, GroupTwoHandler>()
                .WithHandler<HandlerOrderProbe, GroupOneHandler>()
                .WithHandler<HandlerOrderProbe, AaaGroupOneHandler>(),
            o => o.OrderHandlersByTypeName = true);

        await Dispatch(host);

        Assert.Equal(["Aaa:1", "1", "2"], host.Events.Entries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_Propagate_a_failing_group_stops_the_later_groups(bool parallel)
    {
        using var host = Host(e => e.WithHandler<HandlerOrderProbe, GroupOneHandler>().WithHandler<HandlerOrderProbe, FailingGroupZeroHandler>(),
            o =>
            {
                o.OnHandlerError = DomainEventHandlerErrorBehavior.Propagate;
                o.RunHandlersInParallel = parallel;
            });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Dispatch(host));

        Assert.Equal("group 0 failed", error.Message);
        Assert.Equal(["0-failing"], host.Events.Entries);
    }

    [Fact]
    public async Task With_Isolate_the_later_groups_still_run()
    {
        using var host = Host(e => e.WithHandler<HandlerOrderProbe, GroupOneHandler>().WithHandler<HandlerOrderProbe, FailingGroupZeroHandler>());

        await Dispatch(host);

        Assert.Equal(["0-failing", "1"], host.Events.Entries);
    }

    [Fact]
    public async Task Post_save_handlers_run_in_groups_too()
    {
        using var host = Host(e => e.WithPostSaveHandler<HandlerOrderProbe, PostSaveGroupOneHandler>()
            .WithPostSaveHandler<HandlerOrderProbe, PostSaveEarlyHandler>());

        await host.Services.GetRequiredService<IDomainEventDispatcher>().DispatchAfterSaveAsync([Placed], Ct);

        Assert.Equal(["after:-1", "after:1"], host.Events.Entries);
    }
}
