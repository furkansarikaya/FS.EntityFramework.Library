using System.Reflection;
using System.Reflection.Emit;
using FS.EntityFramework.Library.Attributes;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.Extensions.DependencyInjection;
using AttributeRegistration = FS.EntityFramework.Library.Attributes.DomainEventExtensions;

namespace FS.EntityFramework.Library.Tests.Events;

/// <summary>
/// Handler registration: open generic handlers, decorators and duplicate registrations. The open generic handlers live
/// in a dynamic assembly (<see cref="OpenGenericHandlers"/>): placed in this assembly, every assembly-wide discovery
/// in other tests would register them for every event.
/// </summary>
public sealed class HandlerRegistrationTests
{
    private static Order PlacedOrder(string number)
    {
        var order = new Order(Guid.Parse("00000000-0000-7000-8000-0000000000d1")) { Number = number };
        order.Place();
        return order;
    }

    private static ServiceDescriptor[] Registrations(IServiceCollection services, Type serviceType) =>
        services.Where(d => d.ServiceType == serviceType).ToArray();

    [Fact]
    public async Task Assembly_scanning_registers_open_generic_handlers_that_the_container_closes_per_event()
    {
        // Regression: an open generic handler was registered as IDomainEventHandler<T> (an open service type with a
        // closed-looking shape), so building the container threw
        using var host = TestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithAutoHandlerDiscovery(OpenGenericHandlers.Assembly)
            .WithHandler<OrderPlaced, OrderPlacedHandler>()
            .Complete());
        host.Db.Orders.Add(PlacedOrder("G-1"));

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["open-after-save:OrderPlaced", "open:OrderPlaced", "placed:G-1"],
            host.Events.Entries.Order(StringComparer.Ordinal).ToArray()); // the pair handler is not registered
        Assert.DoesNotContain(host.Events.Entries, e => e.StartsWith("pair", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_scanning_entry_point_registers_open_generic_handlers_and_skips_other_open_shapes()
    {
        var assembly = OpenGenericHandlers.Assembly;
        IServiceCollection[] scanned =
        [
            new ServiceCollection().AddDomainEventHandlersFromAssembly(assembly),
            new ServiceCollection().AddDomainEventHandlers(assembly, serviceLifetime: ServiceLifetime.Transient),
            AttributeRegistration.AddAttributedDomainEventHandlers(new ServiceCollection(), assembly),
            new ServiceCollection().AddDomainEventHandlersWithDecorator(assembly),
            new ServiceCollection().AddDomainEventHandlersWithDecorator(assembly, typeof(HandlerDecorator<>))
        ];

        foreach (var services in scanned)
        {
            var handler = Assert.Single(services, d => d.ServiceType == typeof(IDomainEventHandler<>));
            Assert.Equal("LoggingHandler`1", handler.ImplementationType!.Name); // PairHandler<T0, T1> is skipped

            services.AddSingleton(new EventLog());
            using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            using var scope = provider.CreateScope();
            var closed = Assert.Single(scope.ServiceProvider.GetServices<IDomainEventHandler<OrderPlaced>>());
            Assert.Equal("LoggingHandler`1", closed.GetType().GetGenericTypeDefinition().Name); // open ones are not decorated
        }

        // The decorator overload registers pre-save handlers only; the others register the open post-save handler too
        Assert.Equal(typeof(IDomainEventPostSaveHandler<>),
            Assert.Single(scanned[0], d => d.ServiceType == typeof(IDomainEventPostSaveHandler<>)).ServiceType);
        Assert.Equal(ServiceLifetime.Transient, scanned[1].Single(d => d.ServiceType == typeof(IDomainEventHandler<>)).Lifetime);
        Assert.Single(scanned[2], d => d.ServiceType == typeof(IDomainEventPostSaveHandler<>));
    }

    [Fact]
    public void A_handler_registered_explicitly_and_by_discovery_is_resolved_once()
    {
        // Regression: services.Add registered the same handler once per call, so it ran once per registration
        using var host = TestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<OrderPlaced, OrderPlacedHandler>()
            .WithAutoHandlerDiscovery(typeof(HandlerRegistrationTests).Assembly)
            .WithCustomHandlerDiscovery(typeof(HandlerRegistrationTests).Assembly, t => t == typeof(OrderPlacedHandler))
            .WithAttributeBasedDiscovery(typeof(HandlerRegistrationTests).Assembly)
            .WithHandler<OrderPlaced, OrderPlacedHandler>()
            .WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>()
            .WithPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>()
            .Complete());

        var services = host.Services;
        Assert.Single(services.GetServices<IDomainEventHandler<OrderPlaced>>().OfType<OrderPlacedHandler>());
        Assert.Single(services.GetServices<IDomainEventPostSaveHandler<OrderPlaced>>().OfType<PostSaveOrderPlacedHandler>());
        Assert.Single(services.GetServices<IDomainEventHandler<AuditTrailRecorded>>().OfType<AttributedTrailHandler>());
    }

    [Fact]
    public void Service_collection_registration_methods_skip_handlers_already_registered()
    {
        var services = new ServiceCollection();
        services.AddDomainEventHandler<OrderPlaced, OrderPlacedHandler>();
        services.AddDomainEventHandlersFromAssemblyContaining<HandlerRegistrationTests>();
        services.AddDomainEventHandlers(typeof(HandlerRegistrationTests).Assembly);
        services.AddDomainEventHandler<OrderPlaced, OrderPlacedHandler>();
        services.AddDomainEventPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>();
        services.AddDomainEventPostSaveHandler<OrderPlaced, PostSaveOrderPlacedHandler>();
        AttributeRegistration.AddAttributedDomainEventHandlers(services, typeof(HandlerRegistrationTests).Assembly);
        AttributeRegistration.AddAttributedDomainEventHandlers(services, typeof(HandlerRegistrationTests).Assembly);

        Assert.Single(Registrations(services, typeof(IDomainEventHandler<OrderPlaced>)), d => d.ImplementationType == typeof(OrderPlacedHandler));
        Assert.Single(Registrations(services, typeof(IDomainEventPostSaveHandler<OrderPlaced>)), d => d.ImplementationType == typeof(PostSaveOrderPlacedHandler));
        Assert.Single(Registrations(services, typeof(IDomainEventHandler<AuditTrailRecorded>)), d => d.ImplementationType == typeof(AttributedTrailHandler));
        Assert.Single(Registrations(services, typeof(IDomainEventPostSaveHandler<AuditTrailRecorded>)), d => d.ImplementationType == typeof(AttributedPostSaveTrailHandler));
    }

    [Fact]
    public void Attribute_discovery_registers_post_save_handlers()
    {
        // Regression: [DomainEventHandler] post-save handlers were ignored by attribute discovery
        using var host = TestHost.Build(b => b.WithDomainEvents().UsingDefaultDispatcher()
            .WithAttributeBasedDiscovery(typeof(HandlerRegistrationTests).Assembly)
            .Complete());

        var handler = Assert.Single(host.Services.GetServices<IDomainEventPostSaveHandler<AuditTrailRecorded>>());
        Assert.IsType<AttributedPostSaveTrailHandler>(handler);
    }

    [Fact]
    public async Task An_open_generic_decorator_wraps_each_handler_when_resolved_from_the_container()
    {
        var services = new ServiceCollection().AddSingleton(new EventLog()).AddSingleton(new GateHolder());
        services.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, typeof(RecordingDecorator<>));
        services.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, typeof(RecordingDecorator<>)); // no-op
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();

        var placed = scope.ServiceProvider.GetServices<IDomainEventHandler<OrderPlaced>>().ToArray();
        Assert.Equal(9, placed.Length);
        Assert.All(placed, h => Assert.IsType<RecordingDecorator<OrderPlaced>>(h));
        var handler = placed.Single(h => ((RecordingDecorator<OrderPlaced>)h).Inner is OrderPlacedHandler);
        await handler.Handle(new OrderPlaced(Guid.Empty, "D-1"), Ct);

        Assert.Equal(["decorated:OrderPlaced", "placed:D-1"], provider.GetRequiredService<EventLog>().Entries);
        Assert.All(scope.ServiceProvider.GetServices<IDomainEventHandler<OrderLineAdded>>(),
            h => Assert.IsType<RecordingDecorator<OrderLineAdded>>(h));
    }

    [Fact]
    public void A_closed_decorator_wraps_its_own_event_only_and_leaves_other_handlers_working()
    {
        // Regression: a closed decorator was applied to every handler, so the handlers of other events failed to resolve
        var services = new ServiceCollection().AddSingleton(new EventLog()).AddSingleton(new GateHolder());
        services.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, typeof(RecordingDecorator<OrderPlaced>));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        Assert.All(scope.ServiceProvider.GetServices<IDomainEventHandler<OrderPlaced>>(), h => Assert.IsType<RecordingDecorator<OrderPlaced>>(h));
        var lineHandlers = scope.ServiceProvider.GetServices<IDomainEventHandler<OrderLineAdded>>().ToArray();
        Assert.NotEmpty(lineHandlers);
        Assert.DoesNotContain(lineHandlers, h => h.GetType().IsGenericType && h.GetType().GetGenericTypeDefinition() == typeof(RecordingDecorator<>));
    }

    [Fact]
    public void A_second_decorator_wraps_the_decorated_handler()
    {
        var services = new ServiceCollection().AddSingleton(new EventLog()).AddSingleton(new GateHolder());
        services.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, typeof(HandlerDecorator<>));
        services.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, typeof(RecordingDecorator<>));
        services.AddDomainEventHandler<OrderPlaced, OrderPlacedHandler>(); // already registered (decorated): skipped
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var placed = scope.ServiceProvider.GetServices<IDomainEventHandler<OrderPlaced>>().ToArray();
        Assert.Equal(9, placed.Length);
        Assert.Contains(placed, h => h is RecordingDecorator<OrderPlaced> { Inner: HandlerDecorator<OrderPlaced> { Inner: OrderPlacedHandler } });
    }

    [Theory]
    [InlineData(typeof(OrderPlacedHandler))]           // not a decorator: no constructor taking the inner handler
    [InlineData(typeof(NotAHandlerDecorator))]         // does not implement the handler interface
    [InlineData(typeof(TwoParameterDecorator<,>))]     // open generic, but not for its only type parameter
    [InlineData(typeof(AbstractDecorator<>))]          // abstract
    public void Unusable_decorators_are_rejected_at_registration(Type decoratorType)
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<ArgumentException>(() =>
            services.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, decoratorType));

        Assert.Equal("decoratorType", ex.ParamName);
        Assert.Empty(services); // nothing registered
    }

    [Fact]
    public async Task Decorated_handlers_keep_their_order_groups_and_type_name_order()
    {
        // Regression: the dispatcher read [DomainEventHandler(Order)] and the type name from the decorator, so every
        // decorated handler fell into group 0 and type-name order compared identical decorator names
        using var host = TestHost.Build(b => b.WithDomainEvents(o => o.OrderHandlersByTypeName = true).UsingDefaultDispatcher().Complete(),
            s => s.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, typeof(RecordingDecorator<>)));
        var handlers = host.Services.GetServices<IDomainEventHandler<DecoratedOrderProbe>>().ToArray();
        Assert.All(handlers, h => Assert.IsType<RecordingDecorator<DecoratedOrderProbe>>(h));

        await host.Services.GetRequiredService<IDomainEventDispatcher>().DispatchAsync(new DecoratedOrderProbe(), Ct);

        // Late (Order 5) after the group 0 handlers, which run by type name: Aaa before Zzz (declared, so registered, first)
        Assert.Equal(["probe:Aaa", "probe:Zzz", "probe:Late"],
            host.Events.Entries.Where(e => e.StartsWith("probe:", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public void A_partially_closed_generic_decorator_is_rejected()
    {
        var open = typeof(TwoParameterDecorator<,>);
        var partial = open.MakeGenericType(typeof(OrderPlaced), open.GetGenericArguments()[1]);

        Assert.Throws<ArgumentException>(() =>
            new ServiceCollection().AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, partial));
    }

    [Fact]
    public void A_handler_registered_before_is_replaced_by_its_decorated_registration()
    {
        var services = new ServiceCollection().AddSingleton(new EventLog()).AddSingleton(new GateHolder());
        services.AddDomainEventHandler<OrderPlaced, OrderPlacedHandler>();
        services.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, typeof(HandlerDecorator<>));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var placed = scope.ServiceProvider.GetServices<IDomainEventHandler<OrderPlaced>>().ToArray();
        Assert.Single(placed, h => h is HandlerDecorator<OrderPlaced> { Inner: OrderPlacedHandler });
        Assert.DoesNotContain(placed, h => h is OrderPlacedHandler);
    }

    [Fact]
    public void An_open_generic_decorator_whose_constraint_excludes_an_event_leaves_that_handler_undecorated()
    {
        var services = new ServiceCollection().AddSingleton(new EventLog()).AddSingleton(new GateHolder());
        services.AddDomainEventHandlersWithDecorator(typeof(HandlerRegistrationTests).Assembly, typeof(ConstrainedDecorator<>));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<ConstrainedDecorator<DecoratedProbe>>(
            Assert.Single(scope.ServiceProvider.GetServices<IDomainEventHandler<DecoratedProbe>>()));
        Assert.IsType<UndecoratedProbeHandler>(Assert.Single(scope.ServiceProvider.GetServices<IDomainEventHandler<UndecoratedProbe>>()));
    }
}

