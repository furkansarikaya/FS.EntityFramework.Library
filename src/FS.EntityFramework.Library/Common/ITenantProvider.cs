namespace FS.EntityFramework.Library.Common;

/// <summary>Provides the tenant identifier for the current dependency injection scope.</summary>
public interface ITenantProvider
{
    /// <summary>Gets the current tenant identifier, or <see langword="null"/> when none is established.</summary>
    string? CurrentTenantId { get; }
}
