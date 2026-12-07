using FS.EntityFramework.Library.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Concurrent;
using System.Diagnostics;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FS.EntityFramework.Library.UnitOfWorks;

/// <summary>
/// Implementation of the Unit of Work pattern that coordinates multiple repositories
/// and manages database transactions and change tracking
/// </summary>
/// <param name="context">The Entity Framework context</param>
/// <param name="serviceProvider">The service provider for dependency injection</param>
/// <param name="logger">
/// Logger for errors that cleanup swallows (rollback or repository disposal failing during dispose). When null, the
/// <see cref="ILogger{TCategoryName}"/> registered in <paramref name="serviceProvider"/> is used, or nothing is logged.
/// </param>
public class UnitOfWork(DbContext context, IServiceProvider serviceProvider, ILogger<UnitOfWork>? logger = null)
    : IUnitOfWork, IAsyncDisposable
{
    /// <summary>
    /// Logger for errors swallowed during cleanup (the given logger, the registered one, or a no-op logger).
    /// </summary>
    private readonly ILogger _logger =
        logger ?? serviceProvider.GetService<ILogger<UnitOfWork>>() ?? NullLogger<UnitOfWork>.Instance;

    /// <summary>
    /// Optional metrics instance (null when metrics are not enabled)
    /// </summary>
    private readonly FSEntityFrameworkMetrics? _metrics = serviceProvider.GetService<FSEntityFrameworkMetrics>();

    /// <summary>
    /// Clock for cache bookkeeping and for repositories created by this unit of work
    /// (the registered <see cref="TimeProvider"/>, or <see cref="TimeProvider.System"/>).
    /// </summary>
    private readonly TimeProvider _timeProvider = serviceProvider.GetTimeProviderOrSystem();
    private readonly bool _tracingEnabled = serviceProvider.GetService<TracingEnabled>() != null;

    /// <summary>
    /// The context this unit of work works on: domain repositories take theirs from here, so a repository and its unit
    /// of work can never be bound to different contexts.
    /// </summary>
    internal DbContext Context => context;

    /// <summary>
    /// Thread-safe repository cache with proper lifecycle management.
    /// Uses weak references to prevent memory leaks and supports safe disposal.
    /// </summary>
    private readonly ConcurrentDictionary<RepositoryCacheKey, RepositoryCacheEntry> _repositoryCache = new();

    /// <summary>
    /// Lock object for thread-safe repository creation when cache misses occur.
    /// Prevents multiple threads from creating the same repository simultaneously.
    /// </summary>
    private readonly Lock _repositoryCreationLock = new();

    /// <summary>
    /// The current database transaction (if any)
    /// </summary>
    private IDbContextTransaction? _currentTransaction;

    /// <summary>
    /// Flag indicating whether the object has been disposed
    /// </summary>
    private bool _disposed;

    // ===== GENERIC REPOSITORY ACCESS =====

    /// <summary>
    /// Gets a specific repository implementation by type from the service container with enhanced safety.
    /// This method provides robust error handling and clear diagnostics for dependency injection issues.
    /// Includes caching for performance optimization and comprehensive validation for production reliability.
    /// </summary>
    /// <typeparam name="TRepository">The repository type to resolve</typeparam>
    /// <returns>The repository instance</returns>
    /// <exception cref="InvalidOperationException">Thrown when repository cannot be resolved or is not registered</exception>
    /// <exception cref="ObjectDisposedException">Thrown when UnitOfWork has been disposed</exception>
    public TRepository GetRepository<[DynamicallyAccessedMembers(TrimAnnotations.Service)] TRepository>() where TRepository : class
    {
        // Ensure the unit of work is not disposed.
        ThrowIfDisposed();

        var repositoryType = typeof(TRepository);

        // Create cache key for specific repository types
        // We use a different cache key format to distinguish from generic repositories
        var cacheKey = CreateSpecificRepositoryCacheKey(repositoryType);

        // Try to get from cache first (performance optimization)
        if (_repositoryCache.TryGetValue(cacheKey, out var cachedEntry))
        {
            if (cachedEntry.IsValid && cachedEntry.Repository is TRepository cachedRepo)
            {
                return cachedRepo;
            }
            else
            {
                // Remove invalid cache entry
                _repositoryCache.TryRemove(cacheKey, out _);
            }
        }

        // Cache miss - resolve from dependency injection with thread safety
        return ResolveAndCacheSpecificRepository<TRepository>(cacheKey, repositoryType);
    }

    /// <summary>
    /// Gets a repository for the specified entity type with enhanced caching and safety.
    /// This method ensures thread-safe creation and proper lifecycle management of repositories.
    /// </summary>
    /// <typeparam name="TEntity">The entity type</typeparam>
    /// <typeparam name="TKey">The entity's primary key type</typeparam>
    /// <returns>A repository instance for the entity</returns>
    public IRepository<TEntity, TKey> GetRepository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity, TKey>()
        where TEntity : BaseEntity<TKey>
        where TKey : IEquatable<TKey>
    {
        // Check whether the unit of work is disposed.
        ThrowIfDisposed();

        // Create a robust cache key that prevents collisions
        var cacheKey = CreateSecureRepositoryCacheKey<TEntity, TKey>();

        // Try to get from cache first (fast path)
        if (_repositoryCache.TryGetValue(cacheKey, out var cachedEntry))
        {
            // Validate that cached repository is still alive and valid
            if (cachedEntry.IsValid && cachedEntry.Repository != null)
            {
                _metrics?.RecordCacheHit();
                return (IRepository<TEntity, TKey>)cachedEntry.Repository;
            }
            else
            {
                // Remove invalid entry from cache
                _repositoryCache.TryRemove(cacheKey, out _);
            }
        }

        // Cache miss or invalid entry - create new repository with thread safety
        _metrics?.RecordCacheMiss();
        return CreateAndCacheRepository<TEntity, TKey>(cacheKey);
    }

    /// <summary>
    /// Gets a generic repository for entities without specific repository implementation.
    /// This method provides access to IRepository&lt;TEntity, TKey&gt;.
    /// </summary>
    /// <typeparam name="TEntity">The entity type</typeparam>
    /// <typeparam name="TKey">The entity's primary key type</typeparam>
    /// <returns>A repository instance for the entity</returns>
    public IRepository<TEntity, TKey> Repository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity, TKey>()
        where TEntity : BaseEntity<TKey>
        where TKey : IEquatable<TKey>
    {
        // Use the same caching strategy for consistency
        return GetRepository<TEntity, TKey>();
    }


    // ===== PERSISTENCE OPERATIONS =====

    /// <summary>
    /// Saves all pending changes across all repositories to the database
    /// </summary>
    /// <returns>The number of state entries written to the database</returns>
    public Task<int> SaveChangesAsync() => SaveChangesAsync(CancellationToken.None);

    /// <summary>
    /// Saves all pending changes across all repositories to the database
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The number of state entries written to the database</returns>
    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken)
    {
        using var activity = FSEntityFrameworkTracing.StartActivity(_tracingEnabled, "fs.efcore.unit_of_work.save_changes");
        try
        {
            var result = await context.SaveChangesAsync(cancellationToken);
            _metrics?.RecordSaveChanges(true);
            return result;
        }
        catch (Exception exception)
        {
            activity?.SetError(exception);
            _metrics?.RecordSaveChanges(false, FSEntityFrameworkTracing.ErrorType(exception));
            throw;
        }
    }

    // ===== TRANSACTION MANAGEMENT =====
    /// <summary>
    /// Begins a database transaction.
    /// </summary>
    /// <returns>The database transaction.</returns>
    public Task<IDbContextTransaction> BeginTransactionAsync() => BeginTransactionAsync(CancellationToken.None);

    /// <summary>
    /// Begins a database transaction; <paramref name="cancellationToken"/> is passed to EF Core.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The database transaction.</returns>
    public async Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        using var activity = StartTransactionActivity("begin");
        try
        {
            if (_currentTransaction != null)
                throw new InvalidOperationException("A transaction is already in progress");

            // Events held for a transaction that ended without a dispatch must not run on this one's commit
            Events.PostSaveDomainEvents.DiscardStale(context);
            _currentTransaction = await context.Database.BeginTransactionAsync(cancellationToken);
            _metrics?.RecordTransaction("begin");
            return _currentTransaction;
        }
        catch (Exception exception)
        {
            activity?.SetError(exception);
            throw;
        }
    }

    /// <summary>
    /// Saves the pending changes and commits the current transaction.
    /// </summary>
    public Task CommitTransactionAsync() => CommitTransactionAsync(CancellationToken.None);

    /// <summary>
    /// Saves the pending changes and commits the current transaction; <paramref name="cancellationToken"/> is passed
    /// to the save and the commit. When either fails (also when it is canceled) the transaction is rolled back
    /// without the token, so the rollback itself is not canceled, and ended; the original exception is rethrown even
    /// when the rollback fails too (that failure is logged).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task CommitTransactionAsync(CancellationToken cancellationToken)
    {
        using var activity = StartTransactionActivity("commit");
        if (_currentTransaction == null)
        {
            var exception = new InvalidOperationException("No transaction in progress");
            activity?.SetError(exception);
            throw exception;
        }

        var committed = new Events.PostSaveDomainEvents.TransactionKey(_currentTransaction.TransactionId, null);
        try
        {
            await SaveChangesAsync(cancellationToken);
            await _currentTransaction.CommitAsync(cancellationToken);
            _metrics?.RecordTransaction("commit");
        }
        catch (Exception commitError)
        {
            activity?.SetError(commitError);
            try
            {
                await RollbackTransactionAsync(CancellationToken.None);
            }
            catch (Exception rollbackError)
            {
                // A failing rollback (broken connection) must not hide why the commit failed
                _logger.LogError(rollbackError, "Error rolling back the UnitOfWork transaction after a failed commit ({CommitError})",
                    commitError.GetType().Name);
            }
            throw;
        }
        finally
        {
            if (_currentTransaction != null)
            {
                await _currentTransaction.DisposeAsync();
                _currentTransaction = null;
            }
        }

        // Committed: the post-save domain event handlers of the saves in this transaction (only) can run now
        await Events.PostSaveDomainEvents.DispatchAsync(context, committed, cancellationToken);
    }

    /// <summary>
    /// Rolls back the current transaction.
    /// </summary>
    public Task RollbackTransactionAsync() => RollbackTransactionAsync(CancellationToken.None);

    /// <summary>
    /// Rolls back the current transaction; <paramref name="cancellationToken"/> is passed to EF Core. The transaction
    /// is ended (disposed) even when the rollback fails or is canceled.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task RollbackTransactionAsync(CancellationToken cancellationToken)
    {
        using var activity = StartTransactionActivity("rollback");
        if (_currentTransaction == null)
        {
            var exception = new InvalidOperationException("No transaction in progress");
            activity?.SetError(exception);
            throw exception;
        }

        var rolledBack = new Events.PostSaveDomainEvents.TransactionKey(_currentTransaction.TransactionId, null);
        try
        {
            await _currentTransaction.RollbackAsync(cancellationToken);
            _metrics?.RecordTransaction("rollback");
        }
        catch (Exception exception)
        {
            activity?.SetError(exception);
            throw;
        }
        finally
        {
            await _currentTransaction.DisposeAsync();
            _currentTransaction = null;
            // Rolled back (or abandoned): the saves in this transaction never happened for post-save handlers
            Events.PostSaveDomainEvents.Take(context, rolledBack);
        }
    }

    private Activity? StartTransactionActivity(string operation)
    {
        var activity = FSEntityFrameworkTracing.StartActivity(_tracingEnabled, "fs.efcore.unit_of_work.transaction." + operation);
        activity?.SetTag(FSEntityFrameworkMetrics.TransactionOperationTag, operation);
        return activity;
    }

    /// <summary>
    /// Execute operation in transaction.
    /// </summary>
    [Obsolete("Use ExecuteInTransactionAsync(Func<CancellationToken, Task<TResult>>, CancellationToken): it passes a cancellation token and does not constrain the result type.")]
    public Task<TKey> ExecuteInTransactionAsync<TKey>(Func<Task<TKey>> operation) where TKey : IEquatable<TKey>
    {
        ArgumentNullException.ThrowIfNull(operation);
        return ExecuteInTransactionAsync(_ => operation(), CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await ExecuteInTransactionAsync(async token =>
        {
            await operation(token);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs through the context's execution strategy (<c>Database.CreateExecutionStrategy()</c>), so it also works with a
    /// retrying strategy (for example <c>EnableRetryOnFailure()</c>), which refuses transactions begun outside it. On a
    /// transient failure such a strategy rolls back and runs the whole operation again, in a new transaction. Before a
    /// repeated attempt the change tracker is cleared (<c>ChangeTracker.Clear()</c>): what the failed attempt saved was
    /// rolled back in the database but would still be tracked as saved. So the operation must be repeatable: load or
    /// create the entities it changes inside it, and do not rely on entities tracked before the call (they are Detached
    /// after a retry). Unsaved changes made before the call would be lost by that clear, so with a retrying strategy the
    /// call throws <see cref="InvalidOperationException"/> before anything runs when the context has pending changes.
    /// When the connection fails while committing, the strategy cannot know whether the commit succeeded and runs the
    /// operation again: it must be idempotent. Post-save domain events held for the failed transaction are discarded.
    /// With the default (non-retrying) strategy the operation runs once, nothing is cleared and pending changes made
    /// before the call are saved by the commit.
    /// </remarks>
    public async Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var strategy = context.Database.CreateExecutionStrategy();
        // A retry clears the tracker: unsaved changes made before the call would vanish while the call reports success
        if (strategy.RetriesOnFailure && context.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "The context has pending changes: save or discard pending changes before ExecuteInTransactionAsync with a " +
                "retrying execution strategy (a retry clears the change tracker, so they would be lost).");
        var attempt = 0;
        return await strategy.ExecuteAsync(operation, async (op, token) =>
        {
            // A repeated attempt (retrying strategy): the entries of the failed one were rolled back in the database
            if (++attempt > 1)
                context.ChangeTracker.Clear();
            return await RunInTransactionAsync(op, token);
        }, cancellationToken);
    }

    /// <summary>One attempt of <see cref="ExecuteInTransactionAsync{TResult}(Func{CancellationToken, Task{TResult}}, CancellationToken)"/>.</summary>
    private async Task<TResult> RunInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        // Outside the try: a nested call fails here and must not roll back the outer transaction
        await BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await operation(cancellationToken);
            await CommitTransactionAsync(cancellationToken);
            return result;
        }
        catch
        {
            // CommitTransactionAsync already rolled back and ended the transaction when it failed: rolling back
            // again would throw "No transaction in progress" and hide the original exception. The rollback is not
            // canceled (as in CommitTransactionAsync): a canceled rollback would leave the transaction open.
            if (_currentTransaction != null)
                await RollbackTransactionAsync(CancellationToken.None);
            throw;
        }
    }

    // ===== CHANGE TRACKING =====

    /// <summary>
    /// Check if context has pending changes.
    /// </summary>
    public bool HasChanges => context.ChangeTracker.HasChanges();

    /// <summary>
    /// Detach all tracked entities.
    /// </summary>
    public void DetachAllEntities()
    {
        var entries = context.ChangeTracker.Entries().ToList();
        foreach (var entry in entries)
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Gets the entity entry for the specified entity for state management
    /// </summary>
    /// <typeparam name="TEntity">The entity type</typeparam>
    /// <param name="entity">The entity instance</param>
    /// <returns>The entity entry</returns>
    public EntityEntry<TEntity> Entry<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity>(TEntity entity) where TEntity : class
    {
        return context.Entry(entity);
    }

    /// <summary>
    /// Creates an unambiguous cache key from the runtime entity and key types.
    /// </summary>
    /// <typeparam name="TEntity">The entity type</typeparam>
    /// <typeparam name="TKey">The entity's primary key type</typeparam>
    /// <returns>A cache key containing the entity and key <see cref="Type"/> instances.</returns>
    private static RepositoryCacheKey CreateSecureRepositoryCacheKey<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity, TKey>()
        where TEntity : BaseEntity<TKey>
        where TKey : IEquatable<TKey>
    {
        return new RepositoryCacheKey(typeof(TEntity), typeof(TKey), null);
    }

    /// <summary>
    /// Creates and caches a new repository with thread-safe double-checked locking pattern.
    /// This method ensures that only one repository is created per type even under high concurrency.
    /// </summary>
    /// <typeparam name="TEntity">The entity type</typeparam>
    /// <typeparam name="TKey">The entity's primary key type</typeparam>
    /// <param name="cacheKey">The cache key for the repository</param>
    /// <returns>A newly created and cached repository instance</returns>
    private IRepository<TEntity, TKey> CreateAndCacheRepository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity, TKey>(RepositoryCacheKey cacheKey)
        where TEntity : BaseEntity<TKey>
        where TKey : IEquatable<TKey>
    {
        // Double-checked locking pattern for thread safety
        lock (_repositoryCreationLock)
        {
            // Check again inside the lock in case another thread created it
            if (_repositoryCache.TryGetValue(cacheKey, out var existingEntry) &&
                existingEntry is { IsValid: true, Repository: not null })
            {
                return (IRepository<TEntity, TKey>)existingEntry.Repository;
            }

            // Create the repository with proper error handling
            var (repository, ownedByUnitOfWork) = CreateRepositoryInstance<TEntity, TKey>();

            // Cache the repository with metadata for lifecycle management
            var cacheEntry = new RepositoryCacheEntry(repository, ownedByUnitOfWork);
            _repositoryCache.TryAdd(cacheKey, cacheEntry);

            return repository;
        }
    }

    /// <summary>
    /// Creates a repository instance with fallback strategies and proper error handling.
    /// Tries specific repository first, then falls back to generic repository.
    /// </summary>
    /// <typeparam name="TEntity">The entity type</typeparam>
    /// <typeparam name="TKey">The entity's primary key type</typeparam>
    /// <returns>
    /// The repository, and whether this unit of work created (and so owns) it: a repository resolved from the container
    /// belongs to the container.
    /// </returns>
    private (IRepository<TEntity, TKey> Repository, bool OwnedByUnitOfWork) CreateRepositoryInstance<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity, TKey>()
        where TEntity : BaseEntity<TKey>
        where TKey : IEquatable<TKey>
    {
        try
        {
            // Try to get specific repository implementation from the current scope
            // UnitOfWork is already scoped, so no need to create a new scope
            var specificRepository = serviceProvider.GetService<IRepository<TEntity, TKey>>();
            return specificRepository != null
                ? (specificRepository, false)
                // Fall back to a generic repository created (and owned) by this unit of work
                : (new BaseRepository<TEntity, TKey>(context, _metrics, _timeProvider, _tracingEnabled), true);
        }
        catch (Exception ex)
        {
            // Provide clear error message for debugging
            throw new InvalidOperationException(
                $"Failed to create repository for entity type {typeof(TEntity).Name} with key type {typeof(TKey).Name}. " +
                "This might indicate a problem with dependency injection configuration or DbContext state.", ex);
        }
    }

    /// <summary>
    /// Checks if the UnitOfWork has been disposed and throws if necessary.
    /// This prevents usage of disposed resources and provides clear error messages.
    /// </summary>
    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(UnitOfWork),
                "Cannot access repositories after UnitOfWork has been disposed. " +
                "This usually indicates a lifecycle management issue in your application.");
        }
    }

    /// <summary>
    /// Disposes the cached repositories this unit of work created itself and clears the cache; repositories resolved
    /// from dependency injection are only dropped from the cache.
    /// This method ensures proper cleanup to prevent memory leaks.
    /// </summary>
    private void DisposeCachedRepositories()
    {
        if (_repositoryCache.IsEmpty) return;

        // Create a snapshot of cache entries to avoid modification during enumeration
        var cacheEntries = _repositoryCache.Values.ToList();

        foreach (var entry in cacheEntries)
        {
            try
            {
                // Only repositories this unit of work created; one resolved from DI is disposed by its container
                // (scope), and other services of the scope may still use it
                if (entry.OwnedByUnitOfWork && entry.Repository is IDisposable disposableRepository)
                {
                    disposableRepository.Dispose();
                }
            }
            catch (Exception ex)
            {
                // Log disposal errors but don't throw (disposal should be safe)
                _logger.LogError(ex, "Error disposing repository {RepositoryType}", entry.Repository.GetType().Name);
            }
        }

        // Clear the cache
        _repositoryCache.Clear();
    }

    /// <summary>
    /// Creates a cache key for a specific repository type, disjoint from entity/key repository keys.
    /// </summary>
    /// <param name="repositoryType">The repository type</param>
    /// <returns>A cache key containing the repository <see cref="Type"/>.</returns>
    private static RepositoryCacheKey CreateSpecificRepositoryCacheKey(Type repositoryType) =>
        new(null, null, repositoryType);

    /// <summary>
    /// Resolves and caches a specific repository with thread-safe creation and comprehensive error handling.
    /// This method provides detailed diagnostics when repository resolution fails, making debugging easier.
    /// </summary>
    /// <typeparam name="TRepository">The repository type to resolve</typeparam>
    /// <param name="cacheKey">The cache key for storing the repository</param>
    /// <param name="repositoryType">The repository type for error reporting</param>
    /// <returns>The resolved repository instance</returns>
    /// <exception cref="InvalidOperationException">Thrown when repository cannot be resolved</exception>
    private TRepository ResolveAndCacheSpecificRepository<[DynamicallyAccessedMembers(TrimAnnotations.Service)] TRepository>(RepositoryCacheKey cacheKey, Type repositoryType)
        where TRepository : class
    {
        // Thread-safe repository creation using the same lock as generic repositories
        lock (_repositoryCreationLock)
        {
            // Double-check pattern: verify another thread didn't create it while we were waiting
            if (_repositoryCache.TryGetValue(cacheKey, out var existingEntry) &&
                existingEntry.IsValid && existingEntry.Repository is TRepository existingRepo)
            {
                return existingRepo;
            }

            // Attempt to resolve the repository from dependency injection
            var repository = serviceProvider.GetService<TRepository>();

            if (repository == null)
            {
                // Provide comprehensive error information for debugging
                // The registered-repository listing scans every loaded assembly; it is only part of the message in
                // DEBUG builds, so Release builds no longer pay for a scan whose result was discarded
#if DEBUG
                var errorMessage = CreateRepositoryNotFoundErrorMessage(repositoryType, GetRegisteredRepositoryServices());
#else
                var errorMessage = CreateRepositoryNotFoundErrorMessage(repositoryType, null);
#endif
                throw new InvalidOperationException(errorMessage);
            }

            // Cache the successfully resolved repository (owned by the container, not by this unit of work)
            var cacheEntry = new RepositoryCacheEntry(repository, ownedByUnitOfWork: false);
            _repositoryCache.TryAdd(cacheKey, cacheEntry);

            return repository;
        }
    }

    /// <summary>
    /// Creates a detailed error message when repository resolution fails.
    /// This method helps developers understand why their repository couldn't be resolved and how to fix it.
    /// Includes information about registered services for better debugging experience.
    /// </summary>
    /// <param name="repositoryType">The repository type that failed to resolve</param>
    /// <param name="registeredServices">Registered repository services to list (DEBUG builds only; <see langword="null"/> in Release)</param>
    /// <returns>A comprehensive error message with debugging guidance</returns>
    private static string CreateRepositoryNotFoundErrorMessage(Type repositoryType, List<string>? registeredServices)
    {
        var errorMessage = $"Repository of type '{repositoryType.Name}' is not registered in the dependency injection container.\n\n";

        errorMessage += "Common causes and solutions:\n";
        errorMessage += "1. Repository not registered: Add your repository to DI using services.AddScoped<IYourRepository, YourRepository>()\n";
        errorMessage += "2. Wrong interface: Ensure you're requesting the correct repository interface\n";
        errorMessage += "3. Missing assembly reference: Verify the repository assembly is properly referenced\n";

#if DEBUG
        errorMessage += "\n";
        if (registeredServices is { Count: > 0 })
        {
            errorMessage += "Currently registered repository services:\n";
            errorMessage += string.Join("\n", registeredServices.Take(10));

            if (registeredServices.Count > 10)
            {
                errorMessage += $"\n... and {registeredServices.Count - 10} more services";
            }
        }
        else
        {
            errorMessage += "No repository services are currently registered in the container.";
        }
#endif

        return errorMessage;
    }

