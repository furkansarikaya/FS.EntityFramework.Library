using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Repositories;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    public void Specific_and_entity_repositories_do_not_share_a_cache_entry()
    {
        using var host = TestHost.Build(services: s => s.AddScoped<IProductRepository, ProductRepository>());
        var uow = host.UnitOfWork;

        // Same entity: the entity/key repository and the specific repository are separate cache entries, whichever is first
        var specific = uow.GetRepository<IProductRepository>();
        var generic = uow.GetRepository<Product, int>();

        Assert.IsType<ProductRepository>(specific);
        Assert.IsType<BaseRepository<Product, int>>(generic);
        Assert.NotSame((object)specific, generic);
        Assert.Same(specific, uow.GetRepository<IProductRepository>());
        Assert.Same(generic, uow.GetRepository<Product, int>());
    }

    [Fact]
    public void Two_specific_repository_types_get_separate_cache_entries()
    {
        // Transient registrations: a re-resolve yields a new instance, so a shared cache entry (one evicting the other)
        // shows up as a different instance on the third call. The second repository is for another entity so that
        // assembly scanning tests still find one IRepository<Product, int> implementation
        using var host = TestHost.Build(services: s => s
            .AddTransient<IProductRepository, ProductRepository>()
            .AddTransient<ICategoryReadRepository, CategoryReadRepository>());
        var uow = host.UnitOfWork;

        var products = uow.GetRepository<IProductRepository>();
        var reads = uow.GetRepository<ICategoryReadRepository>();

        Assert.IsType<ProductRepository>(products);
        Assert.IsType<CategoryReadRepository>(reads);
        Assert.Same(products, uow.GetRepository<IProductRepository>());
        Assert.Same(reads, uow.GetRepository<ICategoryReadRepository>());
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

        var transaction = await uow.BeginTransactionAsync(Ct);
        Assert.Same(transaction, host.Db.Database.CurrentTransaction);
        host.Db.Products.Add(new Product { Name = "In transaction" });
        await uow.CommitTransactionAsync(Ct);

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(1, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task RollbackTransactionAsync_discards_saved_changes()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await uow.BeginTransactionAsync(Ct);
        host.Db.Products.Add(new Product { Name = "Rolled back" });
        await uow.SaveChangesAsync(Ct);
        await uow.RollbackTransactionAsync(Ct);

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task Duplicate_begin_and_commit_or_rollback_without_transaction_are_rejected()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        Assert.Equal("No transaction in progress",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => uow.CommitTransactionAsync(Ct))).Message);
        Assert.Equal("No transaction in progress",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => uow.RollbackTransactionAsync(Ct))).Message);

        await uow.BeginTransactionAsync(Ct);
        Assert.Equal("A transaction is already in progress",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => uow.BeginTransactionAsync(Ct))).Message);
        await uow.RollbackTransactionAsync(Ct);

        // a new transaction can start once the previous one ended
        await uow.BeginTransactionAsync(Ct);
        await uow.CommitTransactionAsync(Ct);
    }

    [Fact]
    public async Task Transaction_methods_pass_the_cancellation_token_to_EF_Core()
    {
        // Regression: IUnitOfWork had no overloads with a token, so the token never reached EF Core and a canceled
        // commit still saved and committed
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uow.BeginTransactionAsync(canceled.Token));
        Assert.Null(host.Db.Database.CurrentTransaction);

        await uow.BeginTransactionAsync(Ct);
        host.Db.Products.Add(new Product { Name = "canceled commit" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uow.CommitTransactionAsync(canceled.Token));
        Assert.Null(host.Db.Database.CurrentTransaction); // rolled back (without the canceled token) and ended
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));

        await uow.BeginTransactionAsync(Ct);
        await uow.SaveChangesAsync(Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uow.RollbackTransactionAsync(canceled.Token));
        Assert.Null(host.Db.Database.CurrentTransaction); // ended even though the rollback call was canceled
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

#pragma warning disable xUnit1051 // the overloads without a token are what this test covers
    [Fact]
    public async Task Transaction_methods_without_a_token_still_work()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await uow.BeginTransactionAsync();
        host.Db.Products.Add(new Product { Name = "kept" });
        await uow.CommitTransactionAsync();
        await uow.BeginTransactionAsync();
        host.Db.Products.Add(new Product { Name = "discarded" });
        await uow.SaveChangesAsync(Ct);
        await uow.RollbackTransactionAsync();

        Assert.Equal(["kept"], await host.FreshContext().Products.Select(p => p.Name).ToListAsync(Ct));
    }
