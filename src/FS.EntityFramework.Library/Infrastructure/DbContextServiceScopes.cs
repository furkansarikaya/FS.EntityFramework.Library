using System.Diagnostics.CodeAnalysis;
// FSChangeTrackerFactory replaces EF Core's IChangeTrackerFactory (an internal EF Core API, EF1001): it is the only
// way to configure every context instance's ChangeTracker before application code can use it.
#pragma warning disable EF1001
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.Infrastructure;

/// <summary>
/// Remembers which dependency injection scope handed out each <see cref="DbContext"/> instance, so services that
/// must be shared by many contexts (interceptors in pooled or singleton options, EF Core's cached value generators)
/// can resolve scoped services from the right scope for every call, without ever capturing a scoped service.
/// </summary>
/// <remarks>
/// <para>
/// The scope is recorded by the context registration that <c>AddFSEntityFramework&lt;TContext&gt;()...Build()</c>
/// installs, and removed again when that scope is disposed (<see cref="DbContextScopeTracker"/>) and when a pooled
/// context goes back to the pool (<see cref="FSContextStateResetter"/>). A pooled context is recorded again on
/// every lease.
/// </para>
/// <para>
/// Bounded and leak free: the table has weak keys, so an entry never keeps a context alive and disappears with it,
/// and the entry of a context that outlives its scope (pooled) is emptied when the scope ends, so it never keeps a
/// disposed scope or its services alive.
/// </para>
/// </remarks>
internal static class DbContextServiceScopes
{
    /// <summary>
    /// One slot per context, created on its first resolve and reused for every later lease of a pooled context.
    /// Lock free: <see cref="ConditionalWeakTable{TKey,TValue}"/> is thread safe, and the slot's value is only
    /// written with <see cref="Volatile"/> / <see cref="Interlocked"/>, so resolving a context never takes a lock
    /// shared by the whole process. An empty slot keeps no scope alive.
    /// </summary>
    private static readonly ConditionalWeakTable<DbContext, StrongBox<IServiceProvider?>> Scopes = new();

    /// <summary>
    /// Records <paramref name="scopedServices"/> as the service provider of <paramref name="context"/>, replacing
    /// any earlier one (a pooled context leased again by another scope).
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="scopedServices">The provider of the scope that resolved the context.</param>
    internal static void Attach(DbContext context, IServiceProvider scopedServices) =>
        Volatile.Write(ref Scopes.GetValue(context, static _ => new StrongBox<IServiceProvider?>()).Value, scopedServices);

    /// <summary>
    /// Removes the entry of <paramref name="context"/>, but only while it still points to
    /// <paramref name="scopedServices"/> (a pooled context may already have been leased by another scope): a single
    /// compare-and-swap, so an <see cref="Attach"/> of the next scope is never undone.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="scopedServices">The provider of the scope that is ending.</param>
    internal static void Detach(DbContext context, IServiceProvider scopedServices)
    {
        if (Scopes.TryGetValue(context, out var slot))
            Interlocked.CompareExchange(ref slot.Value, null, scopedServices);
    }

    /// <summary>
    /// Removes the entry of <paramref name="context"/> (the context went back to the pool).
    /// </summary>
    /// <param name="context">The context.</param>
    internal static void Detach(DbContext context)
    {
        if (Scopes.TryGetValue(context, out var slot))
            Volatile.Write(ref slot.Value, null);
    }

    /// <summary>
    /// Returns the service provider of the scope that resolved <paramref name="context"/>, or <see langword="null"/>
    /// when the context was not resolved through the library's registration (created with <c>new</c>, by
    /// <c>IDbContextFactory</c>, at design time) or its scope has ended.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <returns>The scoped service provider, or <see langword="null"/>.</returns>
    internal static IServiceProvider? Find(DbContext? context) =>
        context != null && Scopes.TryGetValue(context, out var slot) ? Volatile.Read(ref slot.Value) : null;

