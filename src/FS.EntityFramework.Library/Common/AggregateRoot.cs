using FS.EntityFramework.Library.Domain;

namespace FS.EntityFramework.Library.Common;

/// <summary>
/// Enhanced base class for Aggregate Roots with proper DDD implementation
/// Provides domain event management, versioning, and consistency enforcement
/// </summary>
/// <typeparam name="TKey">The type of the aggregate root identifier</typeparam>
public abstract class AggregateRoot<TKey> : Common.BaseEntity<TKey>, IAggregateRoot, IUnsavedVersionIncrements
    where TKey : IEquatable<TKey>
{
    private long _version = 1;

    // IncrementVersion() calls not saved yet (a field without a property: never mapped)
    private long _unsavedVersionIncrements;

    /// <summary>
    /// Initializes a new instance of the AggregateRoot class
    /// </summary>
    protected AggregateRoot()
    {
    }

    /// <summary>
    /// Initializes a new instance of the AggregateRoot class with specified identifier
    /// </summary>
    /// <param name="id">The aggregate root identifier</param>
    protected AggregateRoot(TKey id)
    {
        Id = id;
    }

    /// <summary>
    /// Gets the version of this aggregate for optimistic concurrency control
    /// </summary>
    public virtual long Version
    {
        get => _version;
        protected set => _version = value;
    }

    /// <summary>
    /// Increments the version of this aggregate
    /// Should be called when the aggregate state changes significantly
    /// </summary>
    protected void IncrementVersion()
    {
        _version++;
        _unsavedVersionIncrements++;
    }

    /// <inheritdoc />
    long IUnsavedVersionIncrements.UnsavedVersionIncrements => _unsavedVersionIncrements;

    /// <inheritdoc />
    void IUnsavedVersionIncrements.ClearUnsavedVersionIncrements() => _unsavedVersionIncrements = 0;

    /// <summary>
    /// Raises a domain event from this aggregate
    /// The event will be published when the aggregate is saved to ensure consistency
    /// </summary>
    /// <param name="domainEvent">The domain event to raise</param>
    protected void RaiseDomainEvent(Common.IDomainEvent domainEvent)
    {
        AddDomainEvent(domainEvent);
        IncrementVersion();
    }

    /// <summary>
    /// Checks business rules and throws exception if any are violated
    /// This method should be called before any state-changing operations
    /// </summary>
    /// <param name="rules">The business rules to check</param>
    protected void CheckRule(params ReadOnlySpan<IBusinessRule> rules)
    {
        foreach (var rule in rules)
        {
            if (rule.IsBroken())
            {
                throw new BusinessRuleValidationException(rule);
            }
        }
    }

    /// <inheritdoc cref="CheckRule(ReadOnlySpan{IBusinessRule})"/>
    /// <remarks>Array overload kept for binary and expression-tree compatibility; a call with individual rules binds to the span overload.</remarks>
    protected void CheckRule(params IBusinessRule[] rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        CheckRule((ReadOnlySpan<IBusinessRule>)rules);
    }
}

/// <summary>
/// Convenience base class for Aggregate Roots with Guid identifiers
/// Most common use case for aggregate root identification
/// </summary>
public abstract class AggregateRoot : AggregateRoot<Guid>
{
    /// <summary>
    /// Initializes a new instance with a new version 7 Guid identifier whose timestamp comes from
    /// <see cref="TimeProvider.System"/>. Aggregates are created by domain code without dependency injection, so this
    /// constructor reads the system clock; use <see cref="AggregateRoot(DateTimeOffset)"/> with the time of an injected
    /// <see cref="TimeProvider"/>, or <see cref="AggregateRoot(Guid)"/>, for a deterministic identifier.
    /// </summary>
    protected AggregateRoot() : this(TimeProvider.System.GetUtcNow())
    {
    }

    /// <summary>
    /// Initializes a new instance with a new version 7 Guid identifier whose timestamp is <paramref name="createdAt"/>
    /// (for example <c>timeProvider.GetUtcNow()</c>), like <c>DomainEvent(DateTime)</c> for events.
    /// </summary>
    /// <param name="createdAt">The creation time; its UTC instant becomes the timestamp of the identifier.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="createdAt"/> is before the Unix epoch (1970-01-01).</exception>
    protected AggregateRoot(DateTimeOffset createdAt) : base(Guid.CreateVersion7(createdAt))
    {
    }

    /// <summary>
    /// Initializes a new instance with the specified Guid identifier
    /// </summary>
    /// <param name="id">The Guid identifier</param>
    protected AggregateRoot(Guid id) : base(id)
    {
    }
}
