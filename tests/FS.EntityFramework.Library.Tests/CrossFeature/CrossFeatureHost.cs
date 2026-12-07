using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Outbox;
using FS.EntityFramework.Library.GuidV7.Extensions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.CrossFeature;

// ===== model: every feature at once (tenant, soft delete, audit, change history, versions, outbox, events) =====

public class Store : AggregateRoot<Guid>, ITenantEntity, ISoftDelete, ICreationAuditableEntity, IModificationAuditableEntity
{
    public string Name { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }

    public void Rename(string name)
    {
        Name = name;
        RaiseDomainEvent(new StoreRenamed(Id, name));
    }

    public void Close() => RaiseDomainEvent(new StoreClosed(Id));

    public void RelabelShelves(string label) => RaiseDomainEvent(new ShelvesRelabeled(Id, label));
}

/// <summary>Tenant, soft-deletable, audited, store-generated int key (trail fix-up path).</summary>
public class Shelf : BaseAuditableEntity<int>, ITenantEntity, ISoftDelete
{
    public Guid StoreId { get; set; }
    public string Label { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public sealed record StoreRenamed(Guid StoreId, string Name) : IIntegrationEvent
{
    public Guid EventId { get; init; } = Guid.CreateVersion7(TestHost.Start);
    public DateTime OccurredOn { get; init; } = TestHost.Start.UtcDateTime;
}

public sealed class StoreClosed(Guid storeId) : DomainEvent(TestHost.Start.UtcDateTime)
{
    public Guid StoreId { get; } = storeId;
}

public sealed class ShelvesRelabeled(Guid storeId, string label) : DomainEvent(TestHost.Start.UtcDateTime)
{
    public Guid StoreId { get; } = storeId;
    public string Label { get; } = label;
}

public class CrossFeatureDbContext(DbContextOptions<CrossFeatureDbContext> options) : DbContext(options)
{
    public DbSet<Store> Stores => Set<Store>();
    public DbSet<Shelf> Shelves => Set<Shelf>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Store>().Ignore(s => s.DomainEvents);
        modelBuilder.Entity<Shelf>().Ignore(s => s.DomainEvents);
        modelBuilder.Entity<Shelf>().HasOne<Store>().WithMany().HasForeignKey(s => s.StoreId); // cascade delete
        modelBuilder.ApplyTenantQueryFilters(this);
        modelBuilder.ApplySoftDeleteQueryFilters();
        modelBuilder.ApplyAuditTrail();
        modelBuilder.ApplyOutbox();
    }
}

public sealed class CurrentTenant : ITenantProvider
{
    public string? CurrentTenantId { get; set; } = "t1";
}

/// <summary>Pre-save handler: adds a shelf (no tenant set) to the renamed store.</summary>
public sealed class AddShelfOnRename(CrossFeatureDbContext db, EventLog log) : IDomainEventHandler<StoreRenamed>
{
    public Task Handle(StoreRenamed e, CancellationToken cancellationToken = default)
    {
        log.Add("pre:" + e.Name);
        db.Shelves.Add(new Shelf { StoreId = e.StoreId, Label = "from-handler" });
        return Task.CompletedTask;
    }
}

/// <summary>Pre-save handler: removes every shelf of the closed store (ISoftDelete).</summary>
public sealed class RemoveShelvesOnClose(CrossFeatureDbContext db) : IDomainEventHandler<StoreClosed>
{
    public async Task Handle(StoreClosed e, CancellationToken cancellationToken = default)
    {
        foreach (var shelf in await db.Shelves.Where(s => s.StoreId == e.StoreId).ToListAsync(cancellationToken))
            db.Shelves.Remove(shelf);
    }
}

/// <summary>Pre-save handler: changes every (unchanged) shelf of the store.</summary>
public sealed class RelabelShelvesHandler(CrossFeatureDbContext db) : IDomainEventHandler<ShelvesRelabeled>
{
    public async Task Handle(ShelvesRelabeled e, CancellationToken cancellationToken = default)
    {
        foreach (var shelf in await db.Shelves.Where(s => s.StoreId == e.StoreId).ToListAsync(cancellationToken))
            shelf.Label = e.Label;
    }
}

/// <summary>
/// Added in the AddDbContext options action, so its SavedChanges runs before the library's: once armed, it saves the
/// same context again from there (a save nested in the completion of another).
/// </summary>
public sealed class NestedSaveInterceptor : SaveChangesInterceptor
{
    public bool Armed { get; set; }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (Armed && eventData.Context is CrossFeatureDbContext db)
        {
            Armed = false;
            var store = await db.Stores.FirstAsync(cancellationToken);
            db.Shelves.Add(new Shelf { StoreId = store.Id, Label = "nested" });
            await db.SaveChangesAsync(cancellationToken);
        }

        return result;
    }
}

/// <summary>Scoped application interceptor (after the library) that throws once while saving.</summary>
public sealed class ThrowOnceInterceptor(FailureSwitch failure) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(SavingChanges(eventData, result));

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (failure.Armed)
        {
            failure.Armed = false;
            throw new InvalidOperationException("application interceptor failure");
        }

        return result;
    }
}

/// <summary>Singleton application interceptor (runs after the library's bridge) that suppresses every conflict.</summary>
public sealed class SuppressConflicts : SaveChangesInterceptor
{
    public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result) =>
        InterceptionResult.Suppress();

    public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(InterceptionResult.Suppress());
}