public sealed class DecoratedOrderProbe() : DomainEvent(TestHost.Start.UtcDateTime);

[DomainEventHandler(Order = 5)]
public sealed class LateDecoratedProbeHandler(EventLog log) : IDomainEventHandler<DecoratedOrderProbe>
{
    public Task Handle(DecoratedOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("probe:Late");
        return Task.CompletedTask;
    }
}

public sealed class ZzzDecoratedProbeHandler(EventLog log) : IDomainEventHandler<DecoratedOrderProbe>
{
    public Task Handle(DecoratedOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("probe:Zzz");
        return Task.CompletedTask;
    }
}

public sealed class AaaDecoratedProbeHandler(EventLog log) : IDomainEventHandler<DecoratedOrderProbe>
{
    public Task Handle(DecoratedOrderProbe domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("probe:Aaa");
        return Task.CompletedTask;
    }
}

/// <summary>Records the event type, then calls the inner handler. Discovery skips it: it takes the interface it implements.</summary>
public sealed class RecordingDecorator<T>(IDomainEventHandler<T> inner, EventLog log) : IDomainEventHandler<T> where T : IDomainEvent
{
    public IDomainEventHandler<T> Inner { get; } = inner;

    public Task Handle(T domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add($"decorated:{typeof(T).Name}");
        return Inner.Handle(domainEvent, cancellationToken);
    }
}