#if DEBUG
    /// <summary>
    /// Gets a list of registered repository services for diagnostic purposes using generic reflection.
    /// This method discovers repositories dynamically without hardcoding specific domain types.
    /// Works with any domain by scanning for common repository patterns rather than specific names.
    /// </summary>
    /// <returns>List of registered repository service type names</returns>
    private List<string> GetRegisteredRepositoryServices()
    {
        var registeredServices = new List<string>();

        try
        {
            // GENERIC APPROACH: Scan for common repository interface patterns
            // This works for any domain - healthcare, finance, e-commerce, etc.
            var discoveredRepositoryTypes = DiscoverRepositoryTypes();

            foreach (var repoType in discoveredRepositoryTypes)
            {
                try
                {
                    // Check if this repository type is actually registered in DI container
                    var service = serviceProvider.GetService(repoType);
                    if (service != null)
                    {
                        registeredServices.Add(FormatRepositoryTypeName(repoType));
                    }
                }
                catch
                {
                    // If specific service resolution fails, continue with others
                    // This ensures one failing service doesn't break the entire discovery
                }
            }
        }
        catch
        {
            // If entire service discovery fails, return empty list
            // Error reporting should never break the core functionality
        }

        return registeredServices.Take(10).ToList(); // Limit results to prevent spam
    }

    /// <summary>
    /// Discovers repository types using generic patterns that work across all domains.
    /// This method uses reflection to find interfaces that follow repository naming conventions.
    /// </summary>
    /// <returns>Collection of repository interface types found in loaded assemblies</returns>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "This only builds the text of a repository-not-found error in DEBUG builds; types that were trimmed are simply missing from the listing, and failures are caught.")]
    private IEnumerable<Type> DiscoverRepositoryTypes()
    {
        var repositoryTypes = new List<Type>();

        try
        {
            // Get all loaded assemblies (excluding system assemblies for performance)
            var relevantAssemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.FullName?.StartsWith("System.") == true)
                .Where(a => !a.FullName?.StartsWith("Microsoft.") == true)
                .Where(a => !a.FullName?.StartsWith("netstandard") == true);

            foreach (var assembly in relevantAssemblies)
            {
                try
                {
                    var types = assembly.GetTypes()
                        .Where(t => t.IsInterface)
                        .Where(t => IsRepositoryInterface(t));

                    repositoryTypes.AddRange(types);
                }
                catch
                {
                    // Some assemblies might not be accessible, continue with others
                }
            }
        }
        catch
        {
            // If assembly scanning fails entirely, return empty collection
        }

        return repositoryTypes;
    }

    /// <summary>
    /// Determines if a type is a repository interface using generic patterns.
    /// This method works for any domain by checking naming conventions and inheritance patterns.
    /// </summary>
    /// <param name="type">The type to examine</param>
    /// <returns>True if the type appears to be a repository interface</returns>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "This only builds the text of a repository-not-found error in DEBUG builds; types that were trimmed are simply missing from the listing, and failures are caught.")]
    private static bool IsRepositoryInterface(Type type)
    {
        // Pattern 1: Interface name ends with "Repository"
        if (type.Name.EndsWith("Repository", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Pattern 2: Interface inherits from IRepository<,>
        if (type.GetInterfaces().Any(i =>
                i.IsGenericType &&
                i.GetGenericTypeDefinition() == typeof(IRepository<,>)))
        {
            return true;
        }

        // Pattern 3: Interface inherits from our domain repository interface
        return type.GetInterfaces().Any(i =>
            i.IsGenericType &&
            i.GetGenericTypeDefinition().Name.Contains("IDomainRepository"));
    }

    /// <summary>
    /// Formats repository type name for user-friendly display in error messages.
    /// Removes generic type syntax and assembly information to improve readability.
    /// </summary>
    /// <param name="repositoryType">The repository type to format</param>
    /// <returns>A clean, readable type name</returns>
    private static string FormatRepositoryTypeName(Type repositoryType)
    {
        var typeName = repositoryType.Name;

        // Remove generic type parameters (e.g., IRepository`2 becomes IRepository)
        var backtickIndex = typeName.IndexOf('`');
        if (backtickIndex > 0)
        {
            typeName = typeName[..backtickIndex];
        }

        // Add generic parameter info if it's a generic type
        if (!repositoryType.IsGenericType) return typeName;
        var genericArgs = repositoryType.GetGenericArguments();
        if (genericArgs.Length <= 0) return typeName;
        var argNames = genericArgs.Select(arg => arg.Name).ToArray();
        typeName += $"<{string.Join(", ", argNames)}>";

        return typeName;
    }


#endif
    /// <summary>
    /// Releases what this unit of work owns: a transaction it began and still holds (rolled back, then disposed) and
    /// the repositories it created itself (repositories resolved from dependency injection are only dropped from the
    /// cache; their container disposes them). The <see cref="DbContext"/> is not disposed: the unit of work receives it from its
    /// creator (the dependency injection scope, a context pool lease, or the code that called the constructor), and
    /// that owner disposes it. Disposing it here broke every other service of the same scope that uses the context,
    /// and returned a pooled lease to the pool before its scope ended.
    /// </summary>
    /// <param name="disposing">True if called from <see cref="Dispose()"/>; false from a finalizer (nothing to do).</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed || !disposing) return;
        _disposed = true;

        // An open transaction is abandoned work: roll it back explicitly so the context (which lives on) is left
        // without a transaction and without the uncommitted rows, whatever the provider does on dispose
        var transaction = _currentTransaction;
        _currentTransaction = null;
        if (transaction != null)
        {
            Events.PostSaveDomainEvents.Take(context, new Events.PostSaveDomainEvents.TransactionKey(transaction.TransactionId, null));
            try
            {
                transaction.Rollback();
                _metrics?.RecordTransaction("rollback");
            }
            catch (Exception ex)
            {
                // Rollback can fail when the connection is already broken; disposal must not throw
                _logger.LogError(ex, "Error rolling back the UnitOfWork transaction during disposal");
            }
            finally
            {
                transaction.Dispose();
            }
        }

        try
        {
            DisposeCachedRepositories();
        }
        catch (Exception ex)
        {
            // Log disposal errors but don't throw from Dispose
            _logger.LogError(ex, "Error during UnitOfWork disposal");
        }
    }

    /// <summary>
    /// Rolls back and disposes a transaction begun through this unit of work and not yet committed or rolled back,
    /// disposes the repositories it created itself and clears its repository cache (repositories resolved from
    /// dependency injection are not disposed: the container owns them). The wrapped <see cref="DbContext"/> is NOT disposed: it belongs to the
    /// dependency injection scope (or pool lease, or whoever passed it to the constructor), which disposes it, so other
    /// services of the same scope can keep using it. Further repository access through this unit of work throws
    /// <see cref="ObjectDisposedException"/>. Safe to call more than once; an exception during cleanup is swallowed
    /// and logged through the unit of work's <see cref="ILogger"/>.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Asynchronous <see cref="Dispose()"/>: an open transaction is rolled back and disposed asynchronously (no
    /// synchronous I/O when the dependency injection scope is disposed with <c>DisposeAsync</c>, as in ASP.NET Core).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        Dispose(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases what this unit of work owns asynchronously (see <see cref="Dispose(bool)"/>). Override together with
    /// <see cref="Dispose(bool)"/>.
    /// </summary>
    /// <returns>A task that completes when the resources are released.</returns>
    protected virtual async ValueTask DisposeAsyncCore()
    {
        if (_disposed) return;
        _disposed = true;

        var transaction = _currentTransaction;
        _currentTransaction = null;
        if (transaction != null)
        {
            Events.PostSaveDomainEvents.Take(context, new Events.PostSaveDomainEvents.TransactionKey(transaction.TransactionId, null));
            try
            {
                await transaction.RollbackAsync().ConfigureAwait(false);
                _metrics?.RecordTransaction("rollback");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error rolling back the UnitOfWork transaction during disposal");
            }
            finally
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }

        try
        {
            DisposeCachedRepositories();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during UnitOfWork disposal");
        }
    }
}

/// <summary>
/// Key of a cached repository: the entity and key types of a generic repository, or the type of a specific repository.
/// </summary>
internal readonly record struct RepositoryCacheKey(Type? EntityType, Type? KeyType, Type? RepositoryType);

/// <summary>
/// Represents a cached repository with ownership metadata for disposal.
/// </summary>
internal class RepositoryCacheEntry
{
    public object Repository { get; }
    public bool IsValid => Repository != null;

    /// <summary>True when the unit of work created the repository itself; false when it was resolved from DI.</summary>
    public bool OwnedByUnitOfWork { get; }

    public RepositoryCacheEntry(object repository, bool ownedByUnitOfWork)
    {
        Repository = repository ?? throw new ArgumentNullException(nameof(repository));
        OwnedByUnitOfWork = ownedByUnitOfWork;
    }
}
