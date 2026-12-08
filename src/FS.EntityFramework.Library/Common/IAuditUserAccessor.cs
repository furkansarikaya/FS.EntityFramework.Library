namespace FS.EntityFramework.Library.Common;

/// <summary>Provides the current user identifier for audit fields and change history.</summary>
public interface IAuditUserAccessor
{
    /// <summary>Gets the current user identifier, or <see langword="null"/> when it is unavailable.</summary>
    string? CurrentUser { get; }
}
