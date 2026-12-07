using FS.EntityFramework.Library.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Interfaces;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace FS.EntityFramework.Library.UnitOfWorks;

/// <summary>
/// Represents a unit of work pattern implementation that coordinates multiple repositories
/// and manages database transactions and change tracking
/// </summary>
/// <remarks>
/// <see cref="IDisposable.Dispose"/> releases only what the unit of work owns (an open transaction, rolled back, and
/// the repositories it created itself); the <c>DbContext</c> it wraps and the repositories resolved from dependency
/// injection belong to the scope and are disposed there.
/// </remarks>
public interface IUnitOfWork : IDisposable, IAsyncDisposable
{
    // ===== GENERIC REPOSITORY ACCESS =====
    // Generic repository access for entities without specific repositories
    
    /// <summary>
    /// Gets a specific repository implementation by type from the service container
    /// </summary>
    /// <typeparam name="TRepository">The repository type to resolve</typeparam>
    /// <returns>The repository instance</returns>
    TRepository GetRepository<[DynamicallyAccessedMembers(TrimAnnotations.Service)] TRepository>() where TRepository : class;
    
    /// <summary>
    /// Gets a generic repository for the specified entity type
    /// </summary>
    /// <typeparam name="TEntity">The entity type</typeparam>
    /// <typeparam name="TKey">The entity's primary key type</typeparam>
    /// <returns>A repository instance for the entity</returns>
    IRepository<TEntity, TKey> GetRepository<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity, TKey>() 
        where TEntity : BaseEntity<TKey>
        where TKey : IEquatable<TKey>;
    
    // ===== PERSISTENCE OPERATIONS =====
    // Save changes across all repositories
    
    /// <summary>
    /// Saves all pending changes across all repositories to the database
    /// </summary>
    /// <returns>The number of state entries written to the database</returns>
    Task<int> SaveChangesAsync();
    
    /// <summary>
    /// Saves all pending changes across all repositories to the database
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The number of state entries written to the database</returns>
    Task<int> SaveChangesAsync(CancellationToken cancellationToken);
    
    // ===== TRANSACTION MANAGEMENT =====
    // Transaction control methods
    
    /// <summary>
    /// Begins a new database transaction
    /// </summary>
    /// <returns>The database transaction</returns>
    Task<IDbContextTransaction> BeginTransactionAsync();
    /// <summary>
    /// Begins a transaction with cancellation support. The default implementation calls
    /// <see cref="BeginTransactionAsync()"/> and drops the token: implementations other than <see cref="UnitOfWork"/>
    /// should override it.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The database transaction.</returns>
    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken) => BeginTransactionAsync();
    
    /// <summary>
    /// Commits the current database transaction
    /// </summary>
    Task CommitTransactionAsync();
    /// <summary>
    /// Commits the current transaction with cancellation support. The default implementation calls
    /// <see cref="CommitTransactionAsync()"/> and drops the token: implementations other than <see cref="UnitOfWork"/>
    /// should override it.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task CommitTransactionAsync(CancellationToken cancellationToken) => CommitTransactionAsync();
    
    /// <summary>
    /// Rolls back the current database transaction
    /// </summary>
    Task RollbackTransactionAsync();
    /// <summary>
    /// Rolls back the current transaction with cancellation support. The default implementation calls
    /// <see cref="RollbackTransactionAsync()"/> and drops the token: implementations other than <see cref="UnitOfWork"/>
    /// should override it.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task RollbackTransactionAsync(CancellationToken cancellationToken) => RollbackTransactionAsync();
    
    // Bulk operations across multiple repositories
    
    /// <summary>
    /// Executes an operation within a database transaction
    /// </summary>
    /// <typeparam name="TKey">The return type of the operation</typeparam>
    /// <param name="operation">The operation to execute</param>
    /// <returns>The result of the operation</returns>
    [Obsolete("Use ExecuteInTransactionAsync(Func<CancellationToken, Task<TResult>>, CancellationToken): it passes a cancellation token and does not constrain the result type.")]
    Task<TKey> ExecuteInTransactionAsync<TKey>(Func<Task<TKey>> operation)
        where TKey : IEquatable<TKey>;

    /// <summary>
    /// Begins a transaction, runs <paramref name="operation"/>, then commits (which saves pending changes); on an
    /// exception the transaction is rolled back and the exception rethrown.
    /// </summary>
    /// <param name="operation">The operation; it receives <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">Passed to the operation, <see cref="BeginTransactionAsync(CancellationToken)"/>
    /// and <see cref="CommitTransactionAsync(CancellationToken)"/>. The rollback after a failure is not canceled.</param>
    /// <remarks>
    /// The default implementation calls the transaction members of this interface; <see cref="UnitOfWork"/> overrides
    /// it and does not roll back a transaction that a failed commit has already ended.
    /// </remarks>
    async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await ExecuteInTransactionAsync(async token =>
        {
            await operation(token);
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// Begins a transaction, runs <paramref name="operation"/>, then commits (which saves pending changes) and returns
    /// the operation's result; on an exception the transaction is rolled back and the exception rethrown.
    /// </summary>
    /// <typeparam name="TResult">The result type of the operation.</typeparam>
    /// <param name="operation">The operation; it receives <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">Passed to the operation, <see cref="BeginTransactionAsync(CancellationToken)"/>
    /// and <see cref="CommitTransactionAsync(CancellationToken)"/>. The rollback after a failure is not canceled.</param>
    /// <returns>The result of <paramref name="operation"/>.</returns>
    /// <remarks>
    /// The default implementation calls the transaction members of this interface; <see cref="UnitOfWork"/> overrides
    /// it and does not roll back a transaction that a failed commit has already ended.
    /// </remarks>
    async Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await operation(cancellationToken);
            await CommitTransactionAsync(cancellationToken);
            return result;
        }
        catch
        {
            // Not canceled: a canceled rollback would leave the transaction open
            await RollbackTransactionAsync(CancellationToken.None);
            throw;
        }
    }

    // ===== CHANGE TRACKING =====
    // Entity state management
    
    /// <summary>
    /// Gets a value indicating whether the context has pending changes
    /// </summary>
    bool HasChanges { get; }
    
    /// <summary>
    /// Detaches all tracked entities from the change tracker
    /// </summary>
    void DetachAllEntities();
    
    /// <summary>
    /// Gets the entity entry for the specified entity for state management
    /// </summary>
    /// <typeparam name="TEntity">The entity type</typeparam>
    /// <param name="entity">The entity instance</param>
    /// <returns>The entity entry</returns>
    EntityEntry<TEntity> Entry<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity>(TEntity entity) where TEntity : class;
}
