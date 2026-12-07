using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using Microsoft.EntityFrameworkCore;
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
            Assert.Equal(1, _metrics.Sum("repository.operations", ("operation", operation)));
        Assert.True(_metrics.Sum("repository.operations", ("operation", "query")) >= 1);
        Assert.Equal(3, _metrics.Sum("unitofwork.savechanges", ("status", "success"))); // two saves + the one CommitTransactionAsync makes
        Assert.Equal(1, _metrics.Sum("unitofwork.cache.misses"));
        Assert.Equal(1, _metrics.Sum("unitofwork.cache.hits"));
        Assert.Equal(2, _metrics.Sum("unitofwork.transactions", ("type", "begin")));
        Assert.Equal(1, _metrics.Sum("unitofwork.transactions", ("type", "commit")));
        Assert.Equal(1, _metrics.Sum("unitofwork.transactions", ("type", "rollback")));
        Assert.Equal(2, _metrics.Sum("interceptor.audit.entities", ("state", "added")));
        Assert.Equal(2, _metrics.Sum("interceptor.audit.entities", ("state", "deleted")));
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

        Assert.Equal(1, _metrics.Sum("interceptor.audit.entities", ("state", "deleted"))); // the order only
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

        Assert.Equal(1, _metrics.Sum("repository.operations.errors", ("operation", "add"), ("error_type", "InvalidOperationException")));
        Assert.Equal(2, _metrics.Sum("unitofwork.savechanges", ("status", "failure")));
    }

    [Fact]
    public async Task Durations_come_from_the_TimeProvider()
    {
        var shipments = _host.UnitOfWork.GetRepository<Shipment, Guid>();
        var shipment = new Shipment();
        shipment.Ship();

        await shipments.AddAsync(shipment, saveChanges: true, Ct); // the handler advances the fake clock by 250 ms

        var dispatch = Assert.Single(_metrics.Get("events.dispatch.duration", ("event_type", "ShipmentShipped")));
        Assert.Equal(SlowShipmentShippedHandler.Duration.TotalMilliseconds, dispatch.Value);
        var add = Assert.Single(_metrics.Get("repository.operation.duration", ("operation", "add")));
        Assert.Equal(SlowShipmentShippedHandler.Duration.TotalMilliseconds, add.Value);
        Assert.Equal(1, _metrics.Sum("events.dispatched", ("event_type", "ShipmentShipped")));
        Assert.Equal(7, shipment.Id.Version);
        // assigned at Add() by the value generator, which records the key once (the save interceptor then sees a key)
        Assert.Equal(1, _metrics.Sum("interceptor.idgeneration.generated", ("key_type", "Guid")));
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

        Assert.Equal(1, _metrics.Sum("events.handler.errors", ("handler_type", "FailingSyncOrderPlacedHandler")));
        Assert.Equal(1, _metrics.Sum("events.handler.errors", ("handler_type", "FailingAsyncOrderPlacedHandler")));
        Assert.Equal(1, _metrics.Sum("events.dispatched", ("event_type", "OrderPlaced")));
        Assert.Equal(1, _metrics.Sum("events.dispatched", ("event_type", "ShipmentPinged")));
        Assert.Equal(0, _metrics.Get("events.dispatch.duration", ("event_type", "OrderPlaced")).Single().Value);
    }

    [Fact]
    public async Task Id_generation_at_save_is_counted_per_key_type()
    {
        _host.Db.Parcels.Add(new Parcel());
        await _host.Db.SaveChangesAsync(Ct);

        Assert.Equal(1, _metrics.Sum("interceptor.idgeneration.generated", ("key_type", "Guid")));
    }

    [Fact]
    public void Every_instrument_is_published_on_the_meter()
    {
        var metrics = _host.Root.GetRequiredService<FSEntityFrameworkMetrics>();
        metrics.RecordRepositoryDuration("x", 1);
        metrics.RecordRepositoryError("x", "E");

        var names = new HashSet<string>(_metrics.All.Select(m => m.Instrument));
        Assert.Contains("repository.operation.duration", names);
        Assert.Contains("repository.operations.errors", names);
    }
}
