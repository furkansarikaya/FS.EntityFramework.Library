using FS.EntityFramework.Library.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using FS.EntityFramework.Library.Diagnostics;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Soft delete without audit: registered by <c>WithSoftDelete()</c> and run by the library's save interceptor bridge
/// after <see cref="AuditInterceptor"/>. Before every save it turns deleted <see cref="Common.ISoftDelete"/> entities
/// into soft delete updates (<c>DeletedAt</c> from the registered <see cref="TimeProvider"/>, UTC; <c>DeletedBy</c>
/// from a registered <see cref="IAuditUserAccessor"/>, otherwise <see langword="null"/>), keeps their loaded dependents, honors
/// <c>HardDeleteAsync</c>, and ends the hard delete request after a successful save. With audit configured the audit
/// interceptor has already converted the deletes (with the user), so this one finds nothing to do.
/// </summary>
/// <param name="timeProvider">The clock for <c>DeletedAt</c>.</param>
/// <param name="userAccessor">Optional source of <c>DeletedBy</c>.</param>
internal sealed class SoftDeleteInterceptor(TimeProvider timeProvider, IAuditUserAccessor? userAccessor = null) : SaveChangesInterceptor
{
    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Convert(eventData);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Convert(eventData);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        SoftDeleteConversion.EndHardDeleteRequest(eventData.Context);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        SoftDeleteConversion.EndHardDeleteRequest(eventData.Context);
        return ValueTask.FromResult(result);
    }

    /// <summary>
    /// Asynchronous save without audit, after the domain event handlers (run by the library's save bridge): soft-deletes
    /// the <see cref="Common.ISoftDelete"/> entities the handlers removed, at the time of the save's first pass.
    /// </summary>
    internal void ConvertHandlerChanges(DbContext context, SaveStamp stamp) =>
        FSEntityFrameworkTracing.AddSoftDeleteCount(
            SoftDeleteConversion.Apply(context, stamp.Now(Now), userAccessor?.CurrentUser, stamp.SoftDeleteDecided));

    private void Convert(DbContextEventData eventData)
    {
        if (eventData.Context is not { } context)
            return;
        var stamp = SaveStamp.Of(context);
        FSEntityFrameworkTracing.AddSoftDeleteCount(
            SoftDeleteConversion.Apply(context, stamp?.Now(Now) ?? Now(), userAccessor?.CurrentUser, stamp?.SoftDeleteDecided));
    }

    private DateTime Now() => timeProvider.GetUtcNow().UtcDateTime;
}
