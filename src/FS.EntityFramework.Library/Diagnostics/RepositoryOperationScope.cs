namespace FS.EntityFramework.Library.Diagnostics;

/// <summary>
/// Marks the async flow of a repository operation, so the operations it calls itself (the save of
/// <c>AddAsync(saveChanges: true)</c>, the lookup of <c>DeleteAsync(id)</c>, ...) are not counted as operations of their
/// own. Set inside async methods only: the value then flows to the awaited calls and is restored for the caller.
/// </summary>
internal static class RepositoryOperationScope
{
    private static readonly AsyncLocal<bool> State = new();

    /// <summary>Whether the current flow runs inside a measured repository operation.</summary>
    internal static bool Active
    {
        get => State.Value;
        set
        {
            // Avoid creating a new execution context when nothing changes
            if (State.Value != value)
                State.Value = value;
        }
    }
}