public interface IDecoratable;

/// <summary>Events of these tests only, so that assembly-wide handler discovery in other tests does not see them.</summary>
public sealed class DecoratedProbe() : DomainEvent(TestHost.Start.UtcDateTime), IDecoratable;

public sealed class UndecoratedProbe() : DomainEvent(TestHost.Start.UtcDateTime);

public sealed class DecoratedProbeHandler : IDomainEventHandler<DecoratedProbe>
{
    public Task Handle(DecoratedProbe domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class UndecoratedProbeHandler : IDomainEventHandler<UndecoratedProbe>
{
    public Task Handle(UndecoratedProbe domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Constrained to IDecoratable events: the handlers of other events stay undecorated.</summary>
public sealed class ConstrainedDecorator<T>(IDomainEventHandler<T> inner) : IDomainEventHandler<T> where T : IDomainEvent, IDecoratable
{
    public Task Handle(T domainEvent, CancellationToken cancellationToken = default) => inner.Handle(domainEvent, cancellationToken);
}

public sealed class NotAHandlerDecorator(IDomainEventHandler<OrderPlaced> inner)
{
    public IDomainEventHandler<OrderPlaced> Inner { get; } = inner;
}

public sealed class TwoParameterDecorator<T, TOther>(IDomainEventHandler<T> inner) : IDomainEventHandler<T> where T : IDomainEvent
{
    public TOther? Other { get; set; }
    public Task Handle(T domainEvent, CancellationToken cancellationToken = default) => inner.Handle(domainEvent, cancellationToken);
}

public abstract class AbstractDecorator<T>(IDomainEventHandler<T> inner) : IDomainEventHandler<T> where T : IDomainEvent
{
    public Task Handle(T domainEvent, CancellationToken cancellationToken = default) => inner.Handle(domainEvent, cancellationToken);
}

/// <summary>
/// A dynamic assembly with open generic handlers, built once: <c>LoggingHandler&lt;T&gt; : IDomainEventHandler&lt;T&gt;</c>
/// and <c>LoggingPostSaveHandler&lt;T&gt; : IDomainEventPostSaveHandler&lt;T&gt;</c> (supported), and
/// <c>PairHandler&lt;T0, T1&gt; : IDomainEventHandler&lt;T0&gt;</c> (a shape the container cannot close, skipped). All
/// are marked <c>[DomainEventHandler]</c>, take <see cref="EventLog"/> and log <c>"&lt;prefix&gt;:&lt;event type name&gt;"</c>.
/// </summary>
public static class OpenGenericHandlers
{
    public static Assembly Assembly { get; } = Create();

    private static Assembly Create()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("FS.EntityFramework.Library.Tests.OpenGenericHandlers"), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("OpenGenericHandlers");
        Define(module, "LoggingHandler", typeof(IDomainEventHandler<>), "Handle", "open", arity: 1);
        Define(module, "LoggingPostSaveHandler", typeof(IDomainEventPostSaveHandler<>), "HandleAfterSave", "open-after-save", arity: 1);
        Define(module, "PairHandler", typeof(IDomainEventHandler<>), "Handle", "pair", arity: 2);
        return assembly;
    }

    private static void Define(ModuleBuilder module, string name, Type contractDefinition, string methodName, string prefix, int arity)
    {
        var type = module.DefineType($"{name}`{arity}", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        var parameters = type.DefineGenericParameters(Enumerable.Range(0, arity).Select(i => $"T{i}").ToArray());
        foreach (var parameter in parameters)
            parameter.SetInterfaceConstraints(typeof(IDomainEvent));
        var eventType = parameters[0];
        var contract = contractDefinition.MakeGenericType(eventType);
        type.AddInterfaceImplementation(contract);
        type.SetCustomAttribute(new CustomAttributeBuilder(typeof(DomainEventHandlerAttribute).GetConstructor(Type.EmptyTypes)!, []));

        var self = type.MakeGenericType(parameters.Cast<Type>().ToArray());
        var logField = type.DefineField("_log", typeof(EventLog), FieldAttributes.Private | FieldAttributes.InitOnly);
        var log = TypeBuilder.GetField(self, logField);

        var constructor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, [typeof(EventLog)]);
        var il = constructor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, log);
        il.Emit(OpCodes.Ret);

        var method = type.DefineMethod(methodName,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot | MethodAttributes.HideBySig,
            typeof(Task), [eventType, typeof(CancellationToken)]);
        il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, log);
        il.Emit(OpCodes.Ldstr, prefix + ":");
        il.Emit(OpCodes.Ldtoken, eventType);
        il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!);
        il.Emit(OpCodes.Callvirt, typeof(MemberInfo).GetProperty(nameof(MemberInfo.Name))!.GetMethod!);
        il.Emit(OpCodes.Call, typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])!);
        il.Emit(OpCodes.Callvirt, typeof(EventLog).GetMethod(nameof(EventLog.Add))!);
        il.Emit(OpCodes.Call, typeof(Task).GetProperty(nameof(Task.CompletedTask))!.GetMethod!);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(method, TypeBuilder.GetMethod(contract, contractDefinition.GetMethod(methodName)!));

        type.CreateType();
    }
}
