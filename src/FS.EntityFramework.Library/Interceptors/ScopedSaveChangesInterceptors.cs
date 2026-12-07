using FS.EntityFramework.Library.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Stateless bridge that <c>Build()</c> adds once to the context options. On every call it resolves the library's
/// scoped interceptors (<see cref="AuditInterceptor"/>, <see cref="DomainEventInterceptor"/>,
/// <see cref="IdGenerationInterceptor"/>, including registered subclasses) and forwards every
/// <see cref="ISaveChangesInterceptor"/> member to them. One instance can therefore live in pooled or singleton
/// options without capturing scoped services.
/// </summary>
/// <remarks>
/// <para>
/// Services come from the scope that resolved the context. A context without one (created by
/// <c>IDbContextFactory&lt;TContext&gt;</c>, or with <c>new</c> and container-built options) gets a new scope of its
/// application service provider for each call, disposed when the call ends (see
/// <see cref="DbContextServiceScopes.Acquire"/>). A context with no application service provider is not intercepted.
/// </para>
/// <para>
/// Order: the synchronous <c>SaveChanges()</c> runs the domain event interceptor first, so when synchronous dispatch
/// is refused the library has changed nothing (no audit values, no soft delete conversion); then audit, then ID
/// generation. The asynchronous save runs audit, domain events, ID generation (as in 10.x). The other members are
/// forwarded in the order audit, domain events, ID generation. The bridge runs at the position of the library in the
/// context's interceptor list: after the interceptors added in the <c>AddDbContext</c> options action, before those
/// added in <c>OnConfiguring</c>.
/// </para>
/// </remarks>
internal sealed class ScopedSaveChangesInterceptor : ISaveChangesInterceptor
{
    private static (AuditInterceptor? Audit, DomainEventInterceptor? Events, IdGenerationInterceptor? Ids) Resolve(in ContextServices services) =>
        (services.Get<AuditInterceptor>(), services.Get<DomainEventInterceptor>(), services.Get<IdGenerationInterceptor>());

    /// <inheritdoc />
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        if (events != null) result = events.SavingChanges(eventData, result);
        if (audit != null) result = audit.SavingChanges(eventData, result);
        if (ids != null) result = ids.SavingChanges(eventData, result);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        if (audit != null) result = await audit.SavingChangesAsync(eventData, result, cancellationToken);
        if (events != null) result = await events.SavingChangesAsync(eventData, result, cancellationToken);
        if (ids != null) result = await ids.SavingChangesAsync(eventData, result, cancellationToken);
        return result;
    }

    /// <inheritdoc />
    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        if (audit != null) result = audit.SavedChanges(eventData, result);
        if (events != null) result = events.SavedChanges(eventData, result);
        if (ids != null) result = ids.SavedChanges(eventData, result);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        if (audit != null) result = await audit.SavedChangesAsync(eventData, result, cancellationToken);
        if (events != null) result = await events.SavedChangesAsync(eventData, result, cancellationToken);
        if (ids != null) result = await ids.SavedChangesAsync(eventData, result, cancellationToken);
        return result;
    }

    /// <inheritdoc />
    public void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        audit?.SaveChangesFailed(eventData);
        events?.SaveChangesFailed(eventData);
        ids?.SaveChangesFailed(eventData);
    }

    /// <inheritdoc />
    public async Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        if (audit != null) await audit.SaveChangesFailedAsync(eventData, cancellationToken);
        if (events != null) await events.SaveChangesFailedAsync(eventData, cancellationToken);
        if (ids != null) await ids.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    /// <inheritdoc />
    public void SaveChangesCanceled(DbContextEventData eventData)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        audit?.SaveChangesCanceled(eventData);
        events?.SaveChangesCanceled(eventData);
        ids?.SaveChangesCanceled(eventData);
    }

    /// <inheritdoc />
    public async Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        if (audit != null) await audit.SaveChangesCanceledAsync(eventData, cancellationToken);
        if (events != null) await events.SaveChangesCanceledAsync(eventData, cancellationToken);
        if (ids != null) await ids.SaveChangesCanceledAsync(eventData, cancellationToken);
    }

    /// <inheritdoc />
    public InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        if (audit != null) result = audit.ThrowingConcurrencyException(eventData, result);
        if (events != null) result = events.ThrowingConcurrencyException(eventData, result);
        if (ids != null) result = ids.ThrowingConcurrencyException(eventData, result);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        var (audit, events, ids) = Resolve(services);
        if (audit != null) result = await audit.ThrowingConcurrencyExceptionAsync(eventData, result, cancellationToken);
        if (events != null) result = await events.ThrowingConcurrencyExceptionAsync(eventData, result, cancellationToken);
        if (ids != null) result = await ids.ThrowingConcurrencyExceptionAsync(eventData, result, cancellationToken);
        return result;
    }
}
