#pragma warning disable EF1001 // the contract test inspects EF Core's internal change tracker construction
using System.Reflection;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using FS.EntityFramework.Library.Tests.Specifications;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.SoftDelete;

/// <summary>
/// The deferred cascade timing on every registration style (pooled leases included), the termination of the
/// conversion loop, and a canary for the internal EF Core API the deferral uses.
/// </summary>
public sealed class SoftDeleteCascadeTimingTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public SoftDeleteCascadeTimingTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    private ServiceProvider Provider(Action<IServiceCollection> register, bool softDelete = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        register(services);
        var builder = services.AddFSEntityFramework<TestDbContext>();
        if (softDelete)
            builder.WithSoftDelete();
        builder.Build();
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreated();
        return provider;
    }

    private static (CascadeTiming, CascadeTiming) Timing(DbContext db) =>
        (db.ChangeTracker.CascadeDeleteTiming, db.ChangeTracker.DeleteOrphansTiming);

    private static readonly (CascadeTiming, CascadeTiming) Deferred = (CascadeTiming.OnSaveChanges, CascadeTiming.OnSaveChanges);
    private static readonly (CascadeTiming, CascadeTiming) Immediate = (CascadeTiming.Immediate, CascadeTiming.Immediate);

    private static void SetImmediate(DbContext db)
    {
        db.ChangeTracker.CascadeDeleteTiming = CascadeTiming.Immediate;
        db.ChangeTracker.DeleteOrphansTiming = CascadeTiming.Immediate;
    }

    // ===== Pooling (MAJOR 2) =====

    [Fact]
    public async Task Every_AddDbContextPool_lease_defers_cascades()
    {
        // Regression: EF Core restores the pool's snapshot (Immediate, taken before the tracker existed) on every
        // lease after the first, so pooled apps silently ran the restore fallback
        using var provider = Provider(s => s.AddDbContextPool<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 1));
        var instances = new HashSet<object>(ReferenceEqualityComparer.Instance);

        for (var lease = 1; lease <= 3; lease++)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            instances.Add(db);
            Assert.Equal(Deferred, Timing(db));
            if (lease == 2)
                SetImmediate(db); // the application's choice holds for its lease only
        }

        Assert.Single(instances); // one pooled instance, leased three times (plus the seed lease)
    }

    [Fact]
    public async Task Every_AddPooledDbContextFactory_lease_defers_cascades()
    {
        using var provider = Provider(s => s.AddPooledDbContextFactory<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 1));
        var factory = provider.GetRequiredService<IDbContextFactory<TestDbContext>>();
        var instances = new HashSet<object>(ReferenceEqualityComparer.Instance);

        for (var lease = 1; lease <= 3; lease++)
        {
            await using var db = lease % 2 == 0 ? await factory.CreateDbContextAsync(Ct) : factory.CreateDbContext();
            instances.Add(db);
            Assert.Equal(Deferred, Timing(db));
            if (lease == 2)
                SetImmediate(db);
        }

        Assert.Single(instances);
    }

    [Fact]
    public async Task A_pooled_lease_keeps_loaded_dependents_of_a_soft_deleted_principal_unchanged()
    {
        using var provider = Provider(s => s.AddDbContextPool<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 1));
        await using (var seed = provider.CreateAsyncScope())
            DomainRepositoryTests.SeedOrders(seed.ServiceProvider.GetRequiredService<TestDbContext>());

        for (var lease = 1; lease <= 2; lease++)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var order = await db.Orders.IncludeDeleted().Include(o => o.Lines).SingleAsync(o => o.Number == "A-1", Ct);
            db.Orders.Remove(order);
            Assert.All(order.Lines, l => Assert.Equal(EntityState.Unchanged, db.Entry(l).State));
            db.ChangeTracker.Clear();
        }
    }

    [Fact]
    public void Contexts_without_soft_delete_conversion_keep_EF_Core_defaults_even_when_pooled()
    {
        using var provider = Provider(s => s.AddDbContextPool<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 1), softDelete: false);
        for (var lease = 1; lease <= 2; lease++)
        {
            using var scope = provider.CreateScope();
            Assert.Equal(Immediate, Timing(scope.ServiceProvider.GetRequiredService<TestDbContext>()));
        }
    }

    private sealed class ImmediateContext : DbContext
    {
        public ImmediateContext(DbContextOptions<ImmediateContext> options) : base(options) => SetImmediate(this);
    }

    [Fact]
    public void A_timing_set_in_the_constructor_of_a_context_that_is_not_pooled_is_kept()
    {
        var services = new ServiceCollection();
        services.AddDbContext<ImmediateContext>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<ImmediateContext>().WithSoftDelete().Build();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        Assert.Equal(Immediate, Timing(scope.ServiceProvider.GetRequiredService<ImmediateContext>()));
    }

    // ===== Termination (CRITICAL 1) =====

    [Theory(Timeout = 10_000)] // hang guard: a regression fails here instead of hanging the run; never delays a pass
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_a_plain_principal_with_loaded_soft_deletable_dependents_terminates(bool alsoSoftDeleteTheOrder)
    {
        var ct = TestContext.Current.CancellationToken;
        // Regression: OrderLine (plain) -> LineRemark (ISoftDelete). The line stayed Deleted, every CascadeChanges()
        // cascaded to the converted remarks again, and SaveChanges never returned (100% CPU)
        using var provider = Provider(s => s.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection)));
        int lineId;
        await using (var seed = provider.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<TestDbContext>();
            DomainRepositoryTests.SeedOrders(db);
            var line = await db.OrderLines.OrderBy(l => l.Id).FirstAsync(ct);
            lineId = line.Id;
            db.Set<LineRemark>().AddRange(new LineRemark { OrderLineId = lineId, Text = "a" }, new LineRemark { OrderLineId = lineId, Text = "b" });
            await db.SaveChangesAsync(ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var line = await db.OrderLines.Include(l => l.Remarks).SingleAsync(l => l.Id == lineId, ct);
            db.OrderLines.Remove(line);
            if (alsoSoftDeleteTheOrder)
                db.Orders.Remove(await db.Orders.SingleAsync(o => o.Id == line.OrderId, ct));

            await db.SaveChangesAsync(ct);

            // The remarks go with their deleted line (as the database cascade would do); they are not soft-deleted
            Assert.All(line.Remarks, r => Assert.Equal(EntityState.Detached, db.Entry(r).State));
        }

        await using var check = provider.CreateAsyncScope();
        var fresh = check.ServiceProvider.GetRequiredService<TestDbContext>();
        Assert.False(await fresh.OrderLines.AnyAsync(l => l.Id == lineId, ct));
        Assert.Equal(0, await fresh.Set<LineRemark>().IgnoreQueryFilters().CountAsync(ct));
    }

    [Fact(Timeout = 10_000)]
    public async Task An_orphaned_soft_deletable_dependent_of_a_live_principal_is_soft_deleted_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = Provider(s => s.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection)));
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        DomainRepositoryTests.SeedOrders(db);
        var line = await db.OrderLines.OrderBy(l => l.Id).FirstAsync(ct);
        line.Remarks.Add(new LineRemark { Text = "a" });
        await db.SaveChangesAsync(ct);

        line.Remarks.Clear();
        await db.SaveChangesAsync(ct);

        var remark = await db.Set<LineRemark>().IgnoreQueryFilters().SingleAsync(ct);
        Assert.True(remark.IsDeleted);
    }

    // ===== Internal API canary =====

    [Fact]
    public void EF_Core_change_tracker_construction_still_matches_the_library_factory()
    {
        // FSChangeTrackerFactory replaces EF Core's internal IChangeTrackerFactory and calls an internal ChangeTracker
        // constructor. If an EF Core 11.x patch changes either, this fails with the reason (instead of a
        // MissingMethodException at the first ChangeTracker access in an application).
        Type[] parameters = [typeof(DbContext), typeof(IStateManager), typeof(IChangeDetector), typeof(IModel), typeof(IEntityEntryGraphIterator)];
        Assert.NotNull(typeof(ChangeTracker).GetConstructor(BindingFlags.Public | BindingFlags.Instance, parameters));
        Assert.Equal([typeof(ICurrentDbContext), typeof(IStateManager), typeof(IChangeDetector), typeof(IModel), typeof(IEntityEntryGraphIterator)],
            typeof(ChangeTrackerFactory).GetConstructors().Single().GetParameters().Select(p => p.ParameterType));

        using var provider = Provider(s => s.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection)));
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        Assert.IsType<FSChangeTrackerFactory>(db.GetService<IChangeTrackerFactory>());
        Assert.Equal(Deferred, Timing(db));
        // The tracker the library built works on the context's own state manager
        db.Products.Attach(new Product { Id = 42, Name = "p" });
        Assert.Equal(1, db.GetService<IStateManager>().Count);
        Assert.Single(db.ChangeTracker.Entries());
    }

    [Fact]
    public void Pooling_is_detected_for_both_pooled_registrations_and_only_for_them()
    {
        // Detected by the EF Core pool service's name (internal type): fails if EF Core renames it
        foreach (var (register, pooled) in new (Action<IServiceCollection>, bool)[]
                 {
                     (s => s.AddDbContextPool<TestDbContext>(o => o.UseSqlite(_connection)), true),
                     (s => s.AddPooledDbContextFactory<TestDbContext>(o => o.UseSqlite(_connection)), true),
                     (s => s.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection)), false),
                     (s => s.AddDbContextFactory<TestDbContext>(o => o.UseSqlite(_connection)), false)
                 })
        {
            var services = new ServiceCollection();
            register(services);
            Assert.Equal(pooled, FluentDependencyInjection.IsPooled(services, typeof(TestDbContext)));
        }
    }
}