#pragma warning restore xUnit1051

    [Fact]
    public async Task Errors_swallowed_while_disposing_are_logged()
    {
        // Regression: a failed rollback during disposal was written to Debug output only (invisible in Release)
        var logs = new LogCapture();
        using var host = TestHost.Build(services: s => s.AddSingleton<ILoggerProvider>(logs));

        // The registered unit of work uses the container's logger (Dispose)
        var uow = host.UnitOfWork;
        await BeginThenBreakConnection(uow);
        uow.Dispose();

        // An explicit logger (optional trailing constructor parameter) takes precedence (DisposeAsync)
        var explicitLogs = new LogCapture();
        using var factory = LoggerFactory.Create(b => b.AddProvider(explicitLogs));
        host.Connection.Open();
        var explicitUow = new UnitOfWorks.UnitOfWork(host.FreshContext(), host.Services, factory.CreateLogger<UnitOfWorks.UnitOfWork>());
        await BeginThenBreakConnection(explicitUow);
        await explicitUow.DisposeAsync();

        var error = Assert.Single(logs.Errors<UnitOfWorks.UnitOfWork>());
        Assert.Contains("rolling back", error.Message);
        Assert.NotNull(error.Exception);
        Assert.NotNull(Assert.Single(explicitLogs.Errors<UnitOfWorks.UnitOfWork>()).Exception);

        async Task BeginThenBreakConnection(IUnitOfWork unitOfWork)
        {
            await unitOfWork.BeginTransactionAsync(Ct);
            host.Connection.Close(); // ends the transaction under EF Core: its rollback now fails
        }
    }

    [Fact]
    public async Task A_failing_rollback_after_a_failed_commit_does_not_hide_the_commit_error()
    {
        // Regression: the rollback in CommitTransactionAsync's catch threw over the original exception
        var logs = new LogCapture();
        var breaker = new ConnectionBreakingSaveInterceptor();
        using var host = TestHost.Build(b => b.WithInterceptor<ConnectionBreakingSaveInterceptor>(),
            services: s => s.AddSingleton(breaker).AddSingleton<ILoggerProvider>(logs));
        var uow = host.UnitOfWork;

        await uow.BeginTransactionAsync(Ct);
        host.Db.Products.Add(new Product { Name = "never saved" });
        breaker.Armed = true;

        await Assert.ThrowsAsync<CommitFailedException>(() => uow.CommitTransactionAsync(Ct));

        var error = Assert.Single(logs.Errors<UnitOfWorks.UnitOfWork>());
        Assert.Contains(nameof(CommitFailedException), error.Message);
        Assert.NotNull(error.Exception);
        Assert.Null(host.Db.Database.CurrentTransaction);
    }

    private sealed class CommitFailedException() : Exception("save failed");

    /// <summary>When armed, closes the connection (so the rollback fails too) and fails the save.</summary>
    private sealed class ConnectionBreakingSaveInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Armed)
                return ValueTask.FromResult(result);
            eventData.Context!.Database.GetDbConnection().Close();
            throw new CommitFailedException();
        }
    }

    [Fact]
    public async Task CommitTransactionAsync_rolls_back_and_rethrows_when_saving_fails()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await uow.BeginTransactionAsync(Ct);
        host.Db.Products.Add(new Product { Name = "valid" });
        await uow.SaveChangesAsync(Ct);
        host.Db.Products.Add(new Product { Name = null! });

        await Assert.ThrowsAsync<DbUpdateException>(() => uow.CommitTransactionAsync(Ct));

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_commits_and_returns_the_result()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        var name = await uow.ExecuteInTransactionAsync(async token =>
        {
            await uow.GetRepository<Product, int>().AddAsync(new Product { Name = "tx" }, cancellationToken: token);
            return "tx";
        }, Ct);

        Assert.Equal("tx", name);
        Assert.Equal(1, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_rolls_back_when_the_operation_throws()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync<int>(async token =>
        {
            host.Db.Products.Add(new Product { Name = "lost" });
            await uow.SaveChangesAsync(token);
            throw new InvalidOperationException("operation failed");
        }, Ct));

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
        await Assert.ThrowsAsync<DbUpdateException>(() => uow.ExecuteInTransactionAsync(_ =>
        {
            host.Db.Products.Add(new Product { Name = null! });
            return Task.FromResult(1);
        }, Ct));

        Assert.Null(host.Db.Database.CurrentTransaction);
        // the unit of work is usable again
        host.Db.ChangeTracker.Clear();
        await uow.BeginTransactionAsync(Ct);
        await uow.RollbackTransactionAsync(Ct);
    }

    [Fact]
    public async Task Nested_ExecuteInTransactionAsync_is_rejected_and_rolls_back_the_outer_transaction()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync(async token =>
        {
            host.Db.Products.Add(new Product { Name = "outer" });
            await uow.SaveChangesAsync(token);
            return await uow.ExecuteInTransactionAsync(_ => Task.FromResult(2), token);
        }, Ct));

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_passes_its_token_to_the_operation_and_the_transaction()
    {
        // Regression: ExecuteInTransactionAsync took no token, so neither the operation nor Begin/Commit could be
        // canceled
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        var ran = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uow.ExecuteInTransactionAsync(_ =>
        {
            ran = true;
            return Task.CompletedTask;
        }, canceled.Token));
        Assert.False(ran); // BeginTransactionAsync got the canceled token

        using var cancelLater = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        CancellationToken seen = default;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uow.ExecuteInTransactionAsync(async token =>
        {
            seen = token;
            host.Db.Products.Add(new Product { Name = "canceled commit" });
            await cancelLater.CancelAsync(); // the commit sees the canceled token
        }, cancelLater.Token));

        Assert.Equal(cancelLater.Token, seen);
        Assert.Null(host.Db.Database.CurrentTransaction); // rolled back (without the canceled token) and ended
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_without_a_result_commits_and_any_result_type_is_accepted()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await uow.ExecuteInTransactionAsync(async token =>
            await uow.GetRepository<Product, int>().AddAsync(new Product { Name = "void" }, cancellationToken: token), Ct);
        // A reference type that is not IEquatable<T>: the old overload's constraint rejected it
        var product = await uow.ExecuteInTransactionAsync(token =>
            uow.GetRepository<Product, int>().AddAsync(new Product { Name = "entity" }, cancellationToken: token), Ct);

        Assert.Equal("entity", product.Name);
        Assert.Equal(2, await host.FreshContext().Products.CountAsync(Ct));
        Assert.Null(host.Db.Database.CurrentTransaction);
    }

    /// <summary>Retries <see cref="TransientProbeException"/> without waiting (the delay is zero).</summary>
    private sealed class RetryingStrategy(Microsoft.EntityFrameworkCore.Storage.ExecutionStrategyDependencies dependencies)
        : Microsoft.EntityFrameworkCore.Storage.ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientProbeException;
        protected override TimeSpan? GetNextDelay(Exception lastException) =>
            ExceptionsEncountered.Count <= MaxRetryCount ? TimeSpan.Zero : null;
    }

    private sealed class TransientProbeException() : Exception("transient");

    private static (TestDbContext Db, FS.EntityFramework.Library.UnitOfWorks.UnitOfWork UnitOfWork, ServiceProvider Services)
        RetryingUnitOfWork(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite(connection, sqlite => sqlite.ExecutionStrategy(d => new RetryingStrategy(d))).Options;
        var db = new TestDbContext(options);
        db.Database.EnsureCreated();
        var services = new ServiceCollection().BuildServiceProvider();
        return (db, new FS.EntityFramework.Library.UnitOfWorks.UnitOfWork(db, services), services);
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_runs_through_a_retrying_execution_strategy_and_retries_the_whole_operation()
    {
        // Regression: a retrying strategy (EnableRetryOnFailure) refused the transaction ExecuteInTransactionAsync began
        // ("does not support user-initiated transactions")
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var (db, uow, services) = RetryingUnitOfWork(connection);
        await using var _ = db;
        await using var __ = services;
        var attempts = 0;

        var name = await uow.ExecuteInTransactionAsync(async token =>
        {
            attempts++;
            var product = new Product { Name = $"attempt-{attempts}" };
            await uow.GetRepository<Product, int>().AddAsync(product, saveChanges: true, token);
            if (attempts == 1)
            {
                db.Products.Add(new Product { Name = "pending" }); // tracked, not saved: cleared before the retry
                throw new TransientProbeException(); // rolled back, then the whole operation runs again
            }
            Assert.DoesNotContain(db.ChangeTracker.Entries<Product>(), e => e.Entity.Name != product.Name);
            return product.Name;
        }, Ct);

        Assert.Equal(2, attempts);
        Assert.Equal("attempt-2", name);
        Assert.Null(db.Database.CurrentTransaction);
        // Only the second attempt is committed; the first attempt's row was rolled back
        Assert.Equal(["attempt-2"], await db.Products.AsNoTracking().Select(p => p.Name).ToListAsync(Ct));

        await uow.ExecuteInTransactionAsync(_ => Task.CompletedTask, Ct); // no transient failure: one run, no error
#pragma warning disable CS0618 // the obsolete overload goes through the strategy too
        Assert.Equal(3, await uow.ExecuteInTransactionAsync(() => Task.FromResult(3)));
#pragma warning restore CS0618
    }

    [Fact]
    public async Task With_a_retrying_strategy_pending_changes_made_before_ExecuteInTransactionAsync_are_refused()
    {
        // Regression: a retry cleared the tracker, so a change added before the call vanished while the call succeeded
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var (db, uow, services) = RetryingUnitOfWork(connection);
        await using var _ = db;
        await using var __ = services;
        db.Products.Add(new Product { Name = "before-call" });
        var ran = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uow.ExecuteInTransactionAsync(_ => { ran = true; return Task.CompletedTask; }, Ct));

        Assert.Contains("save or discard pending changes", error.Message);
        Assert.False(ran);                                    // nothing ran
        Assert.Null(db.Database.CurrentTransaction);          // no transaction begun
        Assert.True(db.ChangeTracker.HasChanges());           // the pending change is untouched
        await db.SaveChangesAsync(Ct);
        await uow.ExecuteInTransactionAsync(_ => Task.CompletedTask, Ct); // saved first: accepted
    }

    [Fact]
    public async Task With_the_default_strategy_pending_changes_made_before_ExecuteInTransactionAsync_are_committed()
    {
        using var host = TestHost.Build();
        host.Db.Products.Add(new Product { Name = "before-call" });

        await host.UnitOfWork.ExecuteInTransactionAsync(_ => Task.CompletedTask, Ct);

        Assert.Equal(["before-call"], await host.FreshContext().Products.Select(p => p.Name).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_rejected_nested_ExecuteInTransactionAsync_leaves_the_outer_transaction_alone()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        await uow.ExecuteInTransactionAsync(async token =>
        {
            await uow.GetRepository<Product, int>().AddAsync(new Product { Name = "outer" }, saveChanges: true, token);
            var nested = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync(_ => Task.CompletedTask, token));
            Assert.Equal("A transaction is already in progress", nested.Message);
            Assert.NotNull(host.Db.Database.CurrentTransaction); // the outer transaction is still open
        }, Ct);

        Assert.Equal(["outer"], await host.FreshContext().Products.Select(p => p.Name).ToListAsync(Ct));
    }

    [Fact]
    public async Task Default_ExecuteInTransactionAsync_of_a_custom_unit_of_work_passes_the_token_and_rolls_back()
    {
        // The default interface implementations, used by IUnitOfWork implementations other than UnitOfWork
        using var host = TestHost.Build();
        IUnitOfWork custom = new TokenRecordingUnitOfWork(host.UnitOfWork);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var token = source.Token;

        await custom.ExecuteInTransactionAsync(t =>
        {
            Assert.Equal(token, t);
            host.Db.Products.Add(new Product { Name = "kept" });
            return Task.CompletedTask;
        }, token);
        Assert.Equal([("begin", token), ("commit", token)], ((TokenRecordingUnitOfWork)custom).Calls);

        ((TokenRecordingUnitOfWork)custom).Calls.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => custom.ExecuteInTransactionAsync<int>(
            _ => throw new InvalidOperationException("operation failed"), token));
        Assert.Equal([("begin", token), ("rollback", CancellationToken.None)], ((TokenRecordingUnitOfWork)custom).Calls);
        await Assert.ThrowsAsync<ArgumentNullException>(() => custom.ExecuteInTransactionAsync(null!, token));
        await Assert.ThrowsAsync<ArgumentNullException>(() => custom.ExecuteInTransactionAsync<int>(null!, token));

        Assert.Null(host.Db.Database.CurrentTransaction);
        Assert.Equal(["kept"], await host.FreshContext().Products.Select(p => p.Name).ToListAsync(Ct));
    }

    /// <summary>An IUnitOfWork that is not UnitOfWork: forwards to one and records the transaction calls.</summary>
    private sealed class TokenRecordingUnitOfWork(IUnitOfWork inner) : IUnitOfWork
    {
        public List<(string Call, CancellationToken Token)> Calls { get; } = [];
        public TRepository GetRepository<TRepository>() where TRepository : class => inner.GetRepository<TRepository>();
        public IRepository<TEntity, TKey> GetRepository<TEntity, TKey>() where TEntity : FS.EntityFramework.Library.Common.BaseEntity<TKey> where TKey : IEquatable<TKey> =>
            inner.GetRepository<TEntity, TKey>();
        public Task<int> SaveChangesAsync() => inner.SaveChangesAsync(CancellationToken.None);
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken) => inner.SaveChangesAsync(cancellationToken);
        public Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginTransactionAsync() => BeginTransactionAsync(CancellationToken.None);
        public Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
        {
            Calls.Add(("begin", cancellationToken));
            return inner.BeginTransactionAsync(cancellationToken);
        }
        public Task CommitTransactionAsync() => CommitTransactionAsync(CancellationToken.None);
        public Task CommitTransactionAsync(CancellationToken cancellationToken)
        {
            Calls.Add(("commit", cancellationToken));
            return inner.CommitTransactionAsync(cancellationToken);
        }
        public Task RollbackTransactionAsync() => RollbackTransactionAsync(CancellationToken.None);
        public Task RollbackTransactionAsync(CancellationToken cancellationToken)
        {
            Calls.Add(("rollback", cancellationToken));
            return inner.RollbackTransactionAsync(cancellationToken);
        }
