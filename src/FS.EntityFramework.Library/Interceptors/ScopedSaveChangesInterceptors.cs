using FS.EntityFramework.Library.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Stateless bridge that <c>Build()</c> adds to the context options. On every call it resolves the library's scoped
/// interceptors (<see cref="AuditInterceptor"/>, <see cref="DomainEventInterceptor"/>, <see cref="IdGenerationInterceptor"/>)
/// from the scope that resolved the context and forwards the call to them. One instance can therefore live in
/// pooled or singleton options without capturing scoped services.
/// </summary>
/// <remarks>
/// Order (same as 10.x): audit, then domain events (async only), then ID generation. Synchronous domain event
/// dispatch is done earlier by <see cref="ScopedSyncDomainEventGuard"/>. Contexts without a recorded scope
/// (see <see cref="DbContextServiceScopes"/>) are not intercepted.
/// </remarks>
internal sealed class ScopedSaveChangesInterceptor : ISaveChangesInterceptor
{
    private static (AuditInterceptor? Audit, DomainEventInterceptor? Events, IdGenerationInterceptor? Ids) Resolve(DbContext? context)
    {
        var services = DbContextServiceScopes.Find(context);
        return services == null
            ? default
            : (services.GetService<AuditInterceptor>(), services.GetService<DomainEventInterceptor>(), services.GetService<IdGenerationInterceptor>());
    }

    /// <inheritdoc />
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        var (audit, _, ids) = Resolve(eventData.Context);
        if (audit != null) result = audit.SavingChanges(eventData, result);
        if (ids != null) result = ids.SavingChanges(eventData, result);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var (audit, events, ids) = Resolve(eventData.Context);
        if (audit != null) result = await audit.SavingChangesAsync(eventData, result, cancellationToken);
        if (events != null) result = await events.SavingChangesAsync(eventData, result, cancellationToken);
        if (ids != null) result = await ids.SavingChangesAsync(eventData, result, cancellationToken);
        return result;
    }

    /// <inheritdoc />
    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        var (audit, _, _) = Resolve(eventData.Context);
        return audit?.SavedChanges(eventData, result) ?? result;
    }

    /// <inheritdoc />
    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        var (audit, _, _) = Resolve(eventData.Context);
        return audit != null ? await audit.SavedChangesAsync(eventData, result, cancellationToken) : result;
    }
}

/// <summary>
/// Stateless interceptor that <c>Build()</c> puts first in the context's interceptor list. For the synchronous
/// <c>SaveChanges()</c> it runs the scoped <see cref="DomainEventInterceptor"/> before any other interceptor (the
/// library's audit and ID generation as well as the application's own), so when synchronous dispatch is refused
/// nothing has been modified yet: no audit values, no soft delete conversion, no consumed hard delete request.
/// </summary>
internal sealed class ScopedSyncDomainEventGuard : ISaveChangesInterceptor
{
    /// <inheritdoc />
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        var events = DbContextServiceScopes.Find(eventData.Context)?.GetService<DomainEventInterceptor>();
        return events != null ? events.SavingChanges(eventData, result) : result;
    }
}
