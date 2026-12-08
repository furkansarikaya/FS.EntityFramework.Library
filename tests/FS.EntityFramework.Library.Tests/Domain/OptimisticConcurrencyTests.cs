using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Repositories;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Domain;

/// <summary>
/// <c>WithOptimisticConcurrency()</c>: <c>Version</c> as concurrency token by convention, set to original + 1 on every
/// write of an aggregate root, conflicts thrown as <see cref="ConcurrencyConflictException"/>.
/// </summary>
public sealed class OptimisticConcurrencyTests
{
    private static async Task<Guid> SeedOrderAsync(TestHarness host)
    {
        var order = new Order { Number = "initial" };
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(1, order.Version); // inserts keep the version they were created with
        return order.Id;
    }

    private static async Task<long> StoredVersionAsync(TestHarness host, Guid id) =>
        await host.FreshContext().Orders.AsNoTracking().Where(o => o.Id == id).Select(o => o.Version).SingleAsync(Ct);

    // ===== off by default =====

    [Fact]
    public async Task Is_off_by_default_no_token_no_increment_no_translation()
    {
        using var host = TestHost.Build();
        Assert.False(host.Db.Model.FindEntityType(typeof(Order))!.FindProperty(nameof(Order.Version))!.IsConcurrencyToken);

        var id = await SeedOrderAsync(host);
        var first = host.FreshContext();
        var second = host.FreshContext();
        var a = await first.Orders.SingleAsync(o => o.Id == id, Ct);
        var b = await second.Orders.SingleAsync(o => o.Id == id, Ct);
        a.Number = "first";
        b.Number = "second";
        await first.SaveChangesAsync(Ct);
        await second.SaveChangesAsync(Ct); // last writer wins: no token

        Assert.Equal(1, await StoredVersionAsync(host, id));
    }

    // ===== model =====

    [Fact]
    public void Convention_marks_aggregate_versions_only()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var model = host.Db.Model;

