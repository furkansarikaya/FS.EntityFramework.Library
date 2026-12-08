using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Context-level multi-tenancy helpers (<c>WithMultiTenancy()</c>): the current tenant of a context and the explicit
/// bypass of the tenant write checks.
/// </summary>
public static class DbContextTenantExtensions
{
    private sealed class BypassState
    {
        internal int Depth;
    }

    private static readonly ConditionalWeakTable<DbContext, BypassState> Bypasses = new();

    /// <summary>
    /// Returns the current tenant of <paramref name="context"/>: <see cref="ITenantProvider.CurrentTenantId"/> of the
    /// scope that resolved the context (a pooled context reads it again on every lease; a context without a scope,
    /// for example from <c>IDbContextFactory&lt;TContext&gt;</c>, reads it from a short-lived scope of its
    /// application service provider). An empty or white-space tenant is treated as no tenant.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <returns>The current tenant, or <see langword="null"/> when none is established.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// <see cref="TenantOptions.RequireTenant"/> is set (the default) and there is no current tenant, or the context
    /// has no <c>WithMultiTenancy()</c> configuration.
    /// </exception>
    /// <remarks>
    /// The tenant query filter (<see cref="TenantQueryFilterExtensions.ApplyTenantQueryFilters"/>) calls this method
    /// for every query on a tenant entity, so with <see cref="TenantOptions.RequireTenant"/> such a query throws
    /// instead of running without a tenant.
    /// </remarks>
    public static string? GetCurrentTenantId(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var services = DbContextServiceScopes.Acquire(context);
        var tenant = Read(services.Services, out var options, out var invalid);
        if (options == null)
            throw new InvalidOperationException(
                $"The {context.GetType().Name} has no multi-tenancy configuration: register it with " +
                "AddFSEntityFramework<TContext>().WithMultiTenancy(...).Build() and resolve the context from the container.");
        if (tenant == null && options.RequireTenant)
            throw invalid ? InvalidTenant() : NoTenant();
        return tenant;
    }

    /// <summary>
    /// The value the tenant query filter compares with: the current tenant, or <see cref="NoTenantSentinel"/> when
    /// there is none (<see cref="TenantOptions.RequireTenant"/> off). Called once per query execution.
    /// </summary>
    internal static string TenantFilterValue(DbContext context) => GetCurrentTenantId(context) ?? NoTenantSentinel;

    /// <summary>
    /// Matches no row: it contains control characters, which a valid tenant never does (the built-in validation rejects
    /// them, so no stamped row carries it), it is not <see langword="null"/>, so SQL equality never matches rows whose
    /// TenantId is NULL, and it avoids NUL, which PostgreSQL text cannot hold.
    /// </summary>
    internal const string NoTenantSentinel = "\u0001FS.NoTenant\u0001";

    /// <summary>
    /// Turns off the tenant write checks (<see cref="TenantOptions.BlockCrossTenantWrites"/>) of
    /// <paramref name="context"/> until the returned scope is disposed, for deliberate cross-tenant administration.
    /// Query filters are not affected: use <see cref="TenantQueryFilterExtensions.IgnoreTenantFilter{TEntity}"/> for
    /// that. Added entities without a tenant are still stamped when there is a current tenant, and every written
    /// <see cref="ITenantEntity.TenantId"/> must still be a valid tenant identifier.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <returns>A scope that restores the checks when disposed (once; scopes can be nested).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The bypass belongs to the context instance and is cleared when a pooled context is returned to the pool or
    /// leased again, so it never carries over to another request.
    /// </remarks>
    public static IDisposable BypassTenantChecks(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var state = Bypasses.GetOrCreateValue(context);
        Interlocked.Increment(ref state.Depth);
        return new BypassScope(state);
    }

    /// <summary>Whether a <see cref="BypassTenantChecks"/> scope is open on <paramref name="context"/>.</summary>
    internal static bool IsBypassed(DbContext context) =>
        Bypasses.TryGetValue(context, out var state) && Volatile.Read(ref state.Depth) > 0;

    /// <summary>Removes the bypass state (pool return, new lease).</summary>
    internal static void Clear(DbContext context) => Bypasses.Remove(context);

    /// <summary>
    /// Reads the current tenant from <paramref name="services"/>: <see langword="null"/> when there is none (empty or
    /// white space) or it is invalid (<paramref name="invalid"/>), after <see cref="TenantOptions.NormalizeTenantId"/>.
    /// An identifier that <see cref="IsValidTenantId"/> rejects is invalid (a padded identifier could match another
    /// tenant's rows under a lenient database collation).
    /// </summary>
    internal static string? Read(IServiceProvider? services, out TenantOptions? options, out bool invalid)
    {
        invalid = false;
        options = services?.GetService<TenantOptions>();
        if (options == null)
            return null;
        var tenant = services!.GetService<ITenantProvider>()?.CurrentTenantId;
        if (string.IsNullOrWhiteSpace(tenant))
            return null;
        if (options.NormalizeTenantId is { } normalize)
        {
            tenant = normalize(tenant);
            if (string.IsNullOrWhiteSpace(tenant))
                return null;
        }

        if (IsValidTenantId(tenant, options))
            return tenant;

        invalid = true;
        return null;
    }

    /// <summary>
    /// Whether <paramref name="tenant"/> is a valid tenant identifier: not empty, no leading or trailing white space, no
    /// control, format (for example zero-width), line or paragraph separator characters, no unpaired surrogate, and
    /// accepted by <see cref="TenantOptions.ValidateTenantId"/>. Such characters could make two spellings match under a
    /// lenient collation or hide the difference between two identifiers; the no-tenant sentinel is never valid.
    /// </summary>
    internal static bool IsValidTenantId(string? tenant, TenantOptions options)
    {
        if (string.IsNullOrEmpty(tenant) || char.IsWhiteSpace(tenant[0]) || char.IsWhiteSpace(tenant[^1]))
            return false;

        var remaining = tenant.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done)
                return false;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
            remaining = remaining[consumed..];
        }

        return options.ValidateTenantId?.Invoke(tenant) != false;
    }

    internal static InvalidOperationException InvalidTenant() => new(
        "The current tenant identifier is not valid: it has leading or trailing white space, control, format or separator " +
        "characters, or TenantOptions.ValidateTenantId rejected it. It is treated as no tenant.");

    internal static InvalidOperationException NoTenant() => new(
        "There is no current tenant, and WithMultiTenancy() requires one (TenantOptions.RequireTenant). Establish the " +
        "tenant before using tenant entities, or use IgnoreTenantFilter() / BypassTenantChecks() for deliberate " +
        "cross-tenant work.");

    private sealed class BypassScope(BypassState state) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            // Decrements the state this scope opened. After a pool return that state is detached from the context
            // (Clear), so a late dispose of an earlier lease's scope never touches the current lease's bypass
            Interlocked.Decrement(ref state.Depth);
        }
    }
}
