using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Outbox;
using FS.EntityFramework.Library.ValueGeneration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Stateless bridge that <c>Build()</c> adds once to the context options. On every call it resolves the library's
/// interceptors (<see cref="AuditInterceptor"/>, <see cref="SoftDeleteInterceptor"/>,
/// <see cref="DomainEventInterceptor"/>, <see cref="IdGenerationInterceptor"/>, including registered subclasses), the
/// outbox writer (<c>WithOutbox()</c>) and
/// the scoped or transient interceptors registered with <c>WithInterceptor&lt;T&gt;()</c>, and forwards every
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
/// is refused the library has changed nothing (no audit values, no soft delete conversion); then audit, soft delete,
/// outbox write, aggregate versions (<c>WithOptimisticConcurrency()</c>), ID generation. The asynchronous save runs
/// audit, soft delete, domain events, outbox write, aggregate versions, ID generation. The outbox also captures the
/// pending integration events just before the domain events (which clear them): the asynchronous save adds their rows
/// there, the synchronous one only serializes them (nothing changes before its guard) and adds them in the write. With
/// <c>WithMultiTenancy()</c> the tenant write guard (<see cref="TenantWriteGuard"/>) runs right after audit and once
/// more after ID generation (before the change history, so a rejected save records no trail rows), so entities that
/// domain event handlers add or change are stamped and checked too. Versions come after soft delete (a soft delete is a write)
/// and after event handlers (aggregates they change are written too). The other members are forwarded in the
/// asynchronous order. The <c>WithOptimisticConcurrency()</c> conflict translation is not part of the bridge: it is
/// <see cref="ConcurrencyTranslationInterceptor"/>, added after the singleton <c>WithInterceptor&lt;T&gt;()</c>
/// interceptors so that they can suppress a conflict first. Scoped and transient
/// <c>WithInterceptor&lt;T&gt;()</c> interceptors run after the library's, in registration order, for every member;
/// one whose type is already among the context's own interceptors (added in <c>AddDbContext</c> or
/// <c>OnConfiguring</c>) is skipped, so it never runs twice. The bridge runs at the position of the library in the
/// context's interceptor list: after the interceptors added in the <c>AddDbContext</c> options action, before those
/// added in <c>OnConfiguring</c>.
/// </para>
/// </remarks>
internal sealed class ScopedSaveChangesInterceptor : ISaveChangesInterceptor
{
    /// <summary>The interceptors for one call, in the order of the asynchronous save and the other members.</summary>
    private static List<ISaveChangesInterceptor> Resolve(in ContextServices services, DbContext? context) =>
        Resolve(services, context, synchronousSaving: false);

    private static List<ISaveChangesInterceptor> Resolve(in ContextServices services, DbContext? context, bool synchronousSaving)
    {
        var list = new List<ISaveChangesInterceptor>(4);
        if (services.Services == null)
            return list;

        var trail = services.Get<AuditTrailInterceptor>();
        if (trail != null && AuditTrailInterceptor.IsFixing(context))
        {
            // The change history key fix-up save writes only trail rows: no stamps, events, versions, ids or
            // application interceptors run for it
            list.Add(trail);
            return list;
        }

        var audit = services.Get<AuditInterceptor>();
        var softDelete = services.Get<SoftDeleteInterceptor>();
        var events = services.Get<DomainEventInterceptor>();
        var outbox = services.Get<OutboxWriter>() is { } writer ? new OutboxSaveSteps(writer, synchronousSaving) : null;
        var ids = services.Get<IdGenerationInterceptor>();
        var versions = FindConcurrency(context) is { IncrementVersionOnModify: true } ? AggregateVersionInterceptor.Instance : null;
        var tenant = services.Get<TenantOptions>() != null ? new TenantWriteGuard(services.Services) : null;

        // The outbox captures the pending integration events before the event interceptor clears them (async: adds
        // their rows; sync: only serializes, the events guard must find nothing changed) and writes the rest after it
        if (synchronousSaving && outbox != null) list.Add(outbox.Capture);
        if (synchronousSaving && events != null) list.Add(events);
        if (audit != null) list.Add(audit);
        if (tenant != null) list.Add(tenant);
        if (softDelete != null) list.Add(softDelete);
        if (!synchronousSaving && outbox != null) list.Add(outbox.Capture);
        if (!synchronousSaving && events != null) list.Add(events);
        if (outbox != null) list.Add(outbox.Write);
        if (versions != null) list.Add(versions);
        if (ids != null) list.Add(ids);

        // Again, for the entities added or changed by the steps after the first check (domain event handlers), and
        // before the change history, so a rejected save records nothing
        if (tenant != null) list.Add(tenant);
        if (trail != null) list.Add(trail);

        AddApplicationInterceptors(services.Services, context, list);
        return list;
    }