        Assert.True(model.FindEntityType(typeof(Order))!.FindProperty(nameof(Order.Version))!.IsConcurrencyToken);
        Assert.DoesNotContain(model.FindEntityType(typeof(Product))!.GetProperties(), p => p.IsConcurrencyToken);
    }

    private static async Task<(ServiceProvider Provider, SqliteConnection Connection)> CustomContextAsync<TContext>()
        where TContext : DbContext
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContext<TContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<TContext>().WithOptimisticConcurrency().Build();
        return (services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }), connection);
    }

    [Fact]
    public async Task Explicit_configuration_wins_over_the_convention()
    {
        var (provider, connection) = await CustomContextAsync<ExplicitVersionContext>();
        await using var _ = connection;
        await using var __ = provider;
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExplicitVersionContext>();

        Assert.False(db.Model.FindEntityType(typeof(Warehouse))!.FindProperty(nameof(Warehouse.Version))!.IsConcurrencyToken);
    }

    [Fact]
    public async Task A_store_generated_version_is_left_to_the_database()
    {
        var (provider, connection) = await CustomContextAsync<StoreVersionContext>();
        await using var _ = connection;
        await using var __ = provider;
        long id;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StoreVersionContext>();
            await db.Database.EnsureCreatedAsync(Ct);
            var warehouse = new Warehouse { Id = 1, Code = "a" };
            db.Add(warehouse);
            await db.SaveChangesAsync(Ct);
            id = warehouse.Id;
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StoreVersionContext>();
            var warehouse = await db.Set<Warehouse>().SingleAsync(w => w.Id == id, Ct);
            warehouse.Code = "b";
            await db.SaveChangesAsync(Ct); // no trigger here: the database keeps 7; EF Core reads it back

            Assert.Equal(7, warehouse.Version); // read back from the database
            Assert.False(db.Entry(warehouse).Property(w => w.Version).IsModified);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StoreVersionContext>();
            var stored = await db.Set<Warehouse>().AsNoTracking().SingleAsync(w => w.Id == id, Ct);
            Assert.Equal(("b", 7L), (stored.Code, stored.Version));
        }
    }

    [Fact]
    public async Task An_unmapped_version_is_skipped()
    {
        var (provider, connection) = await CustomContextAsync<IgnoredVersionContext>();
        await using var _ = connection;
        await using var __ = provider;
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IgnoredVersionContext>();
        await db.Database.EnsureCreatedAsync(Ct);
        var warehouse = new Warehouse { Id = 1, Code = "a" };
        db.Add(warehouse);
        await db.SaveChangesAsync(Ct);

        warehouse.Code = "b";
        db.SaveChanges();
        await db.SaveChangesAsync(Ct);

        Assert.Null(db.Model.FindEntityType(typeof(Warehouse))!.FindProperty(nameof(Warehouse.Version)));
        Assert.Equal(1, warehouse.Version);
    }

    // ===== versions =====

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plain_property_write_increments_the_version_by_exactly_one(bool sync)
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var db = host.FreshContext();
        var order = await db.Orders.SingleAsync(o => o.Id == id, Ct);

        order.Number = "changed";
        await Save(db, sync);
        Assert.Equal(2, order.Version);

        order.Priority = 7;
        await Save(db, sync);
        Assert.Equal(3, order.Version);
        Assert.Equal(3, await StoredVersionAsync(host, id));

        await Save(db, sync); // nothing modified: no write, no increment
        Assert.Equal(3, await StoredVersionAsync(host, id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Domain_event_increments_in_the_same_unit_of_work_are_replaced_not_added(bool sync)
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var db = host.FreshContext();
        var order = await db.Orders.SingleAsync(o => o.Id == id, Ct);

        order.Place();
        order.Place(); // in memory 1 -> 3
        order.ClearDomainEvents(); // the sync save refuses pending events with handlers; the version stays 3 in memory
        order.Number = "placed";
        Assert.Equal(3, order.Version);

        await Save(db, sync);
        Assert.Equal(2, order.Version);
        Assert.Equal(2, await StoredVersionAsync(host, id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_soft_delete_increments_the_version(bool sync)
    {
        using var host = TestHost.Build(b => b.WithSoftDelete().WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var db = host.FreshContext();
        var order = await db.Orders.SingleAsync(o => o.Id == id, Ct);

        db.Orders.Remove(order);
        await Save(db, sync);

        Assert.True(order.IsDeleted);
        Assert.Equal(2, order.Version);
        Assert.Equal(2, await host.FreshContext().Orders.IgnoreQueryFilters().Where(o => o.Id == id)
            .Select(o => o.Version).SingleAsync(Ct));
    }

    [Fact]
    public async Task IncrementVersionOnModify_false_keeps_the_token_but_leaves_the_version_to_the_application()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency(o => o.IncrementVersionOnModify = false));
        Assert.True(host.Db.Model.FindEntityType(typeof(Order))!.FindProperty(nameof(Order.Version))!.IsConcurrencyToken);
        var id = await SeedOrderAsync(host);
        var db = host.FreshContext();
        var order = await db.Orders.SingleAsync(o => o.Id == id, Ct);

        order.Number = "changed";
        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, await StoredVersionAsync(host, id));
    }

    // ===== conflicts =====

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stale_write_throws_ConcurrencyConflictException(bool sync)
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var first = host.FreshContext();
        var second = host.FreshContext();
        var a = await first.Orders.SingleAsync(o => o.Id == id, Ct);
        var b = await second.Orders.SingleAsync(o => o.Id == id, Ct);

        a.Number = "first";
        await Save(first, sync);
        b.Number = "second";
        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Save(second, sync));

        Assert.Equal(typeof(Order), conflict.AggregateType);
        Assert.Equal(id, conflict.Id);
        Assert.Equal("CONCURRENCY_CONFLICT", conflict.ErrorCode);
        Assert.IsAssignableFrom<DbUpdateConcurrencyException>(conflict); // existing catch blocks keep working
        Assert.Same(b, Assert.Single(conflict.Entries).Entity);
        Assert.Equal($"Order with ID '{id}' was changed by another operation", conflict.Message);
        var inner = Assert.IsType<DbUpdateConcurrencyException>(conflict.InnerException);
        Assert.Same(b, Assert.Single(inner.Entries).Entity);

        var stored = await host.FreshContext().Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal(("first", 2L), (stored.Number, stored.Version));
    }

    [Fact]
    public async Task Retrying_a_failed_save_does_not_count_the_attempts_and_succeeds_after_refreshing()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var first = host.FreshContext();
        var second = host.FreshContext();
        var a = await first.Orders.SingleAsync(o => o.Id == id, Ct);
        var b = await second.Orders.SingleAsync(o => o.Id == id, Ct);
        a.Number = "first";
        await first.SaveChangesAsync(Ct); // stored 2

        b.Number = "second";
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => second.SaveChangesAsync(Ct));
        Assert.Equal(2, b.Version); // original 1 + 1
        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => second.SaveChangesAsync(Ct));
        Assert.Equal(2, b.Version); // the retry did not add another one

        // EF Core's usual resolution, from the exception: database values as the new originals, client changes kept
        var entry = Assert.Single(conflict.Entries);
        entry.OriginalValues.SetValues((await entry.GetDatabaseValuesAsync(Ct))!);
        await second.SaveChangesAsync(Ct);

        Assert.Equal(3, b.Version);
        var stored = await host.FreshContext().Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal(("second", 3L), (stored.Number, stored.Version));
    }

    [Fact]
    public async Task A_stale_hard_delete_throws_ConcurrencyConflictException()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var first = host.FreshContext();
        var second = host.FreshContext();
        var a = await first.Orders.SingleAsync(o => o.Id == id, Ct);
        var b = await second.Orders.SingleAsync(o => o.Id == id, Ct);
        a.Number = "first";
        await first.SaveChangesAsync(Ct);

        second.Orders.Remove(b);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => second.SaveChangesAsync(Ct));

        Assert.Equal(2, await StoredVersionAsync(host, id)); // still there
    }

    [Fact]
    public async Task A_stale_soft_delete_throws_ConcurrencyConflictException()
    {
        using var host = TestHost.Build(b => b.WithSoftDelete().WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var first = host.FreshContext();
        var second = host.FreshContext();
        var a = await first.Orders.SingleAsync(o => o.Id == id, Ct);
        var b = await second.Orders.SingleAsync(o => o.Id == id, Ct);
        a.Number = "first";
        await first.SaveChangesAsync(Ct);

        second.Orders.Remove(b);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => second.SaveChangesAsync(Ct));

        var stored = await host.FreshContext().Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.False(stored.IsDeleted);
    }

    [Fact]
    public async Task Conflicts_without_an_aggregate_root_stay_DbUpdateConcurrencyException()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        host.Db.Products.Add(new Product { Id = 1, Name = "p" });
        await host.Db.SaveChangesAsync(Ct);
        var stale = host.FreshContext();
        var product = await stale.Products.SingleAsync(Ct);
        await host.FreshContext().Products.Where(p => p.Id == 1).ExecuteDeleteAsync(Ct);

        product.Name = "gone";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task TranslateConcurrencyExceptions_false_keeps_DbUpdateConcurrencyException()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency(o => o.TranslateConcurrencyExceptions = false));
        var id = await SeedOrderAsync(host);
        var first = host.FreshContext();
        var second = host.FreshContext();
        (await first.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "first";
        (await second.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "second";
        await first.SaveChangesAsync(Ct);

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));
        Assert.IsNotType<ConcurrencyConflictException>(exception.InnerException);
    }

    [Theory]
    [InlineData(false, ServiceLifetime.Scoped)]
    [InlineData(true, ServiceLifetime.Scoped)]
    [InlineData(false, ServiceLifetime.Singleton)]
    [InlineData(true, ServiceLifetime.Singleton)]
    public async Task An_application_interceptor_that_suppresses_the_conflict_wins_over_the_translation(bool sync, ServiceLifetime lifetime)
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency().WithInterceptor<SuppressConflicts>(lifetime));
        var id = await SeedOrderAsync(host);
        var first = host.FreshContext();
        var second = host.FreshContext();
        (await first.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "first";
        (await second.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "second";
        await first.SaveChangesAsync(Ct);

        await Save(second, sync); // suppressed: no exception

        Assert.Equal("first", (await host.FreshContext().Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct)).Number);
    }

    [Fact]
    public async Task A_conflict_rolls_back_the_whole_save()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var first = host.FreshContext();
        var second = host.FreshContext();
        (await first.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "first";
        await first.SaveChangesAsync(Ct);

        (await second.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "second";
        // loaded after the first save: not stale, but written in the same (failing) save
        var fresh = new Order { Number = "added in the failing save" };
        second.Orders.Add(fresh);
        await using (var other = host.FreshContext())
        {
            (await other.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "third";
            await other.SaveChangesAsync(Ct); // stored 3, second still holds 2
        }

        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => second.SaveChangesAsync(Ct));
        Assert.False(await host.FreshContext().Orders.AnyAsync(o => o.Id == fresh.Id, Ct));
    }

    // ===== pooling =====

    [Fact]
    public async Task Pooled_leases_increment_and_translate_without_leaking_state()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddSingleton(new EventLog());
        services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(connection), poolSize: 1);
        services.AddFSEntityFramework<TestDbContext>().WithSoftDelete().WithOptimisticConcurrency().Build();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var order = new Order { Number = "initial" };
        TestDbContext leased;
        await using (var scope = provider.CreateAsyncScope())
        {
            leased = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await leased.Database.EnsureCreatedAsync(Ct);
            leased.Orders.Add(order);
            await leased.SaveChangesAsync(Ct);
        }

        for (var expected = 2; expected <= 3; expected++)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Same(leased, db);
            var loaded = await db.Orders.SingleAsync(o => o.Id == order.Id, Ct);
            loaded.Number = $"lease {expected}";
            await db.SaveChangesAsync(Ct);
            Assert.Equal(expected, loaded.Version);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            db.Attach(order); // the stale instance (version 1) from the first lease
            order.Number = "stale";
            await Assert.ThrowsAsync<ConcurrencyConflictException>(() => db.SaveChangesAsync(Ct));
        }
    }

    // ===== disconnected aggregates (unsaved in-memory increments) =====

    private static async Task<Order> DetachedAsync(TestHarness host, Guid id) =>
        await host.FreshContext().Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disconnected_update_after_an_event_is_not_a_false_conflict(bool sync)
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var order = await DetachedAsync(host, id);
        order.Place(); // 1 -> 2 in memory, before the context sees it
        order.ClearDomainEvents();

        var db = host.FreshContext();
        db.Update(order); // original = current = 2
        await Save(db, sync); // must check Version = 1

        Assert.Equal(2, order.Version);
        Assert.Equal(2, await StoredVersionAsync(host, id));
    }

    [Fact]
    public async Task Attach_before_and_after_events_counts_each_unsaved_increment_once()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var order = await DetachedAsync(host, id);
        order.Place(); // before Attach: part of the original value
        var db = host.FreshContext();
        db.Attach(order);
        order.Place(); // after Attach: original 2, current 3
        order.ClearDomainEvents();

        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, order.Version);
        Assert.Equal(2, await StoredVersionAsync(host, id));

        // The increments are accounted for: the next write of the same instance, attached elsewhere, is 2 -> 3
        order.Place();
        order.ClearDomainEvents();
        var other = host.FreshContext();
        other.Update(order);
        await other.SaveChangesAsync(Ct);
        Assert.Equal(3, await StoredVersionAsync(host, id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the version must be marked modified explicitly: no detection runs after the library's
    public async Task An_event_before_Attach_is_written_with_a_plain_change(bool autoDetectChanges)
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var order = await DetachedAsync(host, id);
        order.Place(); // 1 -> 2 before Attach: original = current = 2, so change tracking sees no Version change
        order.ClearDomainEvents();
        var db = host.FreshContext();
        db.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        db.Attach(order);
        order.Number = "changed";
        if (!autoDetectChanges)
            db.ChangeTracker.DetectChanges(); // the application's own detection, before the save

        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, await StoredVersionAsync(host, id));
    }

    [Fact]
    public async Task Repository_UpdateAsync_of_a_disconnected_aggregate_is_not_a_false_conflict()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var order = await DetachedAsync(host, id);
        order.Place();
        order.ClearDomainEvents();

        var repository = new BaseRepository<Order, Guid>(host.FreshContext());
        await repository.UpdateAsync(order, saveChanges: true, Ct);

        Assert.Equal(2, await StoredVersionAsync(host, id));
    }

    [Fact]
    public async Task A_disconnected_update_of_a_stale_aggregate_still_conflicts()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var stale = await DetachedAsync(host, id);
        var fresh = host.FreshContext();
        (await fresh.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "first";
        await fresh.SaveChangesAsync(Ct); // stored 2

        stale.Place(); // 1 -> 2 in memory: same number as the database, but based on 1
        stale.ClearDomainEvents();
        var db = host.FreshContext();
        db.Update(stale);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task An_original_version_set_by_the_application_is_kept()
    {
        // The documented disconnected pattern: the client's version becomes the original value
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var fresh = host.FreshContext();
        (await fresh.Orders.SingleAsync(o => o.Id == id, Ct)).Number = "first";
        await fresh.SaveChangesAsync(Ct); // stored 2

        var db = host.FreshContext();
        var order = await db.Orders.SingleAsync(o => o.Id == id, Ct); // version 2
        order.Number = "edited from a form loaded at version 1";
        db.Entry(order).Property(o => o.Version).OriginalValue = 1;

        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task A_disconnected_hard_delete_after_an_event_checks_the_loaded_version()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var order = await DetachedAsync(host, id);
        order.Place();
        order.ClearDomainEvents();

        var db = host.FreshContext();
        db.Remove(order); // Deleted, original = current = 2; the delete must check Version = 1
        await db.SaveChangesAsync(Ct);

        Assert.False(await host.FreshContext().Orders.IgnoreQueryFilters().AnyAsync(o => o.Id == id, Ct));
    }

    [Fact]
    public void The_unsaved_increment_counter_is_not_mapped()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        Assert.DoesNotContain(host.Db.Model.FindEntityType(typeof(Order))!.GetProperties(), p => p.Name.Contains("Unsaved"));
    }

    // ===== owned entities and children =====

    [Theory]
    [InlineData("modify")]
    [InlineData("add")]
    [InlineData("remove")]
    public async Task A_changed_owned_entity_increments_its_unchanged_root(string change)
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var seed = new Order { Number = "o", ShippingAddress = change == "add" ? null : new Address("s", "c") };
        host.Db.Orders.Add(seed);
        await host.Db.SaveChangesAsync(Ct);

        var db = host.FreshContext();
        var order = await db.Orders.SingleAsync(o => o.Id == seed.Id, Ct);
        order.ShippingAddress = change == "remove" ? null : new Address("new street", "c");
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Unchanged, db.Entry(order).State); // only the owned entry changed
        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, order.Version);
        Assert.Equal(2, await StoredVersionAsync(host, seed.Id));
    }

    [Fact]
    public async Task A_changed_non_owned_child_does_not_increment_its_aggregate()
    {
        // Documented limit: only owned entities are part of the root's row; other children are their own entities
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        Seed.Products(host.FreshContext());
        var id = await SeedOrderAsync(host);
        var db = host.FreshContext();
        var order = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == id, Ct);
        order.Lines.Add(new OrderLine { ProductId = 1, Quantity = 1 });

        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, await StoredVersionAsync(host, id));
    }

    // ===== inserts =====

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_event_raised_before_the_insert_does_not_make_the_next_update_a_false_conflict(bool sync)
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var db = host.Db;
        var order = new Order { Number = "new" };
        order.Place(); // like a constructor raising OrderCreated: version 2, one unsaved increment
        order.ClearDomainEvents();
        db.Orders.Add(order);
        await Save(db, sync);
        Assert.Equal(2, await StoredVersionAsync(host, order.Id));

        order.Number = "changed";
        await Save(db, sync);
        Assert.Equal(3, await StoredVersionAsync(host, order.Id));

        var other = host.FreshContext(); // the same instance, updated through another context
        order.Number = "elsewhere";
        other.Update(order);
        await Save(other, sync);
        Assert.Equal(4, await StoredVersionAsync(host, order.Id));
    }

    [Fact]
    public async Task A_failed_insert_retried_after_an_event_then_updated_is_not_a_false_conflict()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var db = host.Db;
        var order = new Order { Number = "new", CustomerId = 999 }; // no such customer: the insert fails
        order.Place();
        order.ClearDomainEvents();
        db.Orders.Add(order);
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));

        order.CustomerId = null;
        await db.SaveChangesAsync(Ct);
        Assert.Equal(2, await StoredVersionAsync(host, order.Id));

        order.Number = "changed";
        await db.SaveChangesAsync(Ct);
        Assert.Equal(3, await StoredVersionAsync(host, order.Id));
    }

    [Fact]
    public async Task A_disconnected_update_with_dispatched_events_is_not_a_false_conflict()
    {
        // Dispatch clears the events inside the save, before the versions are set: clearing must not forget the
        // unsaved increments
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency()
            .WithDomainEvents().UsingDefaultDispatcher().WithHandler<OrderPlaced, OrderPlacedHandler>().Complete());
        var id = await SeedOrderAsync(host);
        var order = await DetachedAsync(host, id);
        order.Place();

        var db = host.FreshContext();
        db.Update(order);
        await db.SaveChangesAsync(Ct);

        Assert.Empty(order.DomainEvents);
        Assert.Equal(2, await StoredVersionAsync(host, id));
    }

    [Fact]
    public async Task An_original_version_above_the_current_one_is_kept()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var id = await SeedOrderAsync(host);
        var db = host.FreshContext();
        var order = await db.Orders.SingleAsync(o => o.Id == id, Ct);
        order.Place(); // current 2, one unsaved increment
        order.ClearDomainEvents();
        db.Entry(order).Property(o => o.Version).OriginalValue = 5; // the application's token, not explained by it

        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task The_translation_interceptor_is_added_once()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(connection));
        var builder = services.AddFSEntityFramework<TestDbContext>().WithOptimisticConcurrency();
        builder.Build();
        builder.Build();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();

        var interceptors = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.Interceptors!;
        Assert.Single(interceptors, i => i.GetType().Name == "ConcurrencyTranslationInterceptor");
    }

    [Fact]
    public async Task Changes_two_ownership_levels_down_increment_the_root()
    {
        var (provider, connection) = await CustomContextAsync<NestedOwnedContext>();
        await using var _ = connection;
        await using var __ = provider;
        var order = new Order { Number = "o" };
        order.Lines.Add(new OrderLine { Id = 1, ProductId = 1, Quantity = 1, Tags = [new LineTag { Id = 1, Label = "a" }, new LineTag { Id = 2, Label = "b" }] });
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NestedOwnedContext>();
            await db.Database.EnsureCreatedAsync(Ct);
            db.Add(order);
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NestedOwnedContext>();
            var loaded = await db.Set<Order>().SingleAsync(Ct);
            var line = loaded.Lines.Single();

            line.Tags.Single(t => t.Id == 1).Label = "changed"; // modified, two levels down
            await db.SaveChangesAsync(Ct);
            Assert.Equal(2, loaded.Version);

            line.Tags.RemoveAll(t => t.Id == 2); // deleted, two levels down
            await db.SaveChangesAsync(Ct);
            Assert.Equal(3, loaded.Version);

            line.Tags.Add(new LineTag { Id = 3, Label = "c" }); // added, two levels down
            await db.SaveChangesAsync(Ct);
            Assert.Equal(4, loaded.Version);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NestedOwnedContext>();
            var stored = await db.Set<Order>().AsNoTracking().SingleAsync(Ct);
            Assert.Equal(4, stored.Version);
            Assert.Equal(["changed", "c"], stored.Lines.Single().Tags.OrderBy(t => t.Id).Select(t => t.Label));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owners_are_found_across_inheritance_key_collisions_and_composite_keys(bool tpt)
    {
        var (provider, connection) = tpt ? await CustomContextAsync<TptVehicleContext>() : await CustomContextAsync<TphVehicleContext>();
        await using var _ = connection;
        await using var __ = provider;
        VehicleContext Context() => tpt
            ? provider.CreateScope().ServiceProvider.GetRequiredService<TptVehicleContext>()
            : provider.CreateScope().ServiceProvider.GetRequiredService<TphVehicleContext>();

        var seed = Context();
        await seed.Database.EnsureCreatedAsync(Ct);
        seed.AddRange(new Car { Id = 1, Name = "car", Parts = [new Part { Id = 1, Name = "a" }, new Part { Id = 2, Name = "b" }] },
            new Truck { Id = 2, Name = "truck" }, new Ship { Id = 1 }, new Plane { Id = 1 });
        seed.Entry(seed.Set<Plane>().Local.Single()).Property("Fleet").CurrentValue = 7;
        await seed.SaveChangesAsync(Ct);

        var db = Context();
        var car = await db.Set<Car>().SingleAsync(Ct);
        var ship = await db.Set<Ship>().SingleAsync(Ct); // same key value as the car, another type

        car.Engine = new Engine { Power = 5 }; // owned by the base type (Vehicle), tracked as Car
        await db.SaveChangesAsync(Ct);
        Assert.Equal((2L, 1L), (car.Version, ship.Version));

        ship.Engine = new Engine { Power = 9 };
        await db.SaveChangesAsync(Ct);
        Assert.Equal((2L, 2L), (car.Version, ship.Version));

        car.Parts.RemoveAt(0); // owned by the derived type
        await db.SaveChangesAsync(Ct);
        Assert.Equal(3L, car.Version);
        car.Parts[0].Name = "changed";
        await db.SaveChangesAsync(Ct);
        Assert.Equal(4L, car.Version);

        var plane = await db.Set<Plane>().SingleAsync(Ct); // composite key with a shadow part
        plane.Engine.Power = 3;
        await db.SaveChangesAsync(Ct);
        Assert.Equal(2L, plane.Version);

        var stale = Context();
        var staleCar = await stale.Set<Car>().SingleAsync(Ct);
        var other = Context();
        (await other.Set<Car>().SingleAsync(Ct)).Engine.Power = 77;
        await other.SaveChangesAsync(Ct);
        staleCar.Engine.Power = 88; // owned-only change on a stale aggregate
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => stale.SaveChangesAsync(Ct));
    }

    // ===== order =====

    [Fact]
    public async Task An_aggregate_changed_by_an_async_event_handler_is_versioned_too()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency()
            .WithDomainEvents().UsingCustomDispatcher<TouchWarehouse>().Complete());
        var warehouse = new Warehouse { Code = "w" };
        host.Db.Warehouses.Add(warehouse);
        await host.Db.SaveChangesAsync(Ct);
        var id = await SeedOrderAsync(host);

        var db = host.Db; // the handler gets the same scoped context
        var order = await db.Orders.SingleAsync(o => o.Id == id, Ct);
        order.Place();
        await db.SaveChangesAsync(Ct);

        Assert.Equal("touched", warehouse.Code);
        Assert.Equal(2, warehouse.Version);
        Assert.Equal(2, await host.FreshContext().Warehouses.AsNoTracking().Where(w => w.Id == warehouse.Id)
            .Select(w => w.Version).SingleAsync(Ct));
    }

    // ===== registration =====

    [Fact]
    public void Contexts_built_from_options_outside_the_container_fail_loudly_with_optimistic_concurrency()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        var options = new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connection).Options;
        var services = new ServiceCollection();
        services.AddScoped(_ => new TestDbContext(options));
        services.AddFSEntityFramework<TestDbContext>().WithOptimisticConcurrency().Build();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var ex = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TestDbContext>());
        Assert.Contains("optimistic concurrency", ex.Message);
    }

    private static Task Save(DbContext db, bool sync)
    {
        if (!sync)
            return db.SaveChangesAsync(Ct);
        db.SaveChanges();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Changes the tracked warehouse from inside the save (domain event dispatch). A dispatcher, not a handler, so the
    /// handler discovery tests that scan this assembly do not find it.
    /// </summary>
    public sealed class TouchWarehouse(TestDbContext db) : IDomainEventDispatcher
    {
        public Task DispatchAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
        {
            db.Warehouses.Local.Single().Code = "touched";
            return Task.CompletedTask;
        }

        public async Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
        {
            foreach (var domainEvent in domainEvents)
                await DispatchAsync(domainEvent, cancellationToken);
        }
    }

    /// <summary>Resolves every conflict by suppressing EF Core's exception (the application's choice).</summary>
    public sealed class SuppressConflicts : SaveChangesInterceptor
    {
        public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result) =>
            InterceptionResult.Suppress();

        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
            ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    /// <summary>Order owns its lines, lines own their tags: two ownership levels below the aggregate root.</summary>
    public sealed class NestedOwnedContext(DbContextOptions<NestedOwnedContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Order>(b =>
            {
                b.Ignore(o => o.DomainEvents);
                b.Ignore(o => o.Customer);
                b.Ignore(o => o.Notes);
                b.Ignore(o => o.Comments);
                b.Ignore(o => o.ShippingAddress);
                b.Ignore(o => o.BillingAddress);
                b.OwnsMany(o => o.Lines, l =>
                {
                    l.WithOwner().HasForeignKey(x => x.OrderId);
                    l.HasKey(x => x.Id);
                    l.Property(x => x.Id).ValueGeneratedNever();
                    l.Ignore(x => x.DomainEvents);
                    l.Ignore(x => x.Product);
                    l.Ignore(x => x.Remarks);
                    l.OwnsMany(x => x.Tags, t =>
                    {
                        t.WithOwner().HasForeignKey(x => x.OrderLineId);
                        t.HasKey(x => x.Id);
                        t.Property(x => x.Id).ValueGeneratedNever();
                        t.Ignore(x => x.DomainEvents);
                    });
                });
            });
    }

    public sealed class Engine
    {
        public int Power { get; set; }
    }

    public sealed class Part
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public abstract class Vehicle : AggregateRoot<int>
    {
        public string Name { get; set; } = string.Empty;
        public Engine Engine { get; set; } = new();
    }

    public sealed class Car : Vehicle
    {
        public List<Part> Parts { get; set; } = [];
    }

    public sealed class Truck : Vehicle;

    public sealed class Ship : AggregateRoot<int>
    {
        public Engine Engine { get; set; } = new();
    }

    public sealed class Plane : AggregateRoot<int>
    {
        public Engine Engine { get; set; } = new();
    }

    /// <summary>
    /// Owners the root lookup must tell apart: an owned type declared on a base type (tracked as the derived type), one
    /// declared on the derived type, another aggregate with the same key value, and a composite key with a shadow part.
    /// </summary>
    public abstract class VehicleContext(DbContextOptions options, bool tpt) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Vehicle>(b =>
            {
                b.Ignore(v => v.DomainEvents);
                b.Property(v => v.Id).ValueGeneratedNever();
                b.OwnsOne(v => v.Engine);
                if (tpt)
                    b.UseTptMappingStrategy();
            });
            modelBuilder.Entity<Car>().OwnsMany(c => c.Parts, p =>
            {
                p.Property(x => x.Id).ValueGeneratedNever();
                p.HasKey("CarId", "Id");
            });
            modelBuilder.Entity<Truck>();
            modelBuilder.Entity<Ship>(b =>
            {
                b.Ignore(x => x.DomainEvents);
                b.Property(x => x.Id).ValueGeneratedNever();
                b.OwnsOne(x => x.Engine);
            });
            modelBuilder.Entity<Plane>(b =>
            {
                b.Ignore(x => x.DomainEvents);
                b.Property(x => x.Id).ValueGeneratedNever();
                b.Property<int>("Fleet");
                b.HasKey("Id", "Fleet");
                b.OwnsOne(x => x.Engine);
            });
        }
    }

    public sealed class TphVehicleContext(DbContextOptions<TphVehicleContext> options) : VehicleContext(options, tpt: false);

    public sealed class TptVehicleContext(DbContextOptions<TptVehicleContext> options) : VehicleContext(options, tpt: true);

    public sealed class ExplicitVersionContext(DbContextOptions<ExplicitVersionContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Warehouse>(b =>
            {
                b.Ignore(w => w.DomainEvents);
                b.Property(w => w.Version).IsConcurrencyToken(false);
            });
    }

    public sealed class IgnoredVersionContext(DbContextOptions<IgnoredVersionContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Warehouse>(b =>
            {
                b.Ignore(w => w.DomainEvents);
                b.Ignore(w => w.Version);
                b.Property(w => w.Id).ValueGeneratedNever();
            });
    }

    /// <summary>A <c>Version</c> the database manages (as a trigger or row version would): default 7 on insert.</summary>
    public sealed class StoreVersionContext(DbContextOptions<StoreVersionContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Warehouse>(b =>
            {
                b.Ignore(w => w.DomainEvents);
                b.Property(w => w.Id).ValueGeneratedNever();
                b.Property(w => w.Version).HasDefaultValue(7L).ValueGeneratedOnAddOrUpdate();
            });
    }
}
