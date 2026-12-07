using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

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
/// and the entry of a context that outlives its scope (pooled) is removed when the scope ends, so it never keeps a
/// disposed scope or its services alive.
/// </para>
/// </remarks>
internal static class DbContextServiceScopes
{
    private static readonly ConditionalWeakTable<DbContext, IServiceProvider> Scopes = new();

    /// <summary>
    /// Records <paramref name="scopedServices"/> as the service provider of <paramref name="context"/>, replacing
    /// any earlier one (a pooled context leased again by another scope).
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="scopedServices">The provider of the scope that resolved the context.</param>
    internal static void Attach(DbContext context, IServiceProvider scopedServices)
    {
        lock (Scopes)
            Scopes.AddOrUpdate(context, scopedServices);
    }

    /// <summary>
    /// Removes the entry of <paramref name="context"/>, but only while it still points to
    /// <paramref name="scopedServices"/> (a pooled context may already have been leased by another scope).
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="scopedServices">The provider of the scope that is ending.</param>
    internal static void Detach(DbContext context, IServiceProvider scopedServices)
    {
        lock (Scopes)
        {
            if (Scopes.TryGetValue(context, out var current) && ReferenceEquals(current, scopedServices))
                Scopes.Remove(context);
        }
    }

    /// <summary>
    /// Removes the entry of <paramref name="context"/> (the context went back to the pool).
    /// </summary>
    /// <param name="context">The context.</param>
    internal static void Detach(DbContext context)
    {
        lock (Scopes)
            Scopes.Remove(context);
    }

    /// <summary>
    /// Returns the service provider of the scope that resolved <paramref name="context"/>, or <see langword="null"/>
    /// when the context was not resolved through the library's registration (created with <c>new</c>, by
    /// <c>IDbContextFactory</c>, at design time) or its scope has ended.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <returns>The scoped service provider, or <see langword="null"/>.</returns>
    internal static IServiceProvider? Find(DbContext? context) =>
        context != null && Scopes.TryGetValue(context, out var services) ? services : null;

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
internal sealed class FSContextOptionsExtension : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    /// <inheritdoc />
    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public void ApplyServices(IServiceCollection services) =>
        new EntityFrameworkServicesBuilder(services)
            .TryAdd<IResettableService, FSContextStateResetter>();

    /// <inheritdoc />
    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "FSContextState ";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) =>
            debugInfo["FS:ContextState"] = "1";
    }
}
