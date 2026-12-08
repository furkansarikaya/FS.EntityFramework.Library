using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using FS.EntityFramework.Library.Outbox;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.CrossFeature;

public sealed class StoreRetired(Guid storeId) : DomainEvent(TestHost.Start.UtcDateTime)
{
    public Guid StoreId { get; } = storeId;
}

/// <summary>Removes the aggregate itself and edits a shelf the application removed.</summary>
public sealed class RetireHandler(CrossFeatureDbContext db) : IDomainEventHandler<StoreRetired>
{
    public Task Handle(StoreRetired e, CancellationToken cancellationToken = default)
    {
        var store = db.Stores.Local.Single(s => s.Id == e.StoreId);
        db.Stores.Remove(store);
        foreach (var shelf in db.Shelves.Local.Where(s => s.StoreId == e.StoreId))
            shelf.Label = "handler-edit";
        return Task.CompletedTask;
    }
}

/// <summary>Removal and edit in one save, in both orders, across the application and a domain event handler.</summary>
public sealed class RemovalCombinationTests
{
    private static (ServiceProvider Root, SqliteConnection Conn, FakeTimeProvider Time) Build()
    {
        var time = new FakeTimeProvider(TestHost.Start);
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton(new EventLog());
        services.AddScoped<CurrentTenant>();
        services.AddDbContext<CrossFeatureDbContext>(o => o.UseSqlite(connection));
        services.AddScoped<DbContext>(sp => sp.GetRequiredService<CrossFeatureDbContext>());
        services.AddFSEntityFramework<CrossFeatureDbContext>()
            .WithAudit().WithChangeHistory().UsingStaticUser("u1")
            .WithSoftDelete()
            .WithMultiTenancy(sp => sp.GetRequiredService<CurrentTenant>().CurrentTenantId)
            .WithOptimisticConcurrency()
            .WithGuidV7()
            .WithOutbox(o => o.RegisterType<StoreRenamed>("store.renamed"))
            .WithDomainEvents(o => o.MaxDispatchPasses = 3).UsingDefaultDispatcher()
            .WithHandler<StoreRetired, RetireHandler>()
            .Complete().Build();
        var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using (var scope = root.CreateScope())
            scope.ServiceProvider.GetRequiredService<CrossFeatureDbContext>().Database.EnsureCreated();
        return (root, connection, time);
    }

    [Fact]
    public async Task Handler_removes_a_modified_aggregate_and_edits_an_app_removed_shelf()
    {
        var (root, conn, time) = Build();
        using var _ = conn;
        using var __ = root;
        Guid id;
        using (var scope = root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CrossFeatureDbContext>();
            var store = new Store { Name = "s" };
            db.Stores.Add(store);
            db.Shelves.Add(new Shelf { StoreId = store.Id, Label = "a" });
            await db.SaveChangesAsync(Ct);
            id = store.Id;
        }

        time.Advance(TimeSpan.FromMinutes(1));
        using (var scope = root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CrossFeatureDbContext>();
            var store = await db.Stores.SingleAsync(Ct);
            var shelf = await db.Shelves.SingleAsync(Ct);
            store.Name = "edited";            // app edit, stamped by the first pass
            store.AddDomainEvent(new StoreRetired(id)); // handler removes the store
            db.Shelves.Remove(shelf);         // app remove, converted by the first pass; handler edits it afterwards
            await db.SaveChangesAsync(Ct);
        }

        using (var scope = root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CrossFeatureDbContext>();
            var store = await db.Stores.IgnoreQueryFilters().AsNoTracking().SingleAsync(Ct);
            Assert.True(store.IsDeleted);
            Assert.Equal("s", store.Name);                    // 10.x rule: edit + delete in one save writes only the delete
            Assert.Equal(2, store.Version);                   // a soft delete is a write
            Assert.Equal(time.GetUtcNow().UtcDateTime, store.DeletedAt);
            Assert.Equal("u1", store.DeletedBy);
            var shelf = await db.Shelves.IgnoreQueryFilters().AsNoTracking().SingleAsync(Ct);
            Assert.True(shelf.IsDeleted);
            var trail = await db.Set<AuditTrailEntry>().AsNoTracking().OrderBy(t => t.Id).Skip(2).ToListAsync(Ct);
            Assert.Equal(2, trail.Count);
            Assert.All(trail, t => Assert.Equal(AuditTrailActions.SoftDeleted, t.Action));
            Assert.All(trail, t => Assert.Equal("t1", t.TenantId));
            Assert.Equal("handler-edit", shelf.Label); // handler edit after the conversion is written with it
            Assert.Null(shelf.UpdatedAt);              // ... without an UpdatedAt stamp
        }
    }
}
