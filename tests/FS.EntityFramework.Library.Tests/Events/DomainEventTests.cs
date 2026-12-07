using FS.EntityFramework.Library.Attributes;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.Tests.Events;

public sealed class DomainEventTests
{
    private static TestHarness DefaultHost(Action<IDomainEventsConfigurationBuilder>? handlers = null)
    {
        var host = TestHost.Build(b =>
        {
            var events = b.WithDomainEvents().UsingDefaultDispatcher();
            if (handlers == null)
                events.WithHandler<OrderPlaced, OrderPlacedHandler>().WithHandler<OrderLineAdded, OrderLineAddedHandler>();
            else
                handlers(events);
            events.Complete();
        });
        Seed.Products(host.FreshContext()); // order lines reference products 1 and 2
        return host;
    }

    private static Order PlacedOrder()
    {
        var order = new Order(Guid.Parse("00000000-0000-7000-8000-0000000000aa")) { Number = "E-1" };
        order.Place();
        order.AddLine(1, 2);
        order.AddLine(2, 3);
        return order;
    }

    [Fact]
    public async Task SaveChangesAsync_dispatches_events_in_raise_order_and_clears_them()
    {
        using var host = DefaultHost();
        var order = PlacedOrder();

        host.Db.Orders.Add(order);
        var saved = await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(3, saved); // order + two lines
        Assert.Equal(["placed:E-1", "line:1x2", "line:2x3"], host.Events.Entries);
        Assert.Empty(order.DomainEvents);
        Assert.Equal(4, order.Version); // 1 + one per raised event

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(3, host.Events.Entries.Count); // nothing dispatched twice
    }

