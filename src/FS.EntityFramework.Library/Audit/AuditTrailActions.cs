namespace FS.EntityFramework.Library.Audit;

/// <summary>The values of <see cref="AuditTrailEntry.Action"/>.</summary>
public static class AuditTrailActions
{
    /// <summary>The entity was inserted; <see cref="AuditTrailEntry.Changes"/> holds its values.</summary>
    public const string Added = "Added";

    /// <summary>The entity was updated; <see cref="AuditTrailEntry.Changes"/> holds the changed properties as <c>{"old","new"}</c>.</summary>
    public const string Modified = "Modified";

    /// <summary>The entity was deleted from the database; <see cref="AuditTrailEntry.Changes"/> holds its last values.</summary>
    public const string Deleted = "Deleted";

    /// <summary>An <c>ISoftDelete</c> entity was soft deleted (<c>IsDeleted</c> went from false to true).</summary>
    public const string SoftDeleted = "SoftDeleted";

    /// <summary>An <c>ISoftDelete</c> entity was restored (<c>IsDeleted</c> went from true to false).</summary>
    public const string Restored = "Restored";
}
