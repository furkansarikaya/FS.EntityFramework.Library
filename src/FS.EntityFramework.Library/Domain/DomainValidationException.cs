namespace FS.EntityFramework.Library.Domain;

/// <summary>
/// Thrown by a save when domain validation (<c>WithDomainValidation()</c>) finds broken rules on an entity. Nothing is
/// written. <see cref="BusinessRuleValidationException.BrokenRule"/> and
/// <see cref="BusinessRuleValidationException.ErrorCode"/> describe the first broken rule, <see cref="BrokenRules"/>
/// all of them, in the order they were checked: the entity's <see cref="IValidatableEntity.GetInvariants"/> first,
/// then its <see cref="IDomainValidator{TEntity}"/>s. The message joins the messages of the broken rules (it may be shown
/// to a client, as <see cref="BusinessRuleValidationException"/>'s); the entity is in <see cref="EntityType"/> and
/// <see cref="EntityKey"/>.
/// </summary>
public sealed class DomainValidationException : BusinessRuleValidationException
{
    /// <summary>Gets every broken rule of the rejected entity.</summary>
    public IReadOnlyList<IBusinessRule> BrokenRules { get; }

    /// <summary>Gets the CLR type of the rejected entity.</summary>
    public Type EntityType { get; }

    /// <summary>
    /// Gets the key of the rejected entity as text (several key values separated by commas), or
    /// <see langword="null"/> when the key is not known yet (a store-generated key of a new entity).
    /// </summary>
    public string? EntityKey { get; }

    /// <summary>Initializes the exception with every broken rule and the rejected entity's identity.</summary>
    /// <param name="brokenRules">The broken rules; at least one.</param>
    /// <param name="entityType">The CLR type of the entity.</param>
    /// <param name="entityKey">The key of the entity as text, or <see langword="null"/> when it is not known.</param>
    /// <exception cref="ArgumentException"><paramref name="brokenRules"/> is empty.</exception>
    public DomainValidationException(IEnumerable<IBusinessRule> brokenRules, Type entityType, string? entityKey)
        : this(Validated(brokenRules), entityType, entityKey)
    {
    }

    private DomainValidationException(IBusinessRule[] rules, Type entityType, string? entityKey)
        : base(string.Join("; ", rules.Select(rule => rule.Message)), rules[0])
    {
        BrokenRules = Array.AsReadOnly(rules);
        EntityType = entityType;
        EntityKey = entityKey;
    }

    private static IBusinessRule[] Validated(IEnumerable<IBusinessRule> brokenRules)
    {
        ArgumentNullException.ThrowIfNull(brokenRules);
        var rules = brokenRules.ToArray();
        return rules.Length == 0 ? throw new ArgumentException("At least one broken rule is required.", nameof(brokenRules)) : rules;
    }
}
