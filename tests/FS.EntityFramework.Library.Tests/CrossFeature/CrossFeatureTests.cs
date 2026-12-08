using System.ComponentModel.DataAnnotations;
using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.Outbox;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.CrossFeature;

/// <summary>
/// Every save feature on one context: the library's steps must compose (handlers' changes stamped, checked, soft
/// deleted and recorded; post-save handlers after the library's own completion; retries writing everything once).
/// </summary>
public sealed class CrossFeatureTests
{
    private static Guid Seed(CrossFeatureHost host, int shelves = 0)
    {
        var (scope, db) = host.Open();
        using (scope)
        {
            var store = new Store { Name = "s" };
            db.Stores.Add(store);
            for (var i = 0; i < shelves; i++)
                db.Shelves.Add(new Shelf { StoreId = store.Id, Label = "seed" + i });
            db.SaveChanges();
            return store.Id;
        }
    }

    [Fact]
    public async Task Handler_added_entity_is_tenant_stamped_and_audit_stamped()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host);
        host.Time.Advance(TimeSpan.FromMinutes(1));

        var (scope, db) = host.Open();
        using (scope)
        {
            var store = await db.Stores.SingleAsync(s => s.Id == id, Ct);
            store.Rename("renamed");
            await db.SaveChangesAsync(Ct);
        }

        var shelf = host.All<Shelf>().Single(s => s.Label == "from-handler");
        Assert.Equal("t1", shelf.TenantId); // tenant guard ran again after the handler
        Assert.Equal("u1", shelf.CreatedBy); // audit did not run again after the handler
        Assert.Equal(host.Time.GetUtcNow().UtcDateTime, shelf.CreatedAt);
    }

    [Fact]
    public async Task Handler_removed_soft_deletable_entity_is_soft_deleted_not_hard_deleted()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host, shelves: 2);

        var (scope, db) = host.Open();
        using (scope)
        {
            var store = await db.Stores.SingleAsync(s => s.Id == id, Ct);
            store.Close();
            await db.SaveChangesAsync(Ct);
        }

        var shelves = host.All<Shelf>();
        Assert.Equal(2, shelves.Count); // soft delete must keep the rows
        Assert.All(shelves, s => Assert.True(s.IsDeleted));
    }

    [Fact]
    public async Task One_save_with_everything_on_is_consistent()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host);
        var before = host.All<AuditTrailEntry>().Count;

        var (scope, db) = host.Open();
        using (scope)
        {
            var store = await db.Stores.SingleAsync(s => s.Id == id, Ct);
            store.Rename("renamed");
            await db.SaveChangesAsync(Ct);
        }

        var stored = host.All<Store>().Single();
        Assert.Equal(2, stored.Version);
        Assert.Single(host.All<OutboxMessage>());
        var trail = host.All<AuditTrailEntry>().Skip(before).ToList();
        Assert.All(trail, t => Assert.Equal("t1", t.TenantId));
        Assert.DoesNotContain(trail, t => t.EntityType.Contains(nameof(OutboxMessage)));
        Assert.DoesNotContain(trail, t => t.Changes?.Contains("<generated>") == true || t.EntityKey.Contains("<generated>"));
        Assert.Equal(2, trail.Count); // store modified + shelf added
        Assert.Equal(["pre:renamed", "post:renamed"], host.Root.GetRequiredService<EventLog>().Entries);
    }

    [Fact]
    public async Task Retry_with_unaccepted_changes_writes_everything_once()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host);
        var trailBefore = host.All<AuditTrailEntry>().Count;

        var (scope, db) = host.Open();
        using (scope)
        {
            var store = await db.Stores.SingleAsync(s => s.Id == id, Ct);
            store.Rename("renamed");

            await using (var tx = await db.Database.BeginTransactionAsync(Ct))
            {
                await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
                await tx.RollbackAsync(Ct);
            }

            await using (var tx = await db.Database.BeginTransactionAsync(Ct))
            {
                await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
                await tx.CommitAsync(Ct);
                await db.DispatchPostSaveDomainEventsAsync(tx, Ct);
            }

            db.ChangeTracker.AcceptAllChanges();
        }

        Assert.Equal(2, host.All<Store>().Single().Version);
        Assert.Single(host.All<OutboxMessage>());
        Assert.Equal(2, host.All<AuditTrailEntry>().Count - trailBefore);
        Assert.Single(host.All<Shelf>());
        Assert.Equal(["pre:renamed", "post:renamed"], host.Root.GetRequiredService<EventLog>().Entries);
    }

    [Fact]
    public async Task Post_save_handler_that_saves_the_same_context_leaves_no_trail_placeholder()
    {
        using var host = CrossFeatureHost.Build(savingPostHandler: true);
        var id = Seed(host);
        var trailBefore = host.All<AuditTrailEntry>().Count;

        var (scope, db) = host.Open();
        using (scope)
        {
            var store = await db.Stores.SingleAsync(s => s.Id == id, Ct);
            store.Rename("renamed"); // handler adds a Shelf with a store-generated int key
            await db.SaveChangesAsync(Ct);
        }

        var trail = host.All<AuditTrailEntry>().Skip(trailBefore).ToList();
        Assert.DoesNotContain(trail, t => t.EntityKey.Contains("<generated>"));
    }

    [Fact]
    public async Task Pooled_leases_do_not_share_state_with_everything_on()
    {
        using var host = CrossFeatureHost.Build(pooled: true);
        var id = Seed(host, shelves: 1);

        // lease 1: a save rejected by the tenant guard after handlers ran, and a bypass left open
        var (s1, db1) = host.Open();
        using (s1)
        {
            var store = await db1.Stores.SingleAsync(s => s.Id == id, Ct);
            store.Rename("r1");
            db1.Shelves.Add(new Shelf { StoreId = id, Label = "foreign", TenantId = "t2" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db1.SaveChangesAsync(Ct));
            _ = db1.BypassTenantChecks(); // never disposed
        }

        // lease 2: same pooled instance
        var (s2, db2) = host.Open();
        using (s2)
        {
            Assert.Empty(db2.ChangeTracker.Entries());
            db2.Shelves.Add(new Shelf { StoreId = id, Label = "foreign2", TenantId = "t2" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db2.SaveChangesAsync(Ct)); // bypass must not leak
            db2.ChangeTracker.Clear();
            var store = await db2.Stores.SingleAsync(s => s.Id == id, Ct);
            store.Rename("r2");
            await db2.SaveChangesAsync(Ct);
        }

        Assert.Single(host.All<OutboxMessage>());
        Assert.Equal(2, host.All<Store>().Single().Version);
        Assert.Equal(["pre:r2", "post:r2"], host.Root.GetRequiredService<EventLog>().Entries);
    }

    [Fact]
    public async Task Concurrency_conflict_retry_with_everything_on()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host);
        var trailBefore = host.All<AuditTrailEntry>().Count;

        var (s1, db1) = host.Open();
        var (s2, db2) = host.Open();
        using (s1)
        using (s2)
        {
            var mine = await db1.Stores.SingleAsync(s => s.Id == id, Ct);
            var theirs = await db2.Stores.SingleAsync(s => s.Id == id, Ct);
            theirs.Name = "theirs";
            await db2.SaveChangesAsync(Ct); // version 2

            mine.Rename("mine");
            await Assert.ThrowsAsync<ConcurrencyConflictException>(() => db1.SaveChangesAsync(Ct));

            var entry = db1.Entry(mine);
            entry.OriginalValues.SetValues((await entry.GetDatabaseValuesAsync(Ct))!);
            await db1.SaveChangesAsync(Ct);
        }

        Assert.Equal(3, host.All<Store>().Single().Version);
        Assert.Single(host.All<OutboxMessage>());
        Assert.Single(host.All<Shelf>()); // handler ran once
        Assert.Equal(3, host.All<AuditTrailEntry>().Count - trailBefore); // theirs, mine, shelf
        Assert.Equal(["pre:mine", "post:mine"], host.Root.GetRequiredService<EventLog>().Entries);
    }

    [Fact]
    public async Task Sync_save_everything_on_with_handlerless_events()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host);
        var (scope, db) = host.Open();
        using (scope)
        {
            var store = db.Stores.Single(s => s.Id == id);
            store.Name = "sync";
            db.Shelves.Add(new Shelf { StoreId = id, Label = "sync" });
            db.Stores.Remove(store);
            db.SaveChanges();
        }

        var stored = host.All<Store>().Single();
        Assert.True(stored.IsDeleted);
        Assert.Equal(2, stored.Version);
        var trail = host.All<AuditTrailEntry>();
        Assert.Contains(trail, t => t.Action == AuditTrailActions.SoftDeleted);
        Assert.DoesNotContain(trail, t => t.EntityKey.Contains("<generated>"));
        Assert.All(trail, t => Assert.Equal("t1", t.TenantId));
    }

    // ===== handler changes: second audit / soft delete pass =====

    [Fact]
    public async Task One_save_stamps_one_time_also_for_handler_changes()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host, shelves: 1);
        host.Time.AutoAdvanceAmount = TimeSpan.FromSeconds(1); // every clock read moves on

        var (scope, db) = host.Open();
        using (scope)
        {
            var store = await db.Stores.SingleAsync(s => s.Id == id, Ct);
            store.Rename("renamed");        // handler adds a shelf
            store.RelabelShelves("relabel"); // handler changes the seeded (unchanged) shelf
            await db.SaveChangesAsync(Ct);
        }

        var stamped = host.All<Store>().Single().UpdatedAt;
        Assert.NotNull(stamped);
        var shelves = host.All<Shelf>();
        Assert.Equal(stamped, shelves.Single(s => s.Label == "from-handler").CreatedAt);
        Assert.All(shelves, s => Assert.Equal("relabel" == s.Label ? stamped : null, s.UpdatedAt));
        Assert.All(shelves.Where(s => s.Label == "relabel"), s => Assert.Equal("u1", s.UpdatedBy));
    }

    [Fact]
    public async Task Entity_soft_deleted_before_the_handlers_is_not_stamped_by_the_second_pass()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host, shelves: 1);
        host.Time.Advance(TimeSpan.FromMinutes(1));

        var (scope, db) = host.Open();
        using (scope)
        {
            db.Shelves.Remove(await db.Shelves.SingleAsync(Ct));
            (await db.Stores.SingleAsync(s => s.Id == id, Ct)).Rename("renamed"); // handler adds a shelf
            await db.SaveChangesAsync(Ct);
        }

        var removed = host.All<Shelf>().Single(s => s.Label == "seed0");
        Assert.True(removed.IsDeleted);
        Assert.Equal(host.Time.GetUtcNow().UtcDateTime, removed.DeletedAt);
        Assert.Null(removed.UpdatedAt); // only the soft delete columns are written
        Assert.Null(removed.UpdatedBy);
    }

    [Fact]
    public async Task Handler_removed_entity_is_soft_deleted_by_soft_delete_without_audit()
    {
        using var host = CrossFeatureHost.Build(audit: false);
        var id = Seed(host, shelves: 2);
        host.Time.Advance(TimeSpan.FromMinutes(1));

        var (scope, db) = host.Open();
        using (scope)
        {
            (await db.Stores.SingleAsync(s => s.Id == id, Ct)).Close();
            await db.SaveChangesAsync(Ct);
        }

        var shelves = host.All<Shelf>();
        Assert.Equal(2, shelves.Count);
        Assert.All(shelves, s => Assert.True(s.IsDeleted));
        Assert.All(shelves, s => Assert.Equal(host.Time.GetUtcNow().UtcDateTime, s.DeletedAt));
    }

    [Fact]
    public async Task Entity_modified_by_the_app_then_removed_by_a_handler_is_soft_deleted()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host, shelves: 2);
        host.Time.Advance(TimeSpan.FromMinutes(1));

        var (scope, db) = host.Open();
        using (scope)
        {
            var store = await db.Stores.SingleAsync(s => s.Id == id, Ct);
            var shelf = await db.Shelves.FirstAsync(s => s.Label == "seed0", Ct);
            shelf.Label = "edited"; // Modified: stamped by the first audit pass
            store.Close();          // handler removes both shelves
            await db.SaveChangesAsync(Ct);
        }

        var shelves = host.All<Shelf>();
        Assert.Equal(2, shelves.Count);
        Assert.All(shelves, s => Assert.True(s.IsDeleted));
        Assert.All(shelves, s => Assert.Equal(host.Time.GetUtcNow().UtcDateTime, s.DeletedAt));
        Assert.All(shelves, s => Assert.Equal("u1", s.DeletedBy));
        // As for an entity the application edits and removes itself: only the soft delete columns are written
        var edited = shelves.Single(s => s.Label == "seed0");
        Assert.Null(edited.UpdatedAt);
    }

    [Fact]
    public async Task Hard_delete_cascade_is_left_to_the_first_pass()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host, shelves: 1);

        var (scope, db) = host.Open();
        using (scope)
        {
            var store = await db.Stores.SingleAsync(s => s.Id == id, Ct);
            var shelf = await db.Shelves.SingleAsync(Ct);
            db.EnableBypassSoftDelete(store); // HardDeleteAsync
            db.Stores.Remove(store);
            await db.SaveChangesAsync(Ct);

            // Cascaded by the hard delete: really deleted, never turned into a soft delete on the way
            Assert.False(shelf.IsDeleted);
            Assert.Null(shelf.DeletedAt);
        }

        Assert.Empty(host.All<Store>());
        Assert.Empty(host.All<Shelf>());
    }

    // ===== nested saves =====

    [Fact]
    public async Task Post_save_handlers_run_after_the_library_completed_the_save()
    {
        using var host = CrossFeatureHost.Build(inspectingPostHandler: true);
        var id = Seed(host);

        var (scope, db) = host.Open();
        using (scope)
        {
            (await db.Stores.SingleAsync(s => s.Id == id, Ct)).Rename("renamed"); // handler adds a store-keyed shelf
            await db.SaveChangesAsync(Ct);
        }

        Assert.Contains("placeholders:0 pending-events:0", host.Root.GetRequiredService<EventLog>().Entries);
    }


    [Fact]
    public async Task Save_nested_in_the_completion_of_another_keeps_the_outer_change_history()
    {
        var nested = new NestedSaveInterceptor();
        using var host = CrossFeatureHost.Build(interceptor: nested);
        var id = Seed(host);
        var trailBefore = host.All<AuditTrailEntry>().Count;

        var (scope, db) = host.Open();
        using (scope)
        {
            db.Shelves.Add(new Shelf { StoreId = id, Label = "outer" }); // store-generated key: fixed up after the save
            nested.Armed = true;
            await db.SaveChangesAsync(Ct);
        }

        var trail = host.All<AuditTrailEntry>().Skip(trailBefore).ToList();
        Assert.Equal(2, trail.Count); // outer shelf, nested shelf
        Assert.DoesNotContain(trail, t => t.EntityKey.Contains("<generated>") || t.Changes?.Contains("<generated>") == true);
    }

    // ===== failed saves: post-save events follow the unaccepted changes =====

    [Fact]
    public async Task Save_failed_by_an_interceptor_after_the_handlers_runs_the_post_save_handlers_on_retry()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host);
        var trailBefore = host.All<AuditTrailEntry>().Count;

        var (scope, db) = host.Open();
        using (scope)
        {
            (await db.Stores.SingleAsync(s => s.Id == id, Ct)).Rename("renamed");
            host.Root.GetRequiredService<FailureSwitch>().Armed = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
            Assert.Equal(["pre:renamed"], host.Root.GetRequiredService<EventLog>().Entries);

            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(["pre:renamed", "post:renamed"], host.Root.GetRequiredService<EventLog>().Entries);
        Assert.Single(host.All<Shelf>());
        Assert.Single(host.All<OutboxMessage>());
        Assert.Equal(2, host.All<AuditTrailEntry>().Count - trailBefore);
    }

    [Fact]
    public async Task Save_failed_by_the_database_runs_the_post_save_handlers_on_retry()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host, shelves: 1);
        var existing = host.All<Shelf>().Single().Id;

        var (scope, db) = host.Open();
        using (scope)
        {
            (await db.Stores.SingleAsync(s => s.Id == id, Ct)).Rename("renamed");
            var duplicate = new Shelf { Id = existing, StoreId = id, Label = "duplicate" };
            db.Shelves.Add(duplicate);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct)); // primary key violation

            db.Entry(duplicate).State = EntityState.Detached;
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(["pre:renamed", "post:renamed"], host.Root.GetRequiredService<EventLog>().Entries);
        Assert.Equal(2, host.All<Shelf>().Count); // seeded + handler's
    }

    [Fact]
    public async Task Concurrency_conflict_given_up_drops_the_post_save_events()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host);

        var (s1, db1) = host.Open();
        var (s2, db2) = host.Open();
        using (s1)
        using (s2)
        {
            var mine = await db1.Stores.SingleAsync(s => s.Id == id, Ct);
            (await db2.Stores.SingleAsync(s => s.Id == id, Ct)).Name = "theirs";
            await db2.SaveChangesAsync(Ct);

            mine.Rename("mine");
            await Assert.ThrowsAsync<ConcurrencyConflictException>(() => db1.SaveChangesAsync(Ct));

            db1.ChangeTracker.Clear(); // give up
            db1.Stores.Add(new Store { Name = "unrelated" });
            await db1.SaveChangesAsync(Ct);
        }

        Assert.Equal(["pre:mine"], host.Root.GetRequiredService<EventLog>().Entries);
    }

    [Fact]
    public async Task Concurrency_conflict_leaves_no_change_history_state_behind_with_a_custom_sink()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        await using var provider = SinkOnlyProvider(connection);
        await using var s1 = provider.CreateAsyncScope();
        await using var s2 = provider.CreateAsyncScope();
        var db1 = s1.ServiceProvider.GetRequiredService<SinkOnlyContext>();
        var db2 = s2.ServiceProvider.GetRequiredService<SinkOnlyContext>();
        await db1.Database.EnsureCreatedAsync(Ct);
        db1.Counters.Add(new Counter { Id = 1 });
        await db1.SaveChangesAsync(Ct);

        (await db2.Counters.SingleAsync(Ct)).Value = 2;
        await db2.SaveChangesAsync(Ct);
        (await db1.Counters.SingleAsync(Ct)).Value = 1;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db1.SaveChangesAsync(Ct)); // no SaveChangesFailed

        db1.ChangeTracker.Clear();
        db1.Counters.Add(new Counter { Id = 2 });
        await db1.SaveChangesAsync(Ct);

        Assert.Equal(0, AuditTrailInterceptor.Depth(db1)); // the failed save's state was dropped, not left below
    }

    [Fact]
    public async Task Save_failed_while_saving_leaves_no_change_history_state_behind_with_a_custom_sink()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        await using var provider = SinkOnlyProvider(connection);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SinkOnlyContext>();
        await db.Database.EnsureCreatedAsync(Ct);

        db.Counters.Add(new Counter { Id = 1 });
        provider.GetRequiredService<FailureSwitch>().Armed = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct)); // after the capture
        Assert.Equal(0, AuditTrailInterceptor.Depth(db));

        provider.GetRequiredService<FailureSwitch>().Armed = true;
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        Assert.Equal(0, AuditTrailInterceptor.Depth(db));
    }

    private static ServiceProvider SinkOnlyProvider(SqliteConnection connection)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddSingleton<IAuditTrailSink>(new DiscardingSink());
        services.AddSingleton(new FailureSwitch());
        services.AddDbContext<SinkOnlyContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<SinkOnlyContext>().WithAudit().WithChangeHistory().UsingStaticUser("u")
            .WithInterceptor<ThrowOnceInterceptor>().Build();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Conflict_suppressed_by_a_singleton_interceptor_completes_once()
    {
        using var host = CrossFeatureHost.Build(suppressConflicts: true);
        var id = Seed(host);
        var trailBefore = host.All<AuditTrailEntry>().Count;

        var (s1, db1) = host.Open();
        var (s2, db2) = host.Open();
        using (s1)
        using (s2)
        {
            var mine = await db1.Stores.SingleAsync(s => s.Id == id, Ct);
            (await db2.Stores.SingleAsync(s => s.Id == id, Ct)).Name = "theirs";
            await db2.SaveChangesAsync(Ct);

            mine.Rename("mine");
            await db1.SaveChangesAsync(Ct); // conflict suppressed: the save completes (the store row is not updated)

            db1.Shelves.Add(new Shelf { StoreId = id, Label = "later" }); // a later, unrelated save
            await db1.SaveChangesAsync(Ct);
        }

        Assert.Equal(["pre:mine", "post:mine"], host.Root.GetRequiredService<EventLog>().Entries);
        Assert.DoesNotContain(host.All<AuditTrailEntry>().Skip(trailBefore), t => t.EntityKey.Contains("<generated>"));
        Assert.Single(host.All<OutboxMessage>());
    }

    [Fact]
    public void Sync_conflict_then_sync_retry_with_everything_on()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host, shelves: 1);
        var (s1, db1) = host.Open();
        var (s2, db2) = host.Open();
        using (s1)
        using (s2)
        {
            var mine = db1.Stores.Single(s => s.Id == id);
            db2.Stores.Single(s => s.Id == id).Name = "theirs";
            db2.SaveChanges();

            mine.Name = "mine";
            db1.Shelves.Add(new Shelf { StoreId = id, Label = "new" });
            Assert.Throws<ConcurrencyConflictException>(() => db1.SaveChanges());
            var entry = db1.Entry(mine);
            entry.OriginalValues.SetValues(entry.GetDatabaseValues()!);
            db1.SaveChanges();
            Assert.Equal(0, AuditTrailInterceptor.Depth(db1));
        }

        Assert.Equal(3, host.All<Store>().Single().Version);
        var trail = host.All<AuditTrailEntry>();
        Assert.DoesNotContain(trail, t => t.EntityKey.Contains("<generated>"));
        Assert.Equal(1, trail.Count(t => t.Action == AuditTrailActions.Added && t.EntityType.EndsWith("Shelf") && t.Changes!.Contains("\"new\"")));
    }

    [Fact]
    public void Sync_save_failed_by_the_database_drops_its_change_history_state_and_retries_cleanly()
    {
        using var host = CrossFeatureHost.Build();
        var id = Seed(host, shelves: 1);
        var existing = host.All<Shelf>().Single().Id;
        var trailBefore = host.All<AuditTrailEntry>().Count;

        var (scope, db) = host.Open();
        using (scope)
        {
            db.Stores.Single(s => s.Id == id).Name = "sync";
            var duplicate = new Shelf { Id = existing, StoreId = id, Label = "duplicate" };
            db.Shelves.Add(duplicate);
            Assert.Throws<DbUpdateException>(() => db.SaveChanges()); // SaveChangesFailed (synchronous)
            Assert.Equal(0, AuditTrailInterceptor.Depth(db));

            db.Entry(duplicate).State = EntityState.Detached;
            db.SaveChanges();
        }

        var trail = host.All<AuditTrailEntry>().Skip(trailBefore).ToList();
        Assert.Equal(nameof(Store), Assert.Single(trail).EntityType.Split('.')[^1]); // the failed attempt left no row
    }

    private sealed class DiscardingSink : IAuditTrailSink
    {
        public ValueTask WriteAsync(IReadOnlyList<AuditTrailEntry> entries, DbContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    public sealed class Counter
    {
        public int Id { get; set; }

        [ConcurrencyCheck]
        public int Value { get; set; }
    }

    private sealed class SinkOnlyContext(DbContextOptions<SinkOnlyContext> options) : DbContext(options)
    {
        public DbSet<Counter> Counters => Set<Counter>();
    }
}
