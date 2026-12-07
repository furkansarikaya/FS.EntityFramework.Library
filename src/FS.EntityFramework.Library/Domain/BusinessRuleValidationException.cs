namespace FS.EntityFramework.Library.Domain;

/// <summary>
/// Exception thrown when business rules are violated within the domain
/// Provides structured error handling for domain rule violations
/// </summary>
public class BusinessRuleValidationException : Exception
{
    /// <summary>
    /// Gets the business rule that was broken
    /// </summary>
    public IBusinessRule BrokenRule { get; }
        
    /// <summary>
    /// Gets the error code of the broken business rule
    /// </summary>
    public string ErrorCode { get; }

    /// <summary>
    /// Initializes a new instance of the BusinessRuleValidationException class
    /// </summary>
    /// <param name="brokenRule">The business rule that was broken</param>
    public BusinessRuleValidationException(IBusinessRule brokenRule)
        : this(brokenRule.Message, brokenRule)
    {
    }

    /// <summary>Initializes a derived validation exception with a custom message.</summary>
    /// <param name="message">The exception message.</param>
    /// <param name="brokenRule">The first broken rule.</param>
    protected BusinessRuleValidationException(string message, IBusinessRule brokenRule)
        : base(message)
    {
        BrokenRule = brokenRule;
        ErrorCode = brokenRule.ErrorCode;
        
        Data["ExposeMessage"] = true;
        Data["ErrorCode"] = brokenRule.ErrorCode;
    }
}
