using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// <c>WithMultiTenancy()</c> on save: stamps added tenant entities that have no tenant
/// (<see cref="TenantOptions.StampOnAdd"/>) and rejects writes of entities that do not belong to the current tenant
/// (<see cref="TenantOptions.BlockCrossTenantWrites"/>). Created by <see cref="ScopedSaveChangesInterceptor"/> for one
/// save, with the services of the context's scope; it runs after audit and again after the library's other steps, so
/// entities added by domain event handlers are covered too.
/// </summary>
internal sealed class TenantWriteGuard(IServiceProvider services) : ISaveChangesInterceptor
{
    /// <inheritdoc />
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Apply(eventData.Context);
        return result;
    }

    /// <inheritdoc />
    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Apply(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Apply(DbContext? context)
    {
        if (context == null)
            return;

        var tenant = DbContextTenantExtensions.Read(services, out var options, out var invalid);
        if (options == null || (!options.StampOnAdd && !options.BlockCrossTenantWrites))
            return;
        TenantModelValidation.Validate(context.Model);

        var bypassed = DbContextTenantExtensions.IsBypassed(context);
        var check = options.BlockCrossTenantWrites && !bypassed;
        var invalidTenant = invalid && options.RequireTenant;
        foreach (var entry in context.ChangeTracker.Entries<ITenantEntity>())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    if (options.StampOnAdd && string.IsNullOrEmpty(entry.Entity.TenantId))
                    {
                        if (tenant != null)
                            entry.Entity.TenantId = tenant;
                        else if (!bypassed)
                            throw Missing(invalidTenant);
                    }

                    EnsureValidTenantId(entry.Metadata.DisplayName(), entry.Entity.TenantId, options);
                    if (check)
                        EnsureCurrentTenant(entry.Metadata.DisplayName(), tenant, invalidTenant, entry.Entity.TenantId, entry.Entity.TenantId);
                    break;

                case EntityState.Modified or EntityState.Deleted:
                    var tenantProperty = entry.Property(e => e.TenantId);
                    if (tenantProperty.IsModified) // a Deleted entry has no modified properties: it writes no TenantId
                        EnsureValidTenantId(entry.Metadata.DisplayName(), entry.Entity.TenantId, options);
                    if (check)
                        EnsureCurrentTenant(entry.Metadata.DisplayName(), tenant, invalidTenant, tenantProperty.OriginalValue, entry.Entity.TenantId);
                    break;
            }
        }
    }

    /// <summary>
    /// Throws unless both the stored (original) and the written (current) tenant are the current tenant. The message
    /// names the entity type only, never tenant values or keys.
    /// </summary>
    private static void EnsureCurrentTenant(string entityType, string? tenant, bool invalidTenant, string? original, string? current)
    {
        if (tenant == null)
            throw Missing(invalidTenant);

        if (!string.Equals(original, tenant, StringComparison.Ordinal) || !string.Equals(current, tenant, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"The save would write a '{entityType}' entity that does not belong to the current tenant, or move it to " +
                "another tenant (TenantOptions.BlockCrossTenantWrites). Use context.BypassTenantChecks() for deliberate " +
                "cross-tenant writes.");
    }

    /// <summary>
    /// Throws when a written <c>TenantId</c> is not a valid tenant identifier
    /// (<see cref="DbContextTenantExtensions.IsValidTenantId"/>), also under <c>BypassTenantChecks()</c>: an empty,
    /// padded or control-character value, the no-tenant sentinel, or one <see cref="TenantOptions.ValidateTenantId"/>
    /// rejects would be a row no tenant owns, or one a lenient collation matches for another spelling. The given value
    /// is not normalized.
    /// </summary>
    private static void EnsureValidTenantId(string entityType, string? value, TenantOptions options)
    {
        if (!DbContextTenantExtensions.IsValidTenantId(value, options))
            throw new InvalidOperationException(
                $"The save would write a '{entityType}' entity whose TenantId is not a valid tenant identifier (empty, " +
                "leading or trailing white space, control, format or separator characters, or rejected by " +
                "TenantOptions.ValidateTenantId). This is checked under BypassTenantChecks() too.");
    }

    private static InvalidOperationException Missing(bool invalidTenant) =>
        invalidTenant ? DbContextTenantExtensions.InvalidTenant() : DbContextTenantExtensions.NoTenant();
}
