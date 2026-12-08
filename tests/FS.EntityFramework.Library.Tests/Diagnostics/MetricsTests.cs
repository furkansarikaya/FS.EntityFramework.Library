using System.Diagnostics.Metrics;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Diagnostics;

public sealed class MetricsTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build(b => b
        .WithMetrics()
        .WithAudit().UsingStaticUser("m")
        .WithGuidV7()
        .WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<ShipmentShipped, SlowShipmentShippedHandler>()
            .WithHandler<OrderPlaced, FailingSyncOrderPlacedHandler>()
            .WithHandler<OrderPlaced, FailingAsyncOrderPlacedHandler>()
            .Complete());

    private readonly MetricsCollector _metrics;

    public MetricsTests() => _metrics = new MetricsCollector(_host.Root.GetRequiredService<FSEntityFrameworkMetrics>());

    public void Dispose()
    {
        _metrics.Dispose();
        _host.Dispose();
    }

    [Fact]
    public void Meter_name_and_version_come_from_the_assembly()
    {
        Assert.Equal("FS.EntityFramework.Library", _metrics.Meter.Name);
        Assert.Equal(FSEntityFrameworkMetrics.MeterName, _metrics.Meter.Name);
        Assert.Matches(@"^11\.\d+\.\d+", _metrics.Meter.Version);
        Assert.DoesNotContain("+", _metrics.Meter.Version);
    }

    [Fact]
    public async Task Repository_and_unit_of_work_operations_are_counted()
    {
        var unitOfWork = _host.UnitOfWork;
        var products = unitOfWork.GetRepository<Product, int>();
        _ = unitOfWork.GetRepository<Product, int>();

        await products.AddAsync(new Product { Id = 1, Name = "a" }, cancellationToken: Ct);
        await products.BulkInsertAsync([new Product { Id = 2, Name = "b" }], cancellationToken: Ct);
        await unitOfWork.SaveChangesAsync(Ct);
        var alpha = await products.GetByIdAsync(1, cancellationToken: Ct);
        await products.UpdateAsync(alpha!, cancellationToken: Ct);
        await products.DeleteAsync(alpha!, cancellationToken: Ct);
        await products.BulkDeleteAsync(p => p.Id == 2, cancellationToken: Ct);
        await unitOfWork.SaveChangesAsync(Ct);
        await unitOfWork.BeginTransactionAsync(Ct);
        await unitOfWork.RollbackTransactionAsync(Ct);
        await unitOfWork.BeginTransactionAsync(Ct);
        await unitOfWork.CommitTransactionAsync(Ct);

        foreach (var operation in new[] { "add", "bulk_insert", "update", "delete", "bulk_delete" })
        {
            Assert.Equal(1, _metrics.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", operation)));
            Assert.Single(_metrics.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", operation)));
        }
        Assert.Equal(1, _metrics.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", "get_by_id")));
        Assert.Equal(3, _metrics.Sum("fs.efcore.unit_of_work.save_changes", ("fs.efcore.status", "success"))); // two saves + the one CommitTransactionAsync makes
        Assert.Equal(1, _metrics.Sum("fs.efcore.unit_of_work.repository_cache.misses"));
        Assert.Equal(1, _metrics.Sum("fs.efcore.unit_of_work.repository_cache.hits"));
        Assert.Equal(2, _metrics.Sum("fs.efcore.unit_of_work.transactions", ("fs.efcore.transaction.operation", "begin")));
        Assert.Equal(1, _metrics.Sum("fs.efcore.unit_of_work.transactions", ("fs.efcore.transaction.operation", "commit")));
        Assert.Equal(1, _metrics.Sum("fs.efcore.unit_of_work.transactions", ("fs.efcore.transaction.operation", "rollback")));
        Assert.Equal(2, _metrics.Sum("fs.efcore.audit.entities", ("fs.efcore.entity.state", "added")));
        Assert.Equal(2, _metrics.Sum("fs.efcore.audit.entities", ("fs.efcore.entity.state", "deleted")));
    }

    [Fact]
    public async Task Set_based_repository_operations_are_measured_individually()
    {
        Seed.Products(_host.Db);
        var products = _host.UnitOfWork.GetRepository<Product, int>();
        await products.SoftDeleteWhereAsync(p => p.Id == 1, Ct);
        await products.RestoreWhereAsync(p => p.Id == 4, Ct);
        await products.PurgeDeletedAsync(cancellationToken: Ct);
        await products.ExecuteDeleteWhereAsync(p => p.Id == 2, Ct);
        await products.ExecuteUpdateWhereAsync(p => p.Id == 3,
            setters => setters.SetProperty(p => p.Stock, p => p.Stock + 1), cancellationToken: Ct);

        foreach (var operation in new[] { "soft_delete_where", "restore_where", "purge_deleted", "execute_delete_where", "execute_update_where" })
            Assert.Equal(1, _metrics.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", operation)));
    }

    [Fact]
    public async Task Stream_operation_is_measured_from_enumeration_start_to_completion()
    {
        Seed.NumberedProducts(_host.Db, 3);
        var products = _host.UnitOfWork.GetRepository<Product, int>();
        var time = _host.Time;
        var stream = products.StreamAsync(cancellationToken: Ct);
        Assert.Empty(_metrics.Get("fs.efcore.repository.operations", ("fs.efcore.operation", "stream")));

        await foreach (var _ in stream.WithCancellation(Ct))
        {
            Assert.Empty(_metrics.Get("fs.efcore.repository.operations", ("fs.efcore.operation", "stream")));
            time.Advance(TimeSpan.FromMilliseconds(100)); // the consumer's time between rows is part of the operation
        }

        Assert.Equal(1, _metrics.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", "stream")));
        var duration = Assert.Single(_metrics.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", "stream")));
        Assert.Equal(0.3, duration.Value, 6);
        Assert.False(duration.Tags.ContainsKey("error.type"));
    }

    [Fact]
    public async Task An_abandoned_stream_is_measured_once_without_error()
    {
        Seed.NumberedProducts(_host.Db, 3);
        var products = _host.UnitOfWork.GetRepository<Product, int>();

        await foreach (var _ in products.StreamAsync(cancellationToken: Ct))
            break;

        var duration = Assert.Single(_metrics.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", "stream")));
        Assert.False(duration.Tags.ContainsKey("error.type"));
        Assert.Empty(_metrics.Get("fs.efcore.repository.operation.errors"));
    }

    [Fact]
    public async Task A_canceled_stream_is_measured_as_an_error()
    {
        Seed.NumberedProducts(_host.Db, 3);
        var products = _host.UnitOfWork.GetRepository<Product, int>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in products.StreamAsync(cancellationToken: cancellation.Token))
                await cancellation.CancelAsync();
        });

        var duration = Assert.Single(_metrics.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", "stream")));
        Assert.NotNull(duration.Tags.GetValueOrDefault("error.type"));
        Assert.Single(_metrics.Get("fs.efcore.repository.operation.errors", ("fs.efcore.operation", "stream")));
    }

    [Fact]
    public async Task Soft_delete_metric_does_not_count_entities_that_end_up_hard_deleted()
    {
        // Nit: a LineRemark (ISoftDelete) removed explicitly together with its plain OrderLine is converted in the
        // explicit pass, then cascaded to Deleted again by the line and hard-deleted; it was counted as soft-deleted
        var db = _host.Db;
        FS.EntityFramework.Library.Tests.Specifications.DomainRepositoryTests.SeedOrders(db);
        var line = await db.OrderLines.OrderBy(l => l.Id).FirstAsync(Ct);
        line.Remarks.Add(new LineRemark { Text = "r" });
        await db.SaveChangesAsync(Ct);
        var order = await db.Orders.SingleAsync(o => o.Id == line.OrderId, Ct);

        db.Remove(line.Remarks[0]);
        db.Remove(line);
        db.Remove(order);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, _metrics.Sum("fs.efcore.audit.entities", ("fs.efcore.entity.state", "deleted"))); // the order only
        Assert.Equal(0, await _host.FreshContext().Set<LineRemark>().IgnoreQueryFilters().CountAsync(Ct));
    }

    [Fact]
    public async Task Failures_are_counted_as_failures_and_errors()
    {
        var unitOfWork = _host.UnitOfWork;
        var products = unitOfWork.GetRepository<Product, int>();
        await products.AddAsync(new Product { Id = 1, Name = "a" }, saveChanges: true, Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            products.AddAsync(new Product { Id = 1, Name = "duplicate" }, cancellationToken: Ct));
        _host.Db.ChangeTracker.Clear();
        _host.Db.Add(new Product { Id = 1, Name = "duplicate" });
        await Assert.ThrowsAsync<DbUpdateException>(() => unitOfWork.SaveChangesAsync(Ct));
        await Assert.ThrowsAsync<DbUpdateException>(() => unitOfWork.SaveChangesAsync(Ct));

        Assert.Equal(1, _metrics.Sum("fs.efcore.repository.operation.errors", ("fs.efcore.operation", "add"), ("error.type", "System.InvalidOperationException")));
        Assert.Equal(2, _metrics.Sum("fs.efcore.unit_of_work.save_changes", ("fs.efcore.status", "failure")));
    }

    [Fact]
    public async Task Durations_come_from_the_TimeProvider()
    {
        var shipments = _host.UnitOfWork.GetRepository<Shipment, Guid>();
        var shipment = new Shipment();
        shipment.Ship();

        await shipments.AddAsync(shipment, saveChanges: true, Ct); // the handler advances the fake clock by 250 ms

        var dispatch = Assert.Single(_metrics.Get("fs.efcore.domain_event.dispatch.duration", ("fs.efcore.event.type", typeof(ShipmentShipped).FullName)));
        Assert.Equal(SlowShipmentShippedHandler.Duration.TotalSeconds, dispatch.Value);
        var add = Assert.Single(_metrics.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", "add")));
        Assert.Equal(SlowShipmentShippedHandler.Duration.TotalSeconds, add.Value);
        Assert.Equal(1, _metrics.Sum("fs.efcore.domain_event.dispatches", ("fs.efcore.event.type", typeof(ShipmentShipped).FullName)));
        Assert.Equal(7, shipment.Id.Version);
        // assigned at Add() by the value generator, which records the key once (the save interceptor then sees a key)
        Assert.Equal(1, _metrics.Sum("fs.efcore.id_generation.generated", ("fs.efcore.key.type", "System.Guid")));
    }

    [Fact]
    public async Task Handler_errors_are_counted_per_handler_and_sync_dispatch_counts_unhandled_events()
    {
        var order = new Order { Number = "M" };
        order.Place();
        _host.Db.Orders.Add(order);
        await _host.Db.SaveChangesAsync(Ct);

        var shipment = new Shipment();
        shipment.Ping();
        _host.Db.Shipments.Add(shipment);
        _host.Db.SaveChanges();

        Assert.Equal(1, _metrics.Sum("fs.efcore.domain_event.handler.errors", ("fs.efcore.handler.type", typeof(FailingSyncOrderPlacedHandler).FullName)));
        Assert.Equal(1, _metrics.Sum("fs.efcore.domain_event.handler.errors", ("fs.efcore.handler.type", typeof(FailingAsyncOrderPlacedHandler).FullName)));
        Assert.Equal(1, _metrics.Sum("fs.efcore.domain_event.dispatches", ("fs.efcore.event.type", typeof(OrderPlaced).FullName)));
        Assert.Equal(1, _metrics.Sum("fs.efcore.domain_event.dispatches", ("fs.efcore.event.type", typeof(ShipmentPinged).FullName)));
        Assert.Equal(0, _metrics.Get("fs.efcore.domain_event.dispatch.duration", ("fs.efcore.event.type", typeof(OrderPlaced).FullName)).Single().Value);
    }

    [Fact]
    public async Task Id_generation_at_save_is_counted_per_key_type()
    {
        _host.Db.Parcels.Add(new Parcel());
        await _host.Db.SaveChangesAsync(Ct);

        Assert.Equal(1, _metrics.Sum("fs.efcore.id_generation.generated", ("fs.efcore.key.type", "System.Guid")));
    }

    [Fact]
    public void Every_instrument_is_published_on_the_meter()
    {
        var metrics = _host.Root.GetRequiredService<FSEntityFrameworkMetrics>();
        metrics.RecordRepositoryDuration("x", 1);
        metrics.RecordRepositoryError("x", "E");

        var names = new HashSet<string>(_metrics.All.Select(m => m.Instrument));
        Assert.Contains("fs.efcore.repository.operation.duration", names);
        Assert.Contains("fs.efcore.repository.operation.errors", names);
        Assert.Equal("s", _metrics.UnitOf("fs.efcore.repository.operation.duration"));
        Assert.Equal("s", _metrics.UnitOf("fs.efcore.domain_event.dispatch.duration"));
    }

    [Fact]
    public void Instruments_follow_the_OpenTelemetry_conventions()
    {
        var metrics = _host.Root.GetRequiredService<FSEntityFrameworkMetrics>();
        metrics.RecordRepositoryOperation("x");
        metrics.RecordSaveChanges(false, "E");

        Assert.Equal("{operation}", _metrics.UnitOf("fs.efcore.repository.operations"));
        Assert.Equal("{error}", _metrics.UnitOf("fs.efcore.repository.operation.errors"));
        Assert.Equal("{call}", _metrics.UnitOf("fs.efcore.unit_of_work.save_changes"));
        Assert.Equal("{event}", _metrics.UnitOf("fs.efcore.domain_event.dispatches"));
        foreach (var histogram in new[] { "fs.efcore.repository.operation.duration", "fs.efcore.domain_event.dispatch.duration" })
        {
            var instrument = Assert.IsType<Histogram<double>>(_metrics.InstrumentOf(histogram), exactMatch: false);
            Assert.Equal("s", instrument.Unit);
            Assert.Equal([0.001, 0.005, 0.01, 0.05, 0.1, 0.5, 1, 5, 10], instrument.Advice!.HistogramBucketBoundaries!);
        }

        var failedSave = Assert.Single(_metrics.Get("fs.efcore.unit_of_work.save_changes", ("fs.efcore.status", "failure")));
        Assert.Equal("E", failedSave.Tags["error.type"]);
    }

    [Fact]
    public async Task A_failed_operation_records_its_duration_with_the_error_type()
    {
        var products = _host.UnitOfWork.GetRepository<Product, int>();
        await products.AddAsync(new Product { Id = 1, Name = "a" }, saveChanges: true, Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            products.AddAsync(new Product { Id = 1, Name = "duplicate" }, cancellationToken: Ct));

        var durations = _metrics.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", "add"));
        Assert.Equal(2, durations.Count);
        Assert.Single(durations, d => !d.Tags.ContainsKey("error.type"));
        Assert.Single(durations, d => Equals(d.Tags.GetValueOrDefault("error.type"), "System.InvalidOperationException"));
        Assert.Equal(2, _metrics.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", "add")));
    }

    [Fact]
    public async Task Every_repository_operation_is_measured_once_and_nested_calls_are_not_counted()
    {
        var products = _host.UnitOfWork.GetRepository<Product, int>();

        await products.AddAsync(new Product { Id = 1, Name = "a" }, saveChanges: true, Ct); // + nested save
        _host.Db.ChangeTracker.Clear();
        await products.BulkUpdateAsync([new Product { Id = 1, Name = "b" }], saveChanges: true, Ct);
        _host.Db.ChangeTracker.Clear();
        await products.CountAsync(cancellationToken: Ct);
        await products.ExistsAsync(p => p.Id == 1, Ct);
        await products.AnyAsync(cancellationToken: Ct);
        await products.FindAsync(p => p.Id == 1, cancellationToken: Ct);
        await products.FirstOrDefaultAsync(p => p.Id == 1, cancellationToken: Ct);
        await products.SingleOrDefaultAsync(p => p.Id == 1, cancellationToken: Ct);
        await products.GetAllAsync(cancellationToken: Ct);
        await products.GetPagedAsync(0, 10, cancellationToken: Ct);
        await products.GetCursorPagedAsync<int>(10, null, null, p => p.Id, cancellationToken: Ct);
        await products.GetByIdsAsync([1], cancellationToken: Ct);
        await products.MaxByAsync(p => p.Id, cancellationToken: Ct);
        await products.MinByAsync(p => p.Id, cancellationToken: Ct);
        await products.GetAsync(new TestSpec<Product>(), Ct);
        await products.GetKeysetPagedAsync(10, null, null, k => k.Ascending(p => p.Name), cancellationToken: Ct);
        await products.GetKeysetPagedWithFilterAsync(new FS.EntityFramework.Library.Models.FilterModel(), 10, null, null, Ct);
        await foreach (var _ in products.StreamAsync(cancellationToken: Ct))
        {
        }
        await products.DeleteAsync(1, saveChanges: true, Ct); // + nested lookup, delete and save
        await products.RestoreAsync(1, saveChanges: true, Ct); // + nested restore and save
        await products.HardDeleteAsync(1, saveChanges: true, Ct); // + nested lookup, delete and save
        await products.SaveChangesAsync(Ct);

        foreach (var operation in new[]
                 {
                     "add", "bulk_update", "count", "exists", "any", "find", "first_or_default", "single_or_default",
                     "get_all", "get_paged", "get_cursor_paged", "get_by_ids", "max_by", "min_by", "get", "get_keyset_paged",
                     "get_keyset_paged_with_filter", "stream", "delete", "restore", "hard_delete", "save_changes"
                 })
        {
            Assert.Equal(1, _metrics.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", operation)));
            Assert.Single(_metrics.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", operation)));
        }

        Assert.Empty(_metrics.Get("fs.efcore.repository.operations", ("fs.efcore.operation", "get_by_id")));
        Assert.Empty(_metrics.Get("fs.efcore.repository.operation.errors"));
    }

    [Fact]
    public async Task Domain_event_handlers_run_outside_the_operation_that_saved_the_events()
    {
        using var host = TestHost.Build(b => b
            .WithMetrics()
            .WithAudit().UsingStaticUser("m")
            .WithGuidV7()
            .WithDomainEvents().UsingDefaultDispatcher()
                .WithHandler<ShipmentShipped, OperationScopeProbeHandler>()
                .Complete());
        using var collector = new MetricsCollector(host.Root.GetRequiredService<FSEntityFrameworkMetrics>());
        var shipment = new Shipment();
        shipment.Ship();

        await host.UnitOfWork.GetRepository<Shipment, Guid>().AddAsync(shipment, saveChanges: true, Ct);

        // a repository call made by the handler is an operation of its own, not a nested part of AddAsync
        Assert.Equal(["scope:False"], host.Events.Entries);
        Assert.False(RepositoryOperationScope.Active);
    }

    [Fact]
    public async Task Without_a_listener_repository_operations_do_no_timing_work()
    {
        var time = new CountingTimeProvider();
        using var metrics = new FSEntityFrameworkMetrics();
        var products = new FS.EntityFramework.Library.Repositories.BaseRepository<Product, int>(_host.Db, metrics, time);

        Assert.False(metrics.RepositoryEnabled);
        await products.GetAllAsync(cancellationToken: Ct);
        Assert.Equal(0, time.Timestamps);

        using var collector = new MetricsCollector(metrics);
        Assert.True(metrics.RepositoryEnabled);
        await products.GetAllAsync(cancellationToken: Ct);
        Assert.Equal(2, time.Timestamps);
        Assert.Equal(1, collector.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", "get_all")));
    }

    [Fact]
    public void A_registered_meter_factory_creates_and_owns_the_meter()
    {
        using var host = TestHost.Build(b => b.WithMetrics(), services => services.AddMetrics());
        var factory = host.Root.GetRequiredService<IMeterFactory>();
        var metrics = host.Root.GetRequiredService<FSEntityFrameworkMetrics>();
        using var collector = new MetricsCollector(metrics);

        Assert.Same(factory, collector.Meter.Scope);
        Assert.Equal(FSEntityFrameworkMetrics.MeterName, collector.Meter.Name);
        Assert.Equal(FSEntityFrameworkMetrics.MeterVersion, collector.Meter.Version);

        // the factory owns its meter: disposing the metrics instance must not end the meter
        metrics.Dispose();
        metrics.RecordCacheHit();
        Assert.Equal(1, collector.Sum("fs.efcore.unit_of_work.repository_cache.hits"));
    }

    [Fact]
    public void Without_a_meter_factory_the_instance_owns_and_disposes_its_meter()
    {
        var metrics = new FSEntityFrameworkMetrics();
        using var collector = new MetricsCollector(metrics);
        Assert.Null(collector.Meter.Scope);

        metrics.RecordCacheHit();
        metrics.Dispose();
        metrics.RecordCacheHit();

        Assert.Equal(1, collector.Sum("fs.efcore.unit_of_work.repository_cache.hits"));
    }

    [Fact]
    public async Task A_repository_without_a_clock_measures_with_the_registered_TimeProvider()
    {
        // BaseRepository created without timeProvider: the registered (fake) clock is used, not TimeProvider.System
        var shipments = new FS.EntityFramework.Library.Repositories.BaseRepository<Shipment, Guid>(
            _host.Db, _host.Root.GetRequiredService<FSEntityFrameworkMetrics>());
        var shipment = new Shipment();
        shipment.Ship();

        await shipments.AddAsync(shipment, saveChanges: true, Ct); // the handler advances the fake clock by 250 ms

        var add = Assert.Single(_metrics.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", "add")));
        Assert.Equal(SlowShipmentShippedHandler.Duration.TotalSeconds, add.Value);
    }

    [Fact]
    public void An_observer_with_every_value_given_does_no_service_lookup()
    {
        var lookups = 0;
        IServiceProvider? Services()
        {
            lookups++;
            return _host.Root;
        }

        using var metrics = new FSEntityFrameworkMetrics();
        RepositoryOperationObserver.Create(Services, typeof(Product), metrics, TimeProvider.System, tracingEnabled: false, resolveMetrics: false);
        RepositoryOperationObserver.Create(Services, typeof(Product), null, TimeProvider.System, tracingEnabled: true, resolveMetrics: false);
        Assert.Equal(0, lookups);

        RepositoryOperationObserver.Create(Services, typeof(Product), metrics, timeProvider: null, tracingEnabled: false, resolveMetrics: false);
        RepositoryOperationObserver.Create(Services, typeof(Product), metrics, TimeProvider.System, tracingEnabled: null, resolveMetrics: false);
        RepositoryOperationObserver.Create(Services, typeof(Product), null, TimeProvider.System, tracingEnabled: false, resolveMetrics: true);
        Assert.Equal(3, lookups);
    }

    [Fact]
    public async Task An_unobserved_operation_does_not_enter_the_measurement()
    {
        using var host = TestHost.Build(b => b.WithInterceptor<ScopeProbeInterceptor>(ServiceLifetime.Singleton));
        var probe = host.Root.GetRequiredService<ScopeProbeInterceptor>();
        using var metrics = new FSEntityFrameworkMetrics(); // no listener
        var products = new FS.EntityFramework.Library.Repositories.BaseRepository<Product, int>(host.Db, metrics, tracingEnabled: false);

        await products.AddAsync(new Product { Id = 1, Name = "a" }, saveChanges: true, Ct);
        Assert.False(probe.ActiveDuringSave); // nothing measured: the nesting flag is never set

        using var collector = new MetricsCollector(metrics);
        await products.AddAsync(new Product { Id = 2, Name = "b" }, saveChanges: true, Ct);
        Assert.True(probe.ActiveDuringSave);
        Assert.Equal(1, collector.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", "add")));
    }

    [Fact]
    public async Task Domain_repository_specification_queries_are_measured_and_traced()
    {
        using var host = TestHost.Build(b => b.WithMetrics().WithTracing().WithDomainDrivenDesign().WithRepository<Order, Guid>().Complete());
        FS.EntityFramework.Library.Tests.Specifications.DomainRepositoryTests.SeedOrders(host.Db);
        using var collector = new MetricsCollector(host.Root.GetRequiredService<FSEntityFrameworkMetrics>());
        using var trace = ActivityCollector.Start();
        var orders = host.Services.GetRequiredService<FS.EntityFramework.Library.Domain.IDomainRepository<Order, Guid>>();
        TestSpec<Order> All() => new(o => o.Priority >= 1);

        await orders.FindAsync(All(), Ct);
        await orders.AnyAsync(All(), Ct);
        await orders.CountAsync(All(), Ct);
        await orders.FirstOrDefaultAsync(All(), Ct);
        await orders.SingleOrDefaultAsync(new TestSpec<Order>(o => o.Number == "A-1"), Ct);
        await orders.GetByIdAsync(Specifications.DomainRepositoryTests.O1, o => o.Number, Ct);
        await orders.FindAsync(All(), o => o.Number, Ct);
        await orders.FindWithSelectorAsync<string>(All().Project(o => o.Number), Ct);
        await orders.FirstOrDefaultAsync(All(), o => o.Number, Ct);
        await orders.FindPagedAsync(All().Page(0, 2), Ct);
        await orders.FindPagedAsync(All().Page(0, 2), o => o.Number, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => orders.FindPagedAsync(All(), Ct)); // paging not enabled

        foreach (var (operation, count) in new[]
                 {
                     ("find", 2), ("any", 1), ("count", 1), ("first_or_default", 2), ("single_or_default", 1),
                     ("get_by_id", 1), ("find_with_selector", 1), ("find_paged", 3)
                 })
        {
            Assert.Equal(count, collector.Sum("fs.efcore.repository.operations", ("fs.efcore.operation", operation)));
            Assert.Equal(count, collector.Get("fs.efcore.repository.operation.duration", ("fs.efcore.operation", operation)).Count);
            Assert.Equal(count, trace.Named("fs.efcore.repository." + operation).Count);
        }

        Assert.Equal(1, collector.Sum("fs.efcore.repository.operation.errors",
            ("fs.efcore.operation", "find_paged"), ("error.type", "System.InvalidOperationException")));
        Assert.All(trace.Stopped, a => Assert.Equal(typeof(Order).FullName, a.GetTagItem("fs.efcore.entity.type")));
    }

    private sealed class CountingTimeProvider : TimeProvider
    {
        private int _timestamps;

        public int Timestamps => Volatile.Read(ref _timestamps);

        public override long GetTimestamp()
        {
            Interlocked.Increment(ref _timestamps);
            return 0;
        }
    }
}

/// <summary>Records whether the handler runs inside a measured repository operation.</summary>
public sealed class OperationScopeProbeHandler(EventLog log) : IDomainEventHandler<ShipmentShipped>
{
    public Task Handle(ShipmentShipped domainEvent, CancellationToken cancellationToken = default)
    {
        log.Add("scope:" + RepositoryOperationScope.Active);
        return Task.CompletedTask;
    }
}

/// <summary>Records whether a save runs inside a measured repository operation.</summary>
public sealed class ScopeProbeInterceptor : SaveChangesInterceptor
{
    public bool ActiveDuringSave { get; private set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ActiveDuringSave = RepositoryOperationScope.Active;
        return ValueTask.FromResult(result);
    }
}
