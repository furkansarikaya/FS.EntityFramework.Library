using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Outbox;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.ValueGeneration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Stateless bridge that <c>Build()</c> adds once to the context options. On every call it resolves the library's
/// interceptors (<see cref="AuditInterceptor"/>, <see cref="SoftDeleteInterceptor"/>,
/// <see cref="DomainEventInterceptor"/>, <see cref="IdGenerationInterceptor"/>, including registered subclasses), domain
/// validation (<c>WithDomainValidation()</c>), the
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
/// Order of <c>SavingChangesAsync</c>: audit, tenant write guard (<c>WithMultiTenancy()</c>,
/// <see cref="TenantWriteGuard"/>), soft delete, outbox capture, domain events, the second audit and soft delete pass
/// for what the handlers added, changed or removed (<see cref="HandlerChangesStep"/>, same <see cref="SaveStamp"/>:
/// one timestamp, no entity twice), domain validation (<see cref="DomainValidationStep"/>, so what the handlers changed
/// is checked too), outbox write, aggregate versions (<c>WithOptimisticConcurrency()</c>), ID generation, tenant write
/// guard again (entities of the handlers are stamped and checked too), change history. The synchronous
/// <c>SaveChanges()</c> runs the outbox capture (serialize only) and the domain event interceptor first, so when
/// synchronous dispatch is refused the library has changed nothing; then audit, tenant guard, soft delete, domain
/// validation, outbox write, versions, IDs, tenant guard, change history (no handlers ran, so no second pass). The outbox captures the
/// pending integration events before the domain events clear them. Versions come after soft delete (a soft delete is a
/// write) and after event handlers (aggregates they change are written too). The change history comes after the second
/// tenant check, so a rejected save records no trail rows.
/// </para>
/// <para>
/// The members after the write (<c>SavedChanges</c>, <c>SaveChangesFailed</c>, <c>SaveChangesCanceled</c>,
/// <c>ThrowingConcurrencyException</c>) run audit and soft delete (end of a hard delete request), the change history
/// (key fix-up save), the outbox (completion), then the domain events (post-save handlers) last: the handlers run once
/// the library has completed the save, and one that saves the same context starts from a clean state. A step that
/// throws while saving fails the save here (EF Core calls no failure callback for it): the events the handlers handled
/// follow the unaccepted changes and the change history state of the save is dropped.
/// </para>
/// <para>
/// The <c>WithOptimisticConcurrency()</c> conflict translation is not part of the bridge: it is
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
    /// <summary>
    /// The interceptors for one call of a member that runs once the changes are written (or failed to be):
    /// <c>SavedChanges</c>, <c>SaveChangesFailed</c>, <c>SaveChangesCanceled</c> and
    /// <c>ThrowingConcurrencyException</c>. The domain event interceptor comes after the library's other steps there,
    /// so post-save handlers run once the library has completed the save (hard delete request ended, change history
    /// keys fixed up, outbox events completed), and a handler that saves the same context starts from a clean state.
    /// </summary>
    private static List<ISaveChangesInterceptor> Resolve(in ContextServices services, DbContext? context) =>
        Resolve(services, context, Stage.Completing, stamp: null);

    /// <summary>Which member a list is resolved for.</summary>
    private enum Stage { SavingSynchronously, SavingAsynchronously, Completing }

    private static List<ISaveChangesInterceptor> Resolve(in ContextServices services, DbContext? context, Stage stage, SaveStamp? stamp)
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

        var synchronousSaving = stage == Stage.SavingSynchronously;
        var audit = services.Get<AuditInterceptor>();
        var softDelete = services.Get<SoftDeleteInterceptor>();
        var events = services.Get<DomainEventInterceptor>();
        var outbox = services.Get<OutboxWriter>() is { } writer ? new OutboxSaveSteps(writer, synchronousSaving) : null;
        var ids = services.Get<IdGenerationInterceptor>();
        var validation = services.Get<DomainValidationEnabled>() != null ? new DomainValidationStep(services.Services) : null;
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
        if (stage == Stage.SavingAsynchronously && events != null)
        {
            list.Add(events);
            // What the handlers added, changed or removed is stamped and soft-deleted too, with the same stamp
            if (stamp != null && (audit != null || softDelete != null))
                list.Add(new HandlerChangesStep(audit, softDelete, stamp));
        }
        if (validation != null && stage != Stage.Completing) list.Add(validation);
        if (outbox != null && stage != Stage.Completing) list.Add(outbox.Write);
        if (versions != null) list.Add(versions);
        if (ids != null) list.Add(ids);

        // Again, for the entities added or changed by the steps after the first check (domain event handlers), and
        // before the change history, so a rejected save records nothing
        if (tenant != null) list.Add(tenant);
        if (trail != null) list.Add(trail);
        if (stage == Stage.Completing)
        {
            // After the change history key fix-up: the outbox completes the saved events, then the post-save handlers
            if (outbox != null) list.Add(outbox.Write);
            if (events != null) list.Add(events);
        }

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
        var context = eventData.Context;
        var stamp = new SaveStamp();
        using var current = SaveStamp.Enter(context, stamp);
        using var services = DbContextServiceScopes.Acquire(context);
        var depth = context == null ? 0 : AuditTrailInterceptor.Depth(context);
        try
        {
            foreach (var interceptor in Resolve(services, context, Stage.SavingSynchronously, stamp))
                result = interceptor.SavingChanges(eventData, result);
            return result;
        }
        catch when (context != null)
        {
            Failed(context, depth);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var context = eventData.Context;
        var stamp = new SaveStamp();
        using var current = SaveStamp.Enter(context, stamp);
        await using var services = DbContextServiceScopes.Acquire(context);
        var depth = context == null ? 0 : AuditTrailInterceptor.Depth(context);
        try
        {
            foreach (var interceptor in Resolve(services, context, Stage.SavingAsynchronously, stamp))
                result = await interceptor.SavingChangesAsync(eventData, result, cancellationToken);
            return result;
        }
        catch when (context != null)
        {
            Failed(context, depth);
            throw;
        }
    }

    /// <summary>
    /// A step of the library or a scoped application interceptor threw while saving: EF Core calls no failure
    /// callback for that, so the save is failed here as <c>SaveChangesFailed</c> would: the events the handlers
    /// already handled follow the unaccepted changes, and this save's change history state is dropped.
    /// </summary>
    private static void Failed(DbContext context, int depth)
    {
        Events.PostSaveDomainEvents.Fail(context);
        AuditTrailInterceptor.Unwind(context, depth);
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