    [Fact]
    public async Task Registering_the_same_handler_twice_runs_it_once()
    {
        using var host = TestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<OrderPlaced, OrderPlacedHandler>()
            .WithHandler<OrderPlaced, OrderPlacedHandler>().Complete());
        var order = new Order { Number = "once" };
        order.Place();
        host.Db.Orders.Add(order);

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["placed:once"], host.Events.Entries);
    }

    [Fact]
    public async Task Events_are_dispatched_one_after_another_in_raise_order()
    {
        // Deterministic gates, no waiting: the first handler blocks until the test releases it. Sequential dispatch
        // cannot start the next event's handler before that; a parallel dispatch would already have run them.
        var gate = new DispatchGate();
        using var host = DefaultHost();
        host.Root.GetRequiredService<GateHolder>().Gate = gate;
        host.Db.Orders.Add(PlacedOrder());

        var save = host.Db.SaveChangesAsync(Ct);
        await gate.Started.Task; // the first handler is running (completion source, not a timer)

        Assert.Equal(["placed-started"], host.Events.Entries); // no later event's handler ran
        Assert.False(save.IsCompleted);

        gate.Release.SetResult();
        await save;
        Assert.Equal(["placed-started", "placed:E-1", "line:1x2", "line:2x3"], host.Events.Entries);
    }

    [Fact]
    public async Task Handler_exceptions_are_isolated_and_do_not_fail_the_save()
    {
        using var host = DefaultHost(e => e
            .WithHandler<OrderPlaced, FailingSyncOrderPlacedHandler>()
            .WithHandler<OrderPlaced, FailingAsyncOrderPlacedHandler>()
            .WithHandler<OrderPlaced, OrderPlacedHandler>());
        var order = new Order { Number = "E-2" };
        order.Place();

        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["failing-async", "failing-sync", "placed:E-2"], host.Events.Entries.Order());
        Assert.Equal(1, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Fact]
    public async Task A_handler_that_cannot_be_resolved_is_isolated_like_a_failing_handler()
    {
        // Regression: GetServices ran outside the isolation, so a throwing handler constructor failed the save
        var logs = new LogCapture();
        using var host = TestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher().Complete(),
            services: s => s.AddSingleton<ILoggerProvider>(logs)
                .AddScoped<IDomainEventHandler<OrderPlaced>>(_ => throw new InvalidOperationException("handler constructor failed")));
        var order = new Order { Number = "E-R" };
        order.Place();

        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        var error = Assert.Single(logs.Errors<DomainEventDispatcher>());
        Assert.Equal("handler constructor failed", error.Exception!.GetBaseException().Message);
        Assert.Equal(1, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Fact]
    public async Task A_handler_that_cannot_be_resolved_skips_the_handlers_of_that_event_and_is_counted()
    {
        // Isolation policy: the container resolves an event's handlers together; a throwing constructor skips them
        // (logged, counted in handler.errors) and the save goes on
        var logs = new LogCapture();
        using var host = TestHost.Build(b => b.WithMetrics().WithDomainEvents().UsingDefaultDispatcher()
                .WithHandler<OrderPlaced, OrderPlacedHandler>()
                .Complete(),
            services: s => s.AddSingleton<ILoggerProvider>(logs)
                .AddScoped<IDomainEventHandler<OrderPlaced>>(_ => throw new InvalidOperationException("handler constructor failed")));
        using var metrics = new MetricsCollector(host.Root.GetRequiredService<FS.EntityFramework.Library.Diagnostics.FSEntityFrameworkMetrics>());
        var order = new Order { Number = "E-R2" };
        order.Place();

        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal("handler constructor failed", Assert.Single(logs.Errors<DomainEventDispatcher>()).Exception!.GetBaseException().Message);
        Assert.Empty(host.Events.Entries); // the resolvable handler of the same event is skipped too
        Assert.Equal(1, metrics.Sum("fs.efcore.domain_event.handler.errors",
            ("fs.efcore.handler.type", typeof(IDomainEventHandler<OrderPlaced>).FullName)));
        Assert.Equal(1, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Fact]
    public async Task Configured_propagation_aborts_save_on_handler_failure()
    {
        using var host = TestHost.Build(b => b.WithDomainEvents(options => options.OnHandlerError = DomainEventHandlerErrorBehavior.Propagate)
            .UsingDefaultDispatcher()
            .WithHandler<OrderPlaced, FailingSyncOrderPlacedHandler>()
            .Complete());
        var order = new Order { Number = "E-policy" };
        order.Place();
        host.Db.Orders.Add(order);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal("sync handler failure", exception.Message);
        Assert.Empty(await host.FreshContext().Orders.ToListAsync(Ct));
    }

    [Fact]
    public async Task Configured_handler_order_uses_full_type_name()
    {
        using var host = TestHost.Build(b => b.WithDomainEvents(options => options.OrderHandlersByTypeName = true)
            .UsingDefaultDispatcher()
            .WithHandler<OrderPlaced, ZOrderPlacedHandler>()
            .WithHandler<OrderPlaced, AOrderPlacedHandler>()
            .Complete());

        await host.Services.GetRequiredService<IDomainEventDispatcher>()
            .DispatchAsync(new OrderPlaced(Guid.Parse("00000000-0000-7000-8000-0000000000ab"), "E-order"), Ct);

        Assert.Equal(["A", "Z"], host.Events.Entries);
    }

    [Fact]
    public async Task By_default_the_handlers_of_one_event_run_one_after_another()
    {
        // Regression: handlers ran in parallel by default, so two scoped handlers could use the shared context at once
        using var host = TestHost.Build(b => b.WithDomainEvents()
            .UsingDefaultDispatcher()
            .WithHandler<OrderPlaced, SequentialOrderPlacedHandler>()
            .WithHandler<OrderPlaced, FollowingOrderPlacedHandler>()
            .Complete());
        var gate = new DispatchGate();
        host.Root.GetRequiredService<GateHolder>().Gate = gate;

        var dispatch = host.Services.GetRequiredService<IDomainEventDispatcher>()
            .DispatchAsync(new OrderPlaced(Guid.Parse("00000000-0000-7000-8000-0000000000ac"), "E-sequential"), Ct);
        await gate.Started.Task;
        Assert.Equal(["first-started"], host.Events.Entries);

        gate.Release.SetResult();
        await dispatch;
        Assert.Equal(["first-started", "first-finished", "second"], host.Events.Entries);
    }

    [Fact]
    public async Task Handler_failures_are_logged_as_errors_with_the_exception_the_handler_threw()
    {
        // Regression: failures went to Debug.WriteLine only (invisible in Release), and a synchronous throw reached the
        // log wrapped in a TargetInvocationException (MethodInfo.Invoke)
        var logs = new LogCapture();
        using var host = TestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
                .WithHandler<OrderPlaced, FailingSyncOrderPlacedHandler>()
                .WithHandler<OrderPlaced, FailingAsyncOrderPlacedHandler>()
                .Complete(),
            services: s => s.AddSingleton<ILoggerProvider>(logs));
        var order = new Order { Number = "E-3" };
        order.Place();

        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        var errors = logs.Errors<DomainEventDispatcher>();
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.IsType<InvalidOperationException>(e.Exception));
        Assert.Equal(["async handler failure", "sync handler failure"], errors.Select(e => e.Exception!.Message).Order());
        Assert.Contains(errors, e => e.Message.Contains(nameof(FailingSyncOrderPlacedHandler)) && e.Message.Contains(nameof(OrderPlaced)));
        Assert.Contains(errors, e => e.Message.Contains(nameof(FailingAsyncOrderPlacedHandler)));
        Assert.Equal(1, await host.FreshContext().Orders.CountAsync(Ct)); // still isolated: the save succeeded
    }

    [Fact]
    public async Task Sync_SaveChanges_with_a_handled_event_throws_saves_nothing_and_keeps_the_events()
    {
        using var host = DefaultHost();
        var order = PlacedOrder();
        host.Db.Orders.Add(order);

        var ex = Assert.Throws<InvalidOperationException>(() => host.Db.SaveChanges());

        Assert.Contains("'OrderPlaced' has an asynchronous handler ('OrderPlacedHandler')", ex.Message);
        Assert.Contains("Call SaveChangesAsync() instead", ex.Message);
        Assert.Equal(0, await host.FreshContext().Orders.CountAsync(Ct));
        Assert.Equal(3, order.DomainEvents.Count);
        Assert.Empty(host.Events.Entries);

        Assert.Equal(3, await host.Db.SaveChangesAsync(Ct));
        Assert.Equal(["placed:E-1", "line:1x2", "line:2x3"], host.Events.Entries);
        Assert.Empty(order.DomainEvents);
    }

    [Fact]
    public void Sync_SaveChanges_succeeds_with_unhandled_events_or_none()
    {
        using var host = DefaultHost();
        var shipment = new Shipment();
        shipment.Ping();

        host.Db.Shipments.Add(shipment);
        Assert.Equal(1, host.Db.SaveChanges());
        Assert.Empty(shipment.DomainEvents);

        shipment.Label = "x";
        Assert.Equal(1, host.Db.SaveChanges());
    }

    [Fact]
    public async Task Custom_dispatcher_without_sync_support_rejects_sync_SaveChanges()
    {
        using var host = TestHost.Build(b => b.WithDomainEvents().UsingCustomDispatcher<RecordingDispatcher>().Complete());
        var order = new Order { Number = "C" };
        order.Place();
        host.Db.Orders.Add(order);

        var ex = Assert.Throws<InvalidOperationException>(() => host.Db.SaveChanges());
        Assert.StartsWith("RecordingDispatcher does not support synchronous dispatch", ex.Message);
        Assert.Contains("with 1 pending domain event(s)", ex.Message);

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["custom:OrderPlaced"], host.Events.Entries);
        var info = host.Services.GetRequiredService<IDomainEventsConfigurationInfo>();
        Assert.Equal("RecordingDispatcher", info.DispatcherType);
        Assert.True(info.IsExplicitChoice);
    }

    [Fact]
    public void Configuration_records_the_dispatcher_and_the_registered_clock_time()
    {
        using var host = DefaultHost();

        var info = host.Services.GetRequiredService<IDomainEventsConfigurationInfo>();

        Assert.Equal("DefaultDispatcher", info.DispatcherType);
        Assert.Equal(TestHost.Start.UtcDateTime, info.ConfiguredAt);
        Assert.Equal(DateTimeKind.Utc, info.ConfiguredAt.Kind);
    }

    [Fact]
    public void Configuration_builder_rejects_incomplete_or_duplicate_dispatchers()
    {
        var builder = new ServiceCollection().AddFSEntityFramework<TestDbContext>();

        var incomplete = Assert.Throws<InvalidOperationException>(() => builder.WithDomainEvents().Complete());
        Assert.StartsWith("Domain events configuration is incomplete.", incomplete.Message);

        var noDispatcher = builder.WithDomainEvents();
        Assert.Same(builder, noDispatcher.Builder);
        Assert.StartsWith("Domain event dispatcher has not been configured.",
            Assert.Throws<InvalidOperationException>(() => noDispatcher.WithHandler<OrderPlaced, OrderPlacedHandler>()).Message);
        Assert.Throws<InvalidOperationException>(() => noDispatcher.WithAutoHandlerDiscovery());
        Assert.Throws<InvalidOperationException>(() => noDispatcher.WithAutoHandlerDiscovery(typeof(Order).Assembly));
        Assert.Throws<InvalidOperationException>(() => noDispatcher.WithAutoHandlerDiscovery(typeof(Order).Assembly, typeof(Order).Assembly));
        Assert.Throws<InvalidOperationException>(() => noDispatcher.WithAutoHandlerDiscoveryFromTypes(typeof(Order)));
        Assert.Throws<InvalidOperationException>(() => noDispatcher.WithAttributeBasedDiscovery(typeof(Order).Assembly));
        Assert.Throws<InvalidOperationException>(() => noDispatcher.WithCustomHandlerDiscovery(typeof(Order).Assembly));

        var twice = builder.WithDomainEvents().UsingDefaultDispatcher();
        Assert.StartsWith("Domain event dispatcher has already been configured.",
            Assert.Throws<InvalidOperationException>(() => twice.UsingDefaultDispatcher()).Message);
        Assert.Throws<InvalidOperationException>(() => twice.UsingCustomDispatcher<RecordingDispatcher>());
    }

    private static Type[] HandlersFor<TEvent>(IServiceCollection services) where TEvent : IDomainEvent =>
        services.Where(d => d.ServiceType == typeof(IDomainEventHandler<TEvent>))
            .Select(d => d.ImplementationType!)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public void Handler_discovery_variants_register_handlers_from_the_given_assemblies()
    {
        var assembly = typeof(DomainEventTests).Assembly;
        Type[] placedHandlers =
        [
            typeof(AOrderPlacedHandler), typeof(ChainingOrderPlacedHandler), typeof(CyclingOrderPlacedHandler),
            typeof(FailingAsyncOrderPlacedHandler), typeof(FailingSyncOrderPlacedHandler), typeof(FollowingOrderPlacedHandler),
            typeof(OrderPlacedHandler), typeof(SequentialOrderPlacedHandler), typeof(ZOrderPlacedHandler)
        ];

        IServiceCollection Discover(Action<IDomainEventsConfigurationBuilder> discover)
        {
            var services = new ServiceCollection();
            var events = services.AddFSEntityFramework<TestDbContext>().WithDomainEvents().UsingDefaultDispatcher();
            discover(events);
            events.Complete();
            return services;
        }

        Assert.Equal(placedHandlers, HandlersFor<OrderPlaced>(Discover(e => e.WithAutoHandlerDiscovery(assembly))));
        Assert.Equal(placedHandlers, HandlersFor<OrderPlaced>(Discover(e => e.WithAutoHandlerDiscovery(assembly, typeof(DomainEvent).Assembly))));
        Assert.Equal(placedHandlers, HandlersFor<OrderPlaced>(Discover(e => e.WithAutoHandlerDiscoveryFromTypes(typeof(Order), typeof(EventLog)))));
        Assert.Equal(placedHandlers, HandlersFor<OrderPlaced>(Discover(e => e.WithAutoHandlerDiscovery())));

        var custom = Discover(e => e.WithCustomHandlerDiscovery(assembly, t => t.Name.StartsWith("Failing"), ServiceLifetime.Transient));
        Assert.Equal([typeof(FailingAsyncOrderPlacedHandler), typeof(FailingSyncOrderPlacedHandler)], HandlersFor<OrderPlaced>(custom));
        Assert.All(custom.Where(d => d.ServiceType == typeof(IDomainEventHandler<OrderPlaced>)), d => Assert.Equal(ServiceLifetime.Transient, d.Lifetime));
        Assert.Equal(placedHandlers, HandlersFor<OrderPlaced>(Discover(e => e.WithCustomHandlerDiscovery(assembly))));

        var attributed = Discover(e => e.WithAttributeBasedDiscovery(assembly));
        Assert.Empty(HandlersFor<OrderPlaced>(attributed));
        var trail = attributed.Single(d => d.ServiceType == typeof(IDomainEventHandler<AuditTrailRecorded>));
        Assert.Equal(typeof(AttributedTrailHandler), trail.ImplementationType);
        Assert.Equal(ServiceLifetime.Transient, trail.Lifetime);
        var postSave = attributed.Single(d => d.ServiceType == typeof(IDomainEventPostSaveHandler<AuditTrailRecorded>));
        Assert.Equal(typeof(AttributedPostSaveTrailHandler), postSave.ImplementationType);
    }

    [Fact]
    public void Service_collection_extensions_register_dispatchers_and_handlers()
    {
        var services = new ServiceCollection().AddDomainEvents();
        Assert.Contains(services, d => d.ServiceType == typeof(IDomainEventDispatcher) && d.ImplementationType == typeof(DomainEventDispatcher));
        Assert.Contains(services, d => d.ServiceType == typeof(DomainEventInterceptor));
        Assert.Contains(services, d => d.ServiceType == typeof(TimeProvider));

        var custom = new ServiceCollection().AddDomainEvents<RecordingDispatcher>();
        Assert.Contains(custom, d => d.ServiceType == typeof(IDomainEventDispatcher) && d.ImplementationType == typeof(RecordingDispatcher));

        var containing = new ServiceCollection().AddDomainEventHandlersFromAssemblyContaining<DomainEventTests>();
        Assert.Contains(typeof(OrderPlacedHandler), HandlersFor<OrderPlaced>(containing));
    }

    [Fact]
    public void Decorated_handler_registration_wraps_every_handler_through_the_container()
    {
        var assembly = typeof(DomainEventTests).Assembly;
        var services = new ServiceCollection().AddSingleton(new EventLog()).AddSingleton(new GateHolder());
        services.AddDomainEventHandlersWithDecorator(assembly, typeof(HandlerDecorator<>));
        using var provider = services.BuildServiceProvider();
        var decorated = provider.GetServices<IDomainEventHandler<OrderPlaced>>()
            .Select(d => Assert.IsType<HandlerDecorator<OrderPlaced>>(d).Inner.GetType())
            .OrderBy(t => t.Name, StringComparer.Ordinal);

        Assert.Equal(
        [
            typeof(AOrderPlacedHandler), typeof(ChainingOrderPlacedHandler), typeof(CyclingOrderPlacedHandler),
            typeof(FailingAsyncOrderPlacedHandler), typeof(FailingSyncOrderPlacedHandler), typeof(FollowingOrderPlacedHandler),
            typeof(OrderPlacedHandler), typeof(SequentialOrderPlacedHandler), typeof(ZOrderPlacedHandler)
        ], decorated);
        Assert.Contains(services, d => d.ServiceType == typeof(OrderPlacedHandler));

        var plain = new ServiceCollection().AddDomainEventHandlersWithDecorator(assembly);
        Assert.Equal(9, HandlersFor<OrderPlaced>(plain).Length);
    }

    [Fact]
    public async Task Dispatcher_handles_single_events_and_validates_its_arguments()
    {
        using var host = DefaultHost();
        var dispatcher = host.Services.GetRequiredService<IDomainEventDispatcher>();

        await dispatcher.DispatchAsync(new OrderPlaced(Guid.Empty, "single"), Ct);
        await dispatcher.DispatchAsync(new ShipmentPinged(), Ct); // no handler
        dispatcher.Dispatch([new ShipmentPinged()]);

        Assert.Equal(["placed:single"], host.Events.Entries);
        Assert.Throws<ArgumentNullException>(() => new DomainEventDispatcher(null!));
        Assert.Throws<ArgumentNullException>(() => dispatcher.Dispatch(null!));
    }

    [Fact]
    public async Task Interceptor_without_dispatcher_leaves_events_pending()
    {
        // The dispatching interceptor without a registered dispatcher (WithDomainEvents() would register one)
        using var host = TestHost.Build(services: s => s.AddScoped<DomainEventInterceptor>());
        var interceptorContext = host.Db;
        var order = new Order { Number = "N" };
        order.Place();

        interceptorContext.Orders.Add(order);
        await interceptorContext.SaveChangesAsync(Ct);
        interceptorContext.SaveChanges();

        Assert.Single(order.DomainEvents);
    }

    [Fact]
    public void Domain_event_time_is_normalized_to_utc_and_matches_the_event_id()
    {
        var utc = new DateTime(2031, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var unspecified = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);
        var local = utc.ToLocalTime();

        foreach (var input in new[] { utc, unspecified, local })
        {
            var domainEvent = new FixedTimeEvent(input);
            Assert.Equal(utc, domainEvent.OccurredOn);
            Assert.Equal(DateTimeKind.Utc, domainEvent.OccurredOn.Kind);
            Assert.Equal(7, domainEvent.EventId.Version);
            Assert.Equal(new DateTimeOffset(utc).ToUnixTimeMilliseconds(), IdGeneration.IdGenerationTests.V7Millis(domainEvent.EventId));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedTimeEvent(new DateTime(1969, 12, 31, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(DateTimeKind.Utc, new ShipmentPinged().OccurredOn.Kind);
        Assert.NotEqual(new ShipmentPinged().EventId, new ShipmentPinged().EventId);
    }

    [Fact]
    public async Task DomainUnitOfWork_dispatches_registered_aggregate_events_once()
    {
        using var host = TestHost.Build(b =>
        {
            b.WithDomainEvents().UsingDefaultDispatcher().WithHandler<OrderPlaced, OrderPlacedHandler>().Complete();
            b.WithDomainDrivenDesign().WithRepository<Order, Guid>().Complete();
        });
        var unitOfWork = (FS.EntityFramework.Library.Infrastructure.DomainUnitOfWork)host.Services.GetRequiredService<IDomainUnitOfWork>();
        var order = new Order { Number = "D-1" };
        order.Place();
        await host.Services.GetRequiredService<IDomainRepository<Order, Guid>>().AddAsync(order, Ct);

        unitOfWork.RegisterAggregate(order);
        unitOfWork.RegisterAggregate(order);
        await unitOfWork.SaveChangesAsync(Ct);

        // Regression: the interceptor already dispatched the events during the save; the unit of work dispatched
        // the copies it had collected before the save a second time.
        Assert.Equal(["placed:D-1"], host.Events.Entries);
        Assert.Empty(order.DomainEvents);
    }

    [Fact]
    public async Task DomainUnitOfWork_without_the_interceptor_dispatches_after_saving()
    {
        using var host = TestHost.Build(b => b.WithDomainDrivenDesign().Complete(), s => s
            .AddScoped<IDomainEventDispatcher, DomainEventDispatcher>()
            .AddScoped<IDomainEventHandler<OrderPlaced>, OrderPlacedHandler>());
        var unitOfWork = (FS.EntityFramework.Library.Infrastructure.DomainUnitOfWork)host.Services.GetRequiredService<IDomainUnitOfWork>();
        var order = new Order { Number = "D-2" };
        order.Place();
        var withoutEvents = new Order { Number = "D-3" };
        host.Db.Orders.AddRange(order, withoutEvents);

        unitOfWork.RegisterAggregate(order);
        unitOfWork.RegisterAggregate(withoutEvents);
        Assert.Equal(2, await unitOfWork.SaveChangesAsync(Ct));

        Assert.Equal(["placed:D-2"], host.Events.Entries);
        Assert.Empty(order.DomainEvents);
        Assert.Equal(0, await unitOfWork.SaveChangesAsync(Ct));
        Assert.Single(host.Events.Entries);
    }

    [Fact]
    public async Task DomainUnitOfWork_passes_the_cancellation_token_to_every_transaction_call()
    {
        // Regression: BeginTransactionAsync, CommitTransactionAsync and RollbackTransactionAsync took a token and
        // dropped it
        using var host = TestHost.Build(b => b.WithDomainDrivenDesign().Complete());
        var unitOfWork = host.Services.GetRequiredService<IDomainUnitOfWork>();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unitOfWork.BeginTransactionAsync(canceled.Token));
        Assert.Null(host.Db.Database.CurrentTransaction);

        await unitOfWork.BeginTransactionAsync(Ct);
        host.Db.Orders.Add(new Order { Number = "C-1" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unitOfWork.CommitTransactionAsync(canceled.Token));
        Assert.Null(host.Db.Database.CurrentTransaction);

        await unitOfWork.BeginTransactionAsync(Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unitOfWork.RollbackTransactionAsync(canceled.Token));
        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(0, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Fact]
    public async Task DomainUnitOfWork_passes_transactions_through_and_disposes_once()
    {
        using var host = TestHost.Build(b => b.WithDomainDrivenDesign().Complete());
        var unitOfWork = host.Services.GetRequiredService<IDomainUnitOfWork>();

        await unitOfWork.BeginTransactionAsync(Ct);
        host.Db.Orders.Add(new Order { Number = "T-1" });
        await unitOfWork.SaveChangesAsync(Ct);
        await unitOfWork.RollbackTransactionAsync(Ct);
        await unitOfWork.BeginTransactionAsync(Ct);
        host.Db.Orders.Add(new Order { Number = "T-2" });
        await unitOfWork.SaveChangesAsync(Ct);
        await unitOfWork.CommitTransactionAsync(Ct);

        Assert.Equal(["T-2"], await host.FreshContext().Orders.Select(o => o.Number).ToListAsync(Ct));
        unitOfWork.Dispose();
        unitOfWork.Dispose();

        // Regression: it disposed the injected (scoped) IUnitOfWork and so its DbContext, under the other services
        Assert.Equal(1, await host.UnitOfWork.GetRepository<Order, Guid>().CountAsync(cancellationToken: Ct));
        Assert.Equal(1, await host.Db.Orders.CountAsync(Ct));
    }
}

public sealed class AuditTrailRecorded : DomainEvent;

[DomainEventHandler(ServiceLifetime = ServiceLifetime.Transient, Order = 1)]
public sealed class AttributedTrailHandler : IDomainEventHandler<AuditTrailRecorded>
{
    public Task Handle(AuditTrailRecorded domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

[DomainEventHandler(ServiceLifetime = ServiceLifetime.Transient)]
public sealed class AttributedPostSaveTrailHandler : IDomainEventPostSaveHandler<AuditTrailRecorded>
{
    public Task HandleAfterSave(AuditTrailRecorded domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

[DomainEventHandler(IsEnabled = false)]
public sealed class DisabledTrailHandler : IDomainEventHandler<AuditTrailRecorded>
{
    public Task Handle(AuditTrailRecorded domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Not a handler itself: wraps whatever handler the decorated registration resolves.</summary>
public sealed class HandlerDecorator<T>(IDomainEventHandler<T> inner) : IDomainEventHandler<T> where T : IDomainEvent
{
    public IDomainEventHandler<T> Inner { get; } = inner;
    public Task Handle(T domainEvent, CancellationToken cancellationToken = default) => Inner.Handle(domainEvent, cancellationToken);
}
