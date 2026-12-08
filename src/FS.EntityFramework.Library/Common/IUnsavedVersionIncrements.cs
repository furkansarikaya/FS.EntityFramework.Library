namespace FS.EntityFramework.Library.Common;

/// <summary>
/// The in-memory <c>Version</c> increments of an <see cref="AggregateRoot{TKey}"/> that no save has accounted for yet.
/// <c>WithOptimisticConcurrency()</c> subtracts them from the current version to find the version the aggregate was
/// loaded with, also when it was attached after the increments (a disconnected <c>Update</c>/<c>Attach</c>).
/// </summary>
internal interface IUnsavedVersionIncrements
{
    /// <summary>Gets the number of <c>IncrementVersion()</c> calls not accounted for by a save.</summary>
    long UnsavedVersionIncrements { get; }

    /// <summary>Marks the increments as accounted for.</summary>
    void ClearUnsavedVersionIncrements();
}
