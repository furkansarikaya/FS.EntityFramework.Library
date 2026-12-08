namespace FS.EntityFramework.Library.Domain;

/// <summary>
/// An entity (or owned type) whose invariants must hold whenever it is saved. With <c>WithDomainValidation()</c>,
/// every save checks the rules of each Added or Modified entity that implements this interface and throws
/// <see cref="DomainValidationException"/> with all broken ones before anything is written.
/// </summary>
public interface IValidatableEntity
{
    /// <summary>
    /// Returns the rules that must hold for the entity's current state. The library keeps those whose
    /// <see cref="IBusinessRule.IsBroken"/> is <see langword="true"/>.
    /// </summary>
    /// <returns>The invariants of the entity.</returns>
    IEnumerable<IBusinessRule> GetInvariants();
}