#pragma warning disable CS0618
        public Task<TKey> ExecuteInTransactionAsync<TKey>(Func<Task<TKey>> operation) where TKey : IEquatable<TKey> =>
            inner.ExecuteInTransactionAsync(operation);
#pragma warning restore CS0618
        public bool HasChanges => inner.HasChanges;
        public void DetachAllEntities() => inner.DetachAllEntities();
        public Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<TEntity> Entry<TEntity>(TEntity entity) where TEntity : class => inner.Entry(entity);
        public void Dispose() => inner.Dispose();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

#pragma warning disable CS0618 // the obsolete overload without a token is what this test covers
    [Fact]
    public async Task Obsolete_ExecuteInTransactionAsync_overload_still_commits_and_rolls_back()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;

        Assert.Equal(1, await uow.ExecuteInTransactionAsync(async () =>
        {
            await uow.GetRepository<Product, int>().AddAsync(new Product { Name = "kept" }, cancellationToken: Ct);
            return 1;
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInTransactionAsync<int>(async () =>
        {
            await uow.GetRepository<Product, int>().AddAsync(new Product { Name = "lost" }, saveChanges: true, Ct);
            throw new InvalidOperationException("operation failed");
        }));

        Assert.Equal(["kept"], await host.FreshContext().Products.Select(p => p.Name).ToListAsync(Ct));
        Assert.Null(host.Db.Database.CurrentTransaction);
    }
#pragma warning restore CS0618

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
    public async Task Dispose_blocks_further_repository_access_but_leaves_the_scoped_context_usable()
    {
        // Regression: Dispose disposed the DbContext, which belongs to the DI scope: every other service of the scope
        // (repositories, handlers, the application's own code) then got a disposed context
        using var host = TestHost.Build(services: s => s.AddScoped<IProductRepository, ProductRepository>());
        var uow = host.UnitOfWork;
        var db = host.Db;
        _ = uow.GetRepository<Product, int>();
        _ = uow.GetRepository<IProductRepository>();

        uow.Dispose();
        uow.Dispose(); // idempotent

        Assert.Throws<ObjectDisposedException>(() => uow.GetRepository<Product, int>());
        Assert.Throws<ObjectDisposedException>(() => uow.GetRepository<IProductRepository>());
        Assert.Same(db, host.Db);
        db.Products.Add(new Product { Name = "after" });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(1, await db.Products.CountAsync(Ct));
        Assert.Equal(1, await host.Services.GetRequiredService<IProductRepository>().CountAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task Dispose_with_an_empty_cache_and_no_transaction_leaves_the_context_usable()
    {
        using var host = TestHost.Build();
        var db = host.Db;

        host.UnitOfWork.Dispose();

        Assert.Equal(0, await db.Products.CountAsync(Ct));
        Assert.Null(db.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Dispose_rolls_back_a_transaction_left_open_and_the_context_carries_on_without_it()
    {
        using var host = TestHost.Build();
        var uow = host.UnitOfWork;
        var db = host.Db;
        await uow.BeginTransactionAsync(Ct);
        var transaction = db.Database.CurrentTransaction;
        db.Products.Add(new Product { Name = "uncommitted" });
        await uow.SaveChangesAsync(Ct);
        Assert.NotNull(transaction);

        uow.Dispose();

        Assert.Null(db.Database.CurrentTransaction);
        db.ChangeTracker.Clear();
        Assert.Equal(0, await db.Products.CountAsync(Ct));
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
        // The context can start and commit a new transaction of its own
        await using (var next = await db.Database.BeginTransactionAsync(Ct))
        {
            db.Products.Add(new Product { Name = "committed" });
            await db.SaveChangesAsync(Ct);
            await next.CommitAsync(Ct);
        }

        Assert.Equal(["committed"], await host.FreshContext().Products.Select(p => p.Name).ToListAsync(Ct));
    }

    private sealed class RollbackRecorder : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public List<string> Calls { get; } = [];

        public override void TransactionRolledBack(System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData) =>
            Calls.Add("sync");

        public override Task TransactionRolledBackAsync(System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Calls.Add("async");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task An_async_disposed_scope_rolls_back_an_open_transaction_asynchronously()
    {
        // Nit 7: ASP.NET Core disposes the request scope with DisposeAsync; the unit of work rolled back synchronously
        using var host = TestHost.Build(b => b.WithInterceptor<RollbackRecorder>(ServiceLifetime.Singleton));
        var recorder = host.Services.GetRequiredService<RollbackRecorder>();
        var scope = host.Services.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        Assert.IsAssignableFrom<IAsyncDisposable>(uow);
        Assert.True(typeof(IAsyncDisposable).IsAssignableFrom(typeof(FS.EntityFramework.Library.Infrastructure.DomainUnitOfWork)));
        await uow.BeginTransactionAsync(Ct);
        scope.ServiceProvider.GetRequiredService<TestDbContext>().Products.Add(new Product { Name = "uncommitted" });
        await uow.SaveChangesAsync(Ct);

        await scope.DisposeAsync();

        Assert.Equal(["async"], recorder.Calls);
        Assert.Equal(0, await host.FreshContext().Products.CountAsync(Ct));
        await ((IAsyncDisposable)uow).DisposeAsync(); // idempotent
        Assert.Equal(["async"], recorder.Calls);
    }

    [Fact]
    public async Task Async_disposal_through_IUnitOfWork_does_not_dispose_the_DI_owned_context()
    {
        using var host = TestHost.Build();
        await using var scope = host.Services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var context = scope.ServiceProvider.GetRequiredService<TestDbContext>();

        await using (unitOfWork)
        {
            Assert.IsAssignableFrom<IAsyncDisposable>(unitOfWork);
        }

        Assert.Empty(await context.Products.ToListAsync(Ct));
    }

    [Fact]
    public void Dispose_leaves_repositories_resolved_from_the_container_to_the_container()
    {
        // Regression: Dispose disposed every cached IDisposable repository, including the ones resolved from DI, which
        // belong to the scope: other services of the scope got a disposed repository, and the scope disposed it again
        using var host = TestHost.Build(services: s => s.AddScoped<DisposableRepository>());
        var scope = host.CreateScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var repository = uow.GetRepository<DisposableRepository>();
        var generic = uow.GetRepository<Product, int>(); // created by the unit of work itself

        uow.Dispose();

        Assert.Equal(0, repository.DisposeCount);
        Assert.Same(repository, scope.ServiceProvider.GetRequiredService<DisposableRepository>());
        Assert.IsType<BaseRepository<Product, int>>(generic);
        Assert.Throws<ObjectDisposedException>(() => uow.GetRepository<DisposableRepository>());

        scope.Dispose();

        Assert.Equal(1, repository.DisposeCount); // exactly once, by its owner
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

    public interface ICategoryReadRepository : IRepository<Category, int>;

    public sealed class CategoryReadRepository(TestDbContext context) : BaseRepository<Category, int>(context), ICategoryReadRepository;

    public sealed class ProductRepository(TestDbContext context) : BaseRepository<Product, int>(context), IProductRepository;

    public sealed class DisposableRepository : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }
}