    /// <summary>
    /// Returns the services to use for one call on <paramref name="context"/>: the scope that resolved the context
    /// or, for a context that has none (created by <c>IDbContextFactory&lt;TContext&gt;</c>, or with <c>new</c> and
    /// options built by the container), a new scope of the context's application service provider that the caller
    /// disposes as soon as the call ends, so nothing it resolves is captured. Returns an empty value when the
    /// context has no application service provider either.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <returns>The services for this call; dispose it when the call ends.</returns>
    internal static ContextServices Acquire(DbContext? context)
    {
        if (context == null)
            return default;

        var services = Find(context);
        if (services != null)
            return new ContextServices(services, null);

        var applicationServices = context.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
        var scopeFactory = applicationServices?.GetService<IServiceScopeFactory>();
        if (scopeFactory == null)
            return default;

        var scope = scopeFactory.CreateAsyncScope();
        return new ContextServices(scope.ServiceProvider, scope);
    }
}

/// <summary>
/// The services for one call on a context (see <see cref="DbContextServiceScopes.Acquire"/>). Disposes the
/// short-lived scope it created, if any.
/// </summary>
/// <param name="services">The service provider, or <see langword="null"/>.</param>
/// <param name="ownedScope">The scope created for this call, or <see langword="null"/>.</param>
internal readonly struct ContextServices(IServiceProvider? services, AsyncServiceScope? ownedScope) : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Gets the service provider, or <see langword="null"/> when the context has none.
    /// </summary>
    public IServiceProvider? Services { get; } = services;

    /// <summary>
    /// Resolves <typeparamref name="T"/>, or returns <see langword="null"/>.
    /// </summary>
    /// <typeparam name="T">The service type.</typeparam>
    /// <returns>The service, or <see langword="null"/>.</returns>
    public T? Get<T>() where T : class => Services?.GetService<T>();

    /// <inheritdoc />
    public void Dispose() => ownedScope?.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ownedScope?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// Transient service that <c>Build()</c> resolves next to every context it hands out. The container disposes it
/// with the scope that resolved the context, which removes the context's entry from
/// <see cref="DbContextServiceScopes"/> if it still points to that scope.
/// </summary>
internal sealed class DbContextScopeTracker : IDisposable
{
    private DbContext? _context;
    private IServiceProvider? _scopedServices;

    /// <summary>
    /// Records <paramref name="context"/> as resolved by <paramref name="scopedServices"/>.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="scopedServices">The provider of the resolving scope.</param>
    internal void Track(DbContext context, IServiceProvider scopedServices)
    {
        _context = context;
        _scopedServices = scopedServices;
        DbContextServiceScopes.Attach(context, scopedServices);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_context != null && _scopedServices != null)
            DbContextServiceScopes.Detach(_context, _scopedServices);
        _context = null;
        _scopedServices = null;
    }
}

/// <summary>
/// EF Core resettable service (registered in every configured context's internal service provider by
/// <see cref="FSContextOptionsExtension"/>). EF Core calls it when a pooled context goes back to the pool, and it
/// clears all per-context state the library keeps: the pending hard delete request (<c>HardDeleteAsync</c>) and the
/// recorded DI scope. A context leased again therefore starts clean.
/// </summary>
/// <param name="currentContext">The context this service belongs to.</param>
internal sealed class FSContextStateResetter(ICurrentDbContext currentContext) : IResettableService
{
    /// <inheritdoc />
    public void ResetState()
    {
        var context = currentContext.Context;
        Extensions.DbContextSoftDeleteExtensions.ClearState(context);
        Outbox.OutboxWriter.Reset(context);
        Interceptors.AuditTrailInterceptor.Reset(context);
        Extensions.DbContextTenantExtensions.Clear(context);
        Events.PostSaveDomainEvents.Reset(context);
        DbContextServiceScopes.Detach(context);
    }