    /// <summary>
    /// Adds the scoped and transient <c>WithInterceptor&lt;T&gt;()</c> interceptors for the context's type, except
    /// those whose type the context options already contain.
    /// </summary>
    private static void AddApplicationInterceptors(IServiceProvider services, DbContext? context, List<ISaveChangesInterceptor> list)
    {
        if (context == null)
            return;

        IEnumerable<IInterceptor>? configured = null;
        foreach (var registration in services.GetServices<FSInterceptorRegistration>())
        {
            if (registration.Lifetime == ServiceLifetime.Singleton || !registration.ContextType.IsInstanceOfType(context))
                continue;

            configured ??= context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors ?? [];
            if (configured.Any(i => i.GetType() == registration.InterceptorType))
                continue;

            if (services.GetService(registration.InterceptorType) is ISaveChangesInterceptor interceptor)
                list.Add(interceptor);
        }
    }

    /// <inheritdoc />
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context, synchronousSaving: true))
            result = interceptor.SavingChanges(eventData, result);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            result = await interceptor.SavingChangesAsync(eventData, result, cancellationToken);
        return result;
    }

    /// <inheritdoc />
    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            result = interceptor.SavedChanges(eventData, result);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            result = await interceptor.SavedChangesAsync(eventData, result, cancellationToken);
        return result;
    }

    /// <inheritdoc />
    public void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            interceptor.SaveChangesFailed(eventData);
    }

    /// <inheritdoc />
    public async Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            await interceptor.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    /// <inheritdoc />
    public void SaveChangesCanceled(DbContextEventData eventData)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            interceptor.SaveChangesCanceled(eventData);
    }

    /// <inheritdoc />
    public async Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            await interceptor.SaveChangesCanceledAsync(eventData, cancellationToken);
    }

    /// <inheritdoc />
    public InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
    {
        using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            result = interceptor.ThrowingConcurrencyException(eventData, result);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        await using var services = DbContextServiceScopes.Acquire(eventData.Context);
        foreach (var interceptor in Resolve(services, eventData.Context))
            result = await interceptor.ThrowingConcurrencyExceptionAsync(eventData, result, cancellationToken);
        return result;
    }

    private static OptimisticConcurrencyOptionsExtension? FindConcurrency(DbContext? context) =>
        context?.GetService<IDbContextOptions>().FindExtension<OptimisticConcurrencyOptionsExtension>();
}

/// <summary>
/// One <c>WithInterceptor&lt;T&gt;()</c> registration (a singleton descriptor per call). Singleton interceptors are
/// added to the context options by <c>FSDbContextOptionsConfiguration</c>; scoped and transient ones (save changes
/// interceptors only) are run by <see cref="ScopedSaveChangesInterceptor"/> per call, from the context's scope.
/// </summary>
/// <param name="ContextType">The context type of the builder.</param>
/// <param name="InterceptorType">The interceptor type (registered as itself).</param>
/// <param name="Lifetime">Its service lifetime.</param>
internal sealed record FSInterceptorRegistration(Type ContextType, Type InterceptorType, ServiceLifetime Lifetime);