public sealed class FailureSwitch
{
    public bool Armed { get; set; }
}

public sealed class PostRename(EventLog log) : IDomainEventPostSaveHandler<StoreRenamed>
{
    public Task HandleAfterSave(StoreRenamed e, CancellationToken cancellationToken = default)
    {
        log.Add("post:" + e.Name);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Post-save handler that looks at what the library completed: the change history keys (fixed up) and the integration
/// events (removed from their entity once their outbox rows are saved).
/// </summary>
public sealed class InspectingPostRename(CrossFeatureDbContext db, EventLog log) : IDomainEventPostSaveHandler<StoreRenamed>
{
    public async Task HandleAfterSave(StoreRenamed e, CancellationToken cancellationToken = default)
    {
        var placeholders = await db.Set<AuditTrailEntry>().AsNoTracking()
            .CountAsync(t => t.EntityKey.Contains("<generated>"), cancellationToken);
        var pending = db.Stores.Local.Single(s => s.Id == e.StoreId).DomainEvents.Count;
        log.Add($"placeholders:{placeholders} pending-events:{pending}");
    }
}

/// <summary>Post-save handler that writes through the same context (e.g. a "last notified" marker).</summary>
public sealed class PostRenameSaves(CrossFeatureDbContext db) : IDomainEventPostSaveHandler<StoreRenamed>
{
    public async Task HandleAfterSave(StoreRenamed e, CancellationToken cancellationToken = default)
    {
        var store = await db.Stores.SingleAsync(s => s.Id == e.StoreId, cancellationToken);
        store.Name += "!";
        await db.SaveChangesAsync(cancellationToken);
    }
}

internal sealed class CrossFeatureHost : IDisposable
{
    public required SqliteConnection Connection { get; init; }
    public required ServiceProvider Root { get; init; }
    public required FakeTimeProvider Time { get; init; }

    public (IServiceScope Scope, CrossFeatureDbContext Db) Open(string? tenant = "t1")
    {
        var scope = Root.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenant>().CurrentTenantId = tenant;
        return (scope, scope.ServiceProvider.GetRequiredService<CrossFeatureDbContext>());
    }

    public List<T> All<T>() where T : class
    {
        var (scope, db) = Open();
        using (scope)
            return db.Set<T>().IgnoreQueryFilters().AsNoTracking().ToList();
    }

    public void Dispose()
    {
        Root.Dispose();
        Connection.Dispose();
    }

    /// <param name="pooled">AddDbContextPool (pool size 1) instead of AddDbContext.</param>
    /// <param name="savingPostHandler">Adds a post-save handler that saves the same context.</param>
    /// <param name="audit">WithAudit() and WithChangeHistory(); without them soft delete runs on its own.</param>
    /// <param name="interceptor">Added in the AddDbContext options action (before the library's interceptors).</param>
    /// <param name="inspectingPostHandler">Adds a post-save handler that logs what the library completed.</param>
    /// <param name="suppressConflicts">Adds the singleton <see cref="SuppressConflicts"/> interceptor.</param>
    public static CrossFeatureHost Build(bool pooled = false, bool savingPostHandler = false, bool audit = true,
        IInterceptor? interceptor = null, bool inspectingPostHandler = false, bool suppressConflicts = false)
    {
        var time = new FakeTimeProvider(TestHost.Start);
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton(new EventLog());
        services.AddScoped<CurrentTenant>();
        if (pooled)
            services.AddDbContextPool<CrossFeatureDbContext>(o => o.UseSqlite(connection), poolSize: 1);
        else
            services.AddDbContext<CrossFeatureDbContext>(o =>
            {
                o.UseSqlite(connection);
                if (interceptor != null)
                    o.AddInterceptors(interceptor);
            });
        services.AddScoped<DbContext>(sp => sp.GetRequiredService<CrossFeatureDbContext>());
        services.AddSingleton(new FailureSwitch());

        IFSEntityFrameworkBuilder builder = services.AddFSEntityFramework<CrossFeatureDbContext>();
        if (audit)
            builder = builder.WithAudit().WithChangeHistory().UsingStaticUser("u1");
        if (suppressConflicts)
            builder.WithInterceptor<SuppressConflicts>(ServiceLifetime.Singleton);
        var events = builder
            .WithSoftDelete()
            .WithInterceptor<ThrowOnceInterceptor>()
            .WithMultiTenancy(sp => sp.GetRequiredService<CurrentTenant>().CurrentTenantId)
            .WithOptimisticConcurrency()
            .WithGuidV7()
            .WithOutbox(o => o.RegisterType<StoreRenamed>("store.renamed"))
            .WithDomainEvents(o => o.MaxDispatchPasses = 3).UsingDefaultDispatcher()
            .WithHandler<StoreRenamed, AddShelfOnRename>()
            .WithHandler<StoreClosed, RemoveShelvesOnClose>()
            .WithHandler<ShelvesRelabeled, RelabelShelvesHandler>()
            .WithPostSaveHandler<StoreRenamed, PostRename>();
        if (savingPostHandler)
            events.WithPostSaveHandler<StoreRenamed, PostRenameSaves>();
        if (inspectingPostHandler)
            events.WithPostSaveHandler<StoreRenamed, InspectingPostRename>();
        events.Complete().Build();

        var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var harness = new CrossFeatureHost { Connection = connection, Root = root, Time = time };
        var (scope, db) = harness.Open();
        using (scope)
            db.Database.EnsureCreated();
        return harness;
    }
}