    /// <inheritdoc />
    public Task ResetStateAsync(CancellationToken cancellationToken = default)
    {
        ResetState();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Provider-agnostic options extension that <c>Build()</c> adds to every configured context: registers
/// <see cref="FSContextStateResetter"/> in the context's internal service provider.
/// </summary>
/// <param name="deferCascades">
/// When the library converts deletes into soft deletes (<c>WithSoftDelete()</c> or <c>WithAudit()</c>): replaces EF
/// Core's change tracker factory with <see cref="FSChangeTrackerFactory"/>, which defers cascade and orphan deletion
/// to <c>SaveChanges</c>.
/// </param>
internal sealed class FSContextOptionsExtension(bool deferCascades) : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    /// <summary>
    /// Gets whether cascade and orphan deletion are deferred to <c>SaveChanges</c> for every context of these options.
    /// </summary>
    internal bool DeferCascades { get; } = deferCascades;

    /// <inheritdoc />
    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public void ApplyServices(IServiceCollection services)
    {
        new EntityFrameworkServicesBuilder(services)
            .TryAdd<IResettableService, FSContextStateResetter>();

        // The provider's ApplyServices usually ran first and registered EF Core's factory: replace it
        if (DeferCascades)
            services.Replace(ServiceDescriptor.Scoped<IChangeTrackerFactory, FSChangeTrackerFactory>());
    }

    /// <inheritdoc />
    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "FSContextState ";

        private new FSContextOptionsExtension Extension => (FSContextOptionsExtension)base.Extension;

        public override int GetServiceProviderHashCode() => Extension.DeferCascades ? 1 : 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo info && info.Extension.DeferCascades == Extension.DeferCascades;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["FS:ContextState"] = "1";
            debugInfo["FS:DeferCascades"] = Extension.DeferCascades ? "1" : "0";
        }
    }
}

/// <summary>
/// EF Core change tracker factory that sets <see cref="ChangeTracker.CascadeDeleteTiming"/> and
/// <see cref="ChangeTracker.DeleteOrphansTiming"/> to <see cref="CascadeTiming.OnSaveChanges"/> on every context it
/// creates (registered by <see cref="FSContextOptionsExtension"/> when the library converts deletes into soft
/// deletes). <c>Remove()</c> then changes only the removed entity, and the save interceptor turns a removed
/// <c>ISoftDelete</c> entity into an update before EF Core cascades at save time: nothing below a soft-deleted entity
/// is cascaded, while explicit deletes and foreign key changes of other entities are saved as made.
/// </summary>
/// <remarks>
/// It runs once per context instance, when its change tracker is first created; an assignment in the context's
/// constructor runs after it and wins. It does not cover pooled leases: EF Core snapshots the timing when the pool
/// creates the instance (before the tracker exists, so <c>Immediate</c>) and restores that snapshot on every later
/// lease. Pooled contexts therefore get the timing again on every lease from <see cref="CascadeDeferral"/>.
/// </remarks>
/// <summary>
/// Sets the deferred cascade timing on a pooled context at every lease (see <see cref="FSChangeTrackerFactory"/>):
/// applied by the library's context registration and by the decorated <c>IDbContextFactory&lt;TContext&gt;</c> of
/// pooled registrations. A leased context is already initialized, so this initializes nothing.
/// </summary>
internal static class CascadeDeferral
{
    internal static void Apply(DbContext context)
    {
        var tracker = context.ChangeTracker;
        tracker.CascadeDeleteTiming = CascadeTiming.OnSaveChanges;
        tracker.DeleteOrphansTiming = CascadeTiming.OnSaveChanges;
    }
}

