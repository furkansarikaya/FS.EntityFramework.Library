namespace FS.EntityFramework.Library.Domain;

/// <summary>
/// Checks rules of an entity that need services (a repository, a clock, configuration). With
/// <c>WithDomainValidation()</c>, every save resolves the validators of each Added or Modified entity from the
/// context's DI scope: those registered as <c>IDomainValidator&lt;T&gt;</c> for the entity's CLR type and for each of
/// its base classes (not for interfaces). Register them yourself or with <c>AddDomainValidatorsFromAssembly()</c>.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <remarks>
/// <c>SaveChangesAsync()</c> calls <see cref="ValidateAsync"/>, <c>SaveChanges()</c> calls <see cref="Validate"/>.
/// Return every rule that applies; the library keeps those whose <see cref="IBusinessRule.IsBroken"/> is
/// <see langword="true"/>. A validator may query the context; it should not change tracked entities.
/// </remarks>
public interface IDomainValidator<in TEntity>
{
    /// <summary>Returns the rules of <paramref name="entity"/> for a synchronous save.</summary>
    /// <param name="entity">The entity being saved.</param>
    /// <returns>The rules to check.</returns>
    IEnumerable<IBusinessRule> Validate(TEntity entity);

    /// <summary>
    /// Returns the rules of <paramref name="entity"/> for an asynchronous save. The default implementation calls
    /// <see cref="Validate"/>.
    /// </summary>
    /// <param name="entity">The entity being saved.</param>
    /// <param name="cancellationToken">The token of the save.</param>
    /// <returns>The rules to check.</returns>
    ValueTask<IEnumerable<IBusinessRule>> ValidateAsync(TEntity entity, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<IEnumerable<IBusinessRule>>(cancellationToken)
            : new ValueTask<IEnumerable<IBusinessRule>>(Validate(entity));
}
