using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Repositories;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.UnitOfWork;

public sealed class UnitOfWorkTests
{
    [Fact]
    public void GetRepository_returns_the_same_cached_instance_per_entity_and_key()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        var first = uow.GetRepository<Product, int>();
        var second = uow.GetRepository<Product, int>();
        var viaAlias = ((UnitOfWorks.UnitOfWork)uow).Repository<Product, int>();
        var other = uow.GetRepository<Category, int>();

        Assert.IsType<BaseRepository<Product, int>>(first);
        Assert.Same(first, second);
        Assert.Same(first, viaAlias);
        Assert.NotSame((object)first, other);
    }

    [Fact]
    public void GetRepository_prefers_a_registered_custom_repository()
    {
        using var host = TestHost.Build(b => b.WithCustomRepository<Product, int, ProductRepository>());

        var repository = host.UnitOfWork.GetRepository<Product, int>();

        Assert.IsType<ProductRepository>(repository);
        Assert.Same(repository, host.UnitOfWork.GetRepository<Product, int>());
    }

    [Fact]
    public void GetRepository_wraps_a_failing_custom_repository_registration()
    {
        using var host = TestHost.Build(services: s =>
            s.AddScoped<IRepository<Product, int>>(_ => throw new InvalidOperationException("broken registration")));

        var ex = Assert.Throws<InvalidOperationException>(() => host.UnitOfWork.GetRepository<Product, int>());

        Assert.Contains("Failed to create repository for entity type Product with key type Int32", ex.Message);
        Assert.Equal("broken registration", ex.InnerException!.Message);
    }

    [Fact]
    public void GetRepository_of_a_specific_type_resolves_and_caches_it()
    {
        using var host = TestHost.Build(services: s => s.AddScoped<IProductRepository, ProductRepository>());

        var repository = host.UnitOfWork.GetRepository<IProductRepository>();

        Assert.IsType<ProductRepository>(repository);
        Assert.Same(repository, host.UnitOfWork.GetRepository<IProductRepository>());
    }

    [Fact]
    public void GetRepository_of_an_unregistered_specific_type_explains_how_to_register_it()
    {
        using var host = TestHost.Build();

        var ex = Assert.Throws<InvalidOperationException>(() => host.UnitOfWork.GetRepository<IProductRepository>());

        Assert.StartsWith("Repository of type 'IProductRepository' is not registered", ex.Message);
        Assert.Contains("services.AddScoped<IYourRepository, YourRepository>()", ex.Message);
    }

    [Fact]
    public void GetRepository_of_an_unregistered_type_still_explains_when_other_repositories_are_registered()
    {
        using var host = TestHost.Build(services: s => s.AddScoped<IProductRepository, ProductRepository>());

        var ex = Assert.Throws<InvalidOperationException>(() => host.UnitOfWork.GetRepository<IUnusedRepository>());

        Assert.StartsWith("Repository of type 'IUnusedRepository' is not registered", ex.Message);
    }

    [Fact]
    public void The_assembly_scan_for_the_not_registered_message_exists_only_in_debug_builds()
    {
        // Regression: Release builds scanned every type of every loaded assembly on a cache miss and then discarded
        // the result (it is only printed under DEBUG). The scan is now compiled into DEBUG builds only.
        var scan = typeof(FS.EntityFramework.Library.UnitOfWorks.UnitOfWork).GetMethod("GetRegisteredRepositoryServices",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
#if DEBUG
        Assert.NotNull(scan);
#else
        Assert.Null(scan);
#endif
    }

    [Fact]
    public async Task SaveChangesAsync_overloads_save_and_report_written_rows()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;
        host.Db.Products.Add(new Product { Name = "One" });
        Assert.True(uow.HasChanges);

#pragma warning disable xUnit1051 // the overload without a token is under test
        Assert.Equal(1, await uow.SaveChangesAsync());
#pragma warning restore xUnit1051
        Assert.False(uow.HasChanges);

        host.Db.Products.Add(new Product { Name = "Two" });
        Assert.Equal(1, await uow.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task SaveChangesAsync_overloads_propagate_failures()
    {
        using var host = TestHost.Build();
        host.Db.Products.Add(new Product { Name = null! });

#pragma warning disable xUnit1051 // the overload without a token is under test
        await Assert.ThrowsAsync<DbUpdateException>(() => host.UnitOfWork.SaveChangesAsync());
#pragma warning restore xUnit1051
        await Assert.ThrowsAsync<DbUpdateException>(() => host.UnitOfWork.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task CommitTransactionAsync_saves_pending_changes_and_commits()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        var transaction = await uow.BeginTransactionAsync();
        Assert.Same(transaction, host.Db.Database.CurrentTransaction);
        host.Db.Products.Add(new Product { Name = "In transaction" });
        await uow.CommitTransactionAsync();

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(1, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task RollbackTransactionAsync_discards_saved_changes()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await uow.BeginTransactionAsync();
        host.Db.Products.Add(new Product { Name = "Rolled back" });
        await uow.SaveChangesAsync(Ct);
        await uow.RollbackTransactionAsync();

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task Duplicate_begin_and_commit_or_rollback_without_transaction_are_rejected()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        Assert.Equal("No transaction in progress",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => uow.CommitTransactionAsync())).Message);
        Assert.Equal("No transaction in progress",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => uow.RollbackTransactionAsync())).Message);

        await uow.BeginTransactionAsync();
        Assert.Equal("A transaction is already in progress",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => uow.BeginTransactionAsync())).Message);
        await uow.RollbackTransactionAsync();

        // a new transaction can start once the previous one ended
        await uow.BeginTransactionAsync();
        await uow.CommitTransactionAsync();
    }

    [Fact]
    public async Task CommitTransactionAsync_rolls_back_and_rethrows_when_saving_fails()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await uow.BeginTransactionAsync();
        host.Db.Products.Add(new Product { Name = "valid" });
        await uow.SaveChangesAsync(Ct);
        host.Db.Products.Add(new Product { Name = null! });

        await Assert.ThrowsAsync<DbUpdateException>(() => uow.CommitTransactionAsync());

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_commits_and_returns_the_result()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        var name = await uow.ExecuteInTransactionAsync(async () =>
        {
            await uow.GetRepository<Product, int>().AddAsync(new Product { Name = "tx" }, cancellationToken: Ct);
            return "tx";
        });

        Assert.Equal("tx", name);
        Assert.Equal(1, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_rolls_back_when_the_operation_throws()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync<int>(async () =>
        {
            host.Db.Products.Add(new Product { Name = "lost" });
            await uow.SaveChangesAsync(Ct);
            throw new InvalidOperationException("operation failed");
        }));

        Assert.Equal("operation failed", ex.Message);
        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_surfaces_the_commit_failure_not_a_secondary_rollback_error()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        // The operation succeeds, but the commit's SaveChanges fails (NOT NULL constraint)
        await Assert.ThrowsAsync<DbUpdateException>(() => uow.ExecuteInTransactionAsync(() =>
        {
            host.Db.Products.Add(new Product { Name = null! });
            return Task.FromResult(1);
        }));

        Assert.Null(host.Db.Database.CurrentTransaction);
        // the unit of work is usable again
        host.Db.ChangeTracker.Clear();
        await uow.BeginTransactionAsync();
        await uow.RollbackTransactionAsync();
    }

    [Fact]
    public async Task Nested_ExecuteInTransactionAsync_is_rejected_and_rolls_back_the_outer_transaction()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync(async () =>
        {
            host.Db.Products.Add(new Product { Name = "outer" });
            await uow.SaveChangesAsync(Ct);
            return await uow.ExecuteInTransactionAsync(() => Task.FromResult(2));
        }));

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task DetachAllEntities_and_Entry_expose_change_tracking()
    {
        using var host = TestHost.Build();
        Seed.Products(host.Db);
        var uow = host.UnitOfWork;
        var alpha = await uow.GetRepository<Product, int>().GetByIdAsync(1, cancellationToken: Ct);
        alpha!.Name = "changed";

        Assert.Equal(EntityState.Modified, uow.Entry(alpha).State);
        uow.DetachAllEntities();

        Assert.Equal(EntityState.Detached, uow.Entry(alpha).State);
        Assert.False(uow.HasChanges);
    }

    [Fact]
    public async Task Dispose_disposes_the_context_and_blocks_further_repository_access()
    {
        using var host = TestHost.Build(services: s => s.AddScoped<IProductRepository, ProductRepository>());
        var uow = host.UnitOfWork;
        var db = host.Db;
        _ = uow.GetRepository<Product, int>();
        _ = uow.GetRepository<IProductRepository>();
        await uow.BeginTransactionAsync();

        uow.Dispose();
        uow.Dispose(); // idempotent

        Assert.Throws<ObjectDisposedException>(() => uow.GetRepository<Product, int>());
        Assert.Throws<ObjectDisposedException>(() => uow.GetRepository<IProductRepository>());
        Assert.Throws<ObjectDisposedException>(() => db.Products.Count());
    }

    [Fact]
    public void Dispose_with_an_empty_cache_and_no_transaction_disposes_the_context()
    {
        using var host = TestHost.Build();
        var db = host.Db;

        host.UnitOfWork.Dispose();

        Assert.Throws<ObjectDisposedException>(() => db.Products.Count());
    }

    [Fact]
    public void Dispose_disposes_cached_disposable_repositories_and_survives_their_failures()
    {
        using var host = TestHost.Build(services: s =>
        {
            s.AddScoped<DisposableRepository>();
            s.AddScoped<ThrowingDisposableRepository>();
        });
        var uow = host.UnitOfWork;
        var disposable = uow.GetRepository<DisposableRepository>();
        _ = uow.GetRepository<ThrowingDisposableRepository>();

        uow.Dispose();

        Assert.True(disposable.Disposed);
    }

    [Fact]
    public async Task UnitOfWork_built_from_a_container_without_metrics_or_clock_works()
    {
        using var host = TestHost.Build();
        var bare = new UnitOfWorks.UnitOfWork(host.Db, new ServiceCollection().BuildServiceProvider());

        await bare.GetRepository<Product, int>().AddAsync(new Product { Name = "bare" }, true, Ct);

        Assert.Equal(1, await host.FreshContext().Products.CountAsync(Ct));
    }

    // ===== helpers =====

    public interface IProductRepository : IRepository<Product, int>;

    public interface IUnusedRepository;

    public sealed class ProductRepository(TestDbContext context) : BaseRepository<Product, int>(context), IProductRepository;

    public sealed class DisposableRepository : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    /// <summary>Throws on the first Dispose (the unit of work's), not on the container's later one.</summary>
    public sealed class ThrowingDisposableRepository : IDisposable
    {
        private bool _thrown;

        public void Dispose()
        {
            if (_thrown) return;
            _thrown = true;
            throw new InvalidOperationException("dispose failure");
        }
    }
}