/// <summary>
/// Decorates the pooled <see cref="IDbContextFactory{TContext}"/> (<c>AddPooledDbContextFactory</c>): every context it
/// hands out gets the deferred cascade timing (<see cref="CascadeDeferral"/>).
/// </summary>
/// <typeparam name="TContext">The context type.</typeparam>
/// <param name="inner">The factory registered by EF Core.</param>
internal sealed class CascadeDeferringDbContextFactory<[DynamicallyAccessedMembers(TrimAnnotations.Context)] TContext>(IDbContextFactory<TContext> inner) : IDbContextFactory<TContext>
    where TContext : DbContext
{
    /// <inheritdoc />
    public TContext CreateDbContext()
    {
        var context = inner.CreateDbContext();
        CascadeDeferral.Apply(context);
        return context;
    }

    /// <inheritdoc />
    public async Task<TContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        var context = await inner.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        CascadeDeferral.Apply(context);
        return context;
    }
}

internal sealed class FSChangeTrackerFactory : IChangeTrackerFactory
{
    private static readonly StrongBox<int> ProcessWarning = new();

    private readonly IServiceProvider _services;
    private readonly ICurrentDbContext _currentContext;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Func<IServiceProvider, ChangeTracker> _createDeferring;
    private readonly StrongBox<int> _warned;

    /// <summary>Created by EF Core's internal service provider (scoped).</summary>
    public FSChangeTrackerFactory(IServiceProvider services, ICurrentDbContext currentContext, ILoggerFactory loggerFactory)
        : this(services, currentContext, loggerFactory, CreateDeferring, ProcessWarning)
    {
    }

    /// <summary>For tests: the deferring construction and the warn-once flag are given.</summary>
    internal FSChangeTrackerFactory(IServiceProvider services, ICurrentDbContext currentContext, ILoggerFactory loggerFactory,
        Func<IServiceProvider, ChangeTracker> createDeferring, StrongBox<int> warned)
    {
        _services = services;
        _currentContext = currentContext;
        _loggerFactory = loggerFactory;
        _createDeferring = createDeferring;
        _warned = warned;
    }

    /// <inheritdoc />
    /// <remarks>
    /// When the internal <see cref="ChangeTracker"/> construction fails (an EF Core patch changed it, for example a
    /// <see cref="MissingMethodException"/>), EF Core's own factory creates the tracker (Immediate cascade timing: the
    /// library's fallback path) and one warning is logged per process instead of failing every context.
    /// </remarks>
    public ChangeTracker Create()
    {
        try
        {
            return _createDeferring(_services);
        }
        catch (Exception exception) when (exception is MissingMethodException or MissingMemberException or TypeLoadException
                                              or InvalidOperationException or InvalidCastException)
        {
            if (Interlocked.Exchange(ref _warned.Value, 1) == 0)
            {
                _loggerFactory.CreateLogger("FS.EntityFramework.Library.SoftDelete").LogWarning(exception,
                    "FS.EntityFramework.Library could not create the EF Core change tracker with deferred cascade timing " +
                    "(the internal EF Core API it uses changed: {Message}). Falling back to EF Core's change tracker with " +
                    "immediate cascade timing for {ContextType}: soft delete keeps working through its immediate-timing path. " +
                    "Update FS.EntityFramework.Library to a version built for this EF Core version.",
                    exception.Message, _currentContext.Context.GetType().Name);
            }

            return ActivatorUtilities.CreateInstance<ChangeTrackerFactory>(_services).Create();
        }
    }

    /// <summary>
    /// The deferring construction, in its own non-inlined method so that a changed EF Core constructor fails here
    /// (when this method is compiled) and not in <see cref="Create"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ChangeTracker CreateDeferring(IServiceProvider services) =>
        new(services.GetRequiredService<ICurrentDbContext>().Context, services.GetRequiredService<IStateManager>(),
            services.GetRequiredService<IChangeDetector>(), services.GetRequiredService<Microsoft.EntityFrameworkCore.Metadata.IModel>(),
            services.GetRequiredService<IEntityEntryGraphIterator>())
        {
            CascadeDeleteTiming = CascadeTiming.OnSaveChanges,
            DeleteOrphansTiming = CascadeTiming.OnSaveChanges
        };
}
