namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Options for <see cref="OptimisticConcurrencyExtensions.WithOptimisticConcurrency"/>. Read once, at <c>Build()</c>.
/// </summary>
public sealed class ConcurrencyOptions
{
    /// <summary>
    /// Gets or sets whether every save sets the <c>Version</c> of each aggregate root it writes (modified,
    /// soft-deleted, deleted, or with changed owned entities) to the version it was loaded with plus one. Default
    /// <see langword="true"/>. When <see langword="false"/>, the token is still
    /// mapped, and the application changes <c>Version</c> itself.
    /// </summary>
    public bool IncrementVersionOnModify { get; set; } = true;

    /// <summary>
    /// Gets or sets whether a <c>DbUpdateConcurrencyException</c> that involves an aggregate root is thrown as
    /// <see cref="FS.EntityFramework.Library.Domain.ConcurrencyConflictException"/>. Default <see langword="true"/>.
    /// </summary>
    public bool TranslateConcurrencyExceptions { get; set; } = true;
}
