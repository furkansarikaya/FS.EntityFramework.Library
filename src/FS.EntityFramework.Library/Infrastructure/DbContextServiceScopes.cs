using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Infrastructure;

/// <summary>
/// Remembers which dependency injection scope handed out each <see cref="DbContext"/> instance, so services that
/// must be shared by many contexts (interceptors in pooled or singleton options, EF Core's cached value generators)
/// can resolve scoped services from the right scope for every call, without ever capturing a scoped service.
/// </summary>
/// <remarks>
/// The scope is recorded by the context registration that <c>AddFSEntityFramework&lt;TContext&gt;()...Build()</c>
/// installs; pooled contexts are re-recorded on every lease. Weak keys: an entry never keeps a context alive.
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
    internal static void Attach(DbContext context, IServiceProvider scopedServices) =>
        Scopes.AddOrUpdate(context, scopedServices);

    /// <summary>
    /// Returns the service provider of the scope that resolved <paramref name="context"/>, or <see langword="null"/>
    /// when the context was not resolved through the library's registration (created with <c>new</c>, by
    /// <c>IDbContextFactory</c>, or at design time).
    /// </summary>
    /// <param name="context">The context.</param>
    /// <returns>The scoped service provider, or <see langword="null"/>.</returns>
    internal static IServiceProvider? Find(DbContext? context) =>
        context != null && Scopes.TryGetValue(context, out var services) ? services : null;
}
