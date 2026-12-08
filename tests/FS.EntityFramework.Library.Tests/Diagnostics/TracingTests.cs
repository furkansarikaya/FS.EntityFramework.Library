using System.Diagnostics;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Diagnostics;

public sealed class TracingTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build(b => b
        .WithTracing()
        .WithAudit().UsingStaticUser("t")
        .WithGuidV7()
        .WithDomainEvents().UsingDefaultDispatcher()
            .WithHandler<ShipmentShipped, SlowShipmentShippedHandler>()
            .WithHandler<OrderPlaced, FailingSyncOrderPlacedHandler>()
            .WithHandler<OrderPlaced, FailingAsyncOrderPlacedHandler>()
            .Complete());

    public void Dispose() => _host.Dispose();

    [Fact]
    public void The_activity_source_has_the_library_name_and_version()
    {
        Assert.Equal("FS.EntityFramework.Library", FSEntityFrameworkTracing.ActivitySource.Name);
        Assert.Equal(FSEntityFrameworkMetrics.MeterVersion, FSEntityFrameworkTracing.ActivitySource.Version);
        Assert.DoesNotContain("+", FSEntityFrameworkTracing.ActivitySourceVersion);
    }

    [Fact]
    public async Task Repository_operations_create_activities_with_nested_children()
    {
        using var trace = ActivityCollector.Start();
        var products = _host.UnitOfWork.GetRepository<Product, int>();

        await products.AddAsync(new Product { Id = 1, Name = "a" }, saveChanges: true, Ct);

        var add = Assert.Single(trace.Named("fs.efcore.repository.add"));
        Assert.Equal(trace.Root.SpanId, add.ParentSpanId);
        Assert.Equal(ActivityStatusCode.Unset, add.Status);
        Assert.Equal("add", add.GetTagItem("fs.efcore.operation"));
        Assert.Equal(typeof(Product).FullName, add.GetTagItem("fs.efcore.entity.type"));
        var save = Assert.Single(trace.Named("fs.efcore.repository.save_changes"));
        Assert.Equal(add.SpanId, save.ParentSpanId);
        Assert.Null(add.GetTagItem("error.type"));
        Assert.Same(trace.Root, Activity.Current); // the operation restores the caller's current activity
        Assert.False(RepositoryOperationScope.Active);
    }

    [Fact]
    public async Task A_repository_created_without_the_flag_detects_WithTracing_from_the_context()
    {
        using var trace = ActivityCollector.Start();
        var products = new FS.EntityFramework.Library.Repositories.BaseRepository<Product, int>(_host.Db);

        await products.CountAsync(cancellationToken: Ct);

        Assert.Single(trace.Named("fs.efcore.repository.count"));
    }

    [Fact]
    public async Task A_failed_repository_operation_is_an_error_with_its_error_type()
    {
        using var trace = ActivityCollector.Start();
        var products = _host.UnitOfWork.GetRepository<Product, int>();
        await products.AddAsync(new Product { Id = 1, Name = "a" }, saveChanges: true, Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            products.AddAsync(new Product { Id = 1, Name = "duplicate" }, cancellationToken: Ct));

        var failed = Assert.Single(trace.Named("fs.efcore.repository.add"), a => a.Status == ActivityStatusCode.Error);
        Assert.Equal("System.InvalidOperationException", failed.GetTagItem("error.type"));
        Assert.Null(failed.StatusDescription); // exception messages can carry data: never copied to the trace
    }

    [Fact]
    public async Task Unit_of_work_saves_and_transactions_create_activities()
    {
        using var trace = ActivityCollector.Start();
        var unitOfWork = _host.UnitOfWork;

        await unitOfWork.BeginTransactionAsync(Ct);
        await unitOfWork.RollbackTransactionAsync(Ct);
        await unitOfWork.BeginTransactionAsync(Ct);
        _host.Db.Products.Add(new Product { Id = 1, Name = "a" });
        await unitOfWork.CommitTransactionAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.CommitTransactionAsync(Ct));
        _host.Db.ChangeTracker.Clear();
        _host.Db.Products.Add(new Product { Id = 1, Name = "duplicate" });
        await Assert.ThrowsAsync<DbUpdateException>(() => unitOfWork.SaveChangesAsync(Ct));

        Assert.Equal(2, trace.Named("fs.efcore.unit_of_work.transaction.begin").Count);
        Assert.Equal("rollback", Assert.Single(trace.Named("fs.efcore.unit_of_work.transaction.rollback"))
            .GetTagItem("fs.efcore.transaction.operation"));
        var commits = trace.Named("fs.efcore.unit_of_work.transaction.commit");
        Assert.Equal(2, commits.Count);
        var committed = Assert.Single(commits, a => a.Status == ActivityStatusCode.Unset);
        var commitSave = Assert.Single(trace.Named("fs.efcore.unit_of_work.save_changes"), a => a.ParentSpanId == committed.SpanId);
        Assert.Equal(ActivityStatusCode.Unset, commitSave.Status);
        var notInTransaction = Assert.Single(commits, a => a.Status == ActivityStatusCode.Error);
        Assert.Equal("System.InvalidOperationException", notInTransaction.GetTagItem("error.type"));
        var failedSave = Assert.Single(trace.Named("fs.efcore.unit_of_work.save_changes"), a => a.Status == ActivityStatusCode.Error);
        Assert.Equal("Microsoft.EntityFrameworkCore.DbUpdateException", failedSave.GetTagItem("error.type"));
    }

    [Fact]
    public async Task Each_domain_event_dispatch_is_an_activity_with_its_handler_count()
    {
        using var trace = ActivityCollector.Start();
        var shipment = new Shipment();
        shipment.Ship();
        var order = new Order { Number = "T" };
        order.Place();

        await _host.UnitOfWork.GetRepository<Shipment, Guid>().AddAsync(shipment, saveChanges: true, Ct);
        _host.Db.Orders.Add(order);
        await _host.Db.SaveChangesAsync(Ct);

        var shipped = Assert.Single(trace.Named("fs.efcore.domain_event.dispatch"),
            a => Equals(a.GetTagItem("fs.efcore.event.type"), typeof(ShipmentShipped).FullName));
        Assert.Equal(1, shipped.GetTagItem("fs.efcore.handler.count"));
        Assert.Equal(ActivityStatusCode.Unset, shipped.Status);
        Assert.Equal(Assert.Single(trace.Named("fs.efcore.repository.save_changes")).SpanId, shipped.ParentSpanId);

        // both handlers fail (one synchronously, one asynchronously); the failures are isolated but the span is an error
        var placed = Assert.Single(trace.Named("fs.efcore.domain_event.dispatch"),
            a => Equals(a.GetTagItem("fs.efcore.event.type"), typeof(OrderPlaced).FullName));
        Assert.Equal(2, placed.GetTagItem("fs.efcore.handler.count"));
        Assert.Equal(ActivityStatusCode.Error, placed.Status);
        Assert.Equal("System.InvalidOperationException", placed.GetTagItem("error.type"));
    }

    [Fact]
    public void Synchronous_dispatch_traces_events_without_handlers_and_the_refusal_of_handled_ones()
    {
        using var trace = ActivityCollector.Start();
        var shipment = new Shipment();
        shipment.Ping();
        _host.Db.Shipments.Add(shipment);
        _host.Db.SaveChanges();

        var order = new Order { Number = "S" };
        order.Place();
        _host.Db.Orders.Add(order);
        Assert.Throws<InvalidOperationException>(() => _host.Db.SaveChanges());

        var pinged = Assert.Single(trace.Named("fs.efcore.domain_event.dispatch"),
            a => Equals(a.GetTagItem("fs.efcore.event.type"), typeof(ShipmentPinged).FullName));
        Assert.Equal(0, pinged.GetTagItem("fs.efcore.handler.count"));
        var refused = Assert.Single(trace.Named("fs.efcore.domain_event.dispatch"),
            a => Equals(a.GetTagItem("fs.efcore.event.type"), typeof(OrderPlaced).FullName));
        Assert.Equal(ActivityStatusCode.Error, refused.Status);
        Assert.Equal("System.InvalidOperationException", refused.GetTagItem("error.type"));
    }

    [Fact]
    public async Task Soft_delete_conversions_are_counted_on_the_library_save_activity_only()
    {
        using var trace = ActivityCollector.Start();
        var products = _host.UnitOfWork.GetRepository<Product, int>();
        await products.BulkInsertAsync([new Product { Id = 1, Name = "a" }, new Product { Id = 2, Name = "b" }, new Product { Id = 3, Name = "c" }],
            saveChanges: true, Ct);

        await products.BulkDeleteAsync(p => p.Id < 3, saveChanges: true, Ct);
        var direct = await _host.Db.Products.SingleAsync(p => p.Id == 3, Ct);
        _host.Db.Remove(direct);
        await _host.Db.SaveChangesAsync(Ct); // not a library operation: no library activity to tag

        var saves = trace.Named("fs.efcore.repository.save_changes");
        Assert.Equal(2, saves.Count);
        Assert.Null(saves[0].GetTagItem("fs.efcore.soft_delete.count"));
        Assert.Equal(2, saves[1].GetTagItem("fs.efcore.soft_delete.count"));
        Assert.Null(trace.Root.GetTagItem("fs.efcore.soft_delete.count")); // a foreign current activity is never touched
        Assert.True((await _host.FreshContext().Set<Product>().IgnoreQueryFilters().SingleAsync(p => p.Id == 3, Ct)).IsDeleted);
    }

    [Fact]
    public async Task Without_WithTracing_no_activity_is_created()
    {
        using var host = TestHost.Build(b => b.WithMetrics().WithDomainEvents().UsingDefaultDispatcher().Complete());
        using var trace = ActivityCollector.Start();

        await host.UnitOfWork.GetRepository<Product, int>().GetAllAsync(cancellationToken: Ct);
        await host.UnitOfWork.SaveChangesAsync(Ct);
        await host.Services.GetRequiredService<IDomainEventDispatcher>().DispatchAsync(new ShipmentPinged(), Ct);

        Assert.Empty(trace.Stopped);
    }
}
