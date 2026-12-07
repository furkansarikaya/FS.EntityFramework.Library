using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using FS.EntityFramework.Library.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Configures and bypasses the named tenant query filter <see cref="TenantQueryFilter.Name"/>
/// (<c>WithMultiTenancy()</c>).
/// </summary>
public static class TenantQueryFilterExtensions
{
    private static readonly MethodInfo TenantFilterValueMethod =
        typeof(DbContextTenantExtensions).GetMethod(nameof(DbContextTenantExtensions.TenantFilterValue),
            BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// Applies the named query filter <see cref="TenantQueryFilter.Name"/> to every entity type hierarchy that
    /// implements <see cref="ITenantEntity"/>: a row is visible only when its <see cref="ITenantEntity.TenantId"/>
    /// equals the context's current tenant (<see cref="DbContextTenantExtensions.GetCurrentTenantId"/>). Without a
    /// current tenant a query throws (<c>TenantOptions.RequireTenant</c>, the default) or matches no rows.
    /// </summary>
    /// <param name="modelBuilder">The model being configured.</param>
    /// <param name="context">
    /// The context whose model is being built: pass <see langword="this"/> from <c>OnModelCreating</c>. EF Core turns
    /// the filter's reference to the context into a query parameter that is read from the context executing each
    /// query, so one cached model and one cached query plan serve every tenant, and the tenant value never appears in
    /// the SQL text.
    /// </param>
    /// <remarks>
    /// <para>
    /// Optional: with <c>WithMultiTenancy()</c> the library adds the same filter by model convention to every context
    /// configured through <c>Build()</c> (any context type, <see cref="FSDbContext"/> or not), so it cannot be forgotten.
    /// The name <see cref="TenantQueryFilter.Name"/> is reserved: an application filter with that name throws. EF Core applies query filters to root entity
    /// types only, and the filter on a root covers its derived types; owned types are filtered with their owner and
    /// skipped.
    /// </para>
    /// <para>
    /// The filter is named, so it combines with the soft delete filter and the application's own named filters.
    /// EF Core does not allow an anonymous filter (<c>HasQueryFilter(e =&gt; ...)</c>) together with named ones on the
    /// same entity type.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// An <see cref="ITenantEntity"/> type has an anonymous query filter or a <see cref="TenantQueryFilter.Name"/> filter
    /// the library did not create, does not map
    /// <see cref="ITenantEntity.TenantId"/>, or derives from a root type that does not implement
    /// <see cref="ITenantEntity"/> (its rows could not be isolated).
    /// </exception>
    public static void ApplyTenantQueryFilters(this ModelBuilder modelBuilder, DbContext context)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentNullException.ThrowIfNull(context);

        foreach (IMutableEntityType entityType in TenantRoots(modelBuilder.Model))
        {
            if (!HasLibraryFilter(entityType))
            {
                entityType.SetQueryFilter(TenantQueryFilter.Name, CreateFilter(entityType.ClrType, context));
                entityType.SetAnnotation(FilterMarker, true);
            }
        }
    }

    /// <summary>
    /// Entity type annotation that marks the <see cref="TenantQueryFilter.Name"/> filter as the library's own
    /// (<see cref="HasLibraryFilter"/>).
    /// </summary>
    internal const string FilterMarker = "FS:TenantFilter";

    /// <summary>
    /// Whether <paramref name="entityType"/> declares the library's tenant filter: <see langword="false"/> when it has no
    /// <see cref="TenantQueryFilter.Name"/> filter. A filter with that name that the library did not create (no
    /// <see cref="FilterMarker"/>, or another expression) throws: the name is reserved, and an application filter with
    /// it would silently replace the tenant isolation.
    /// </summary>
    internal static bool HasLibraryFilter(IReadOnlyEntityType entityType)
    {
        var filter = entityType.GetDeclaredQueryFilters().FirstOrDefault(f => f.Key == TenantQueryFilter.Name);
        if (filter == null)
            return false;
        if (entityType.FindAnnotation(FilterMarker)?.Value is true && IsLibraryFilter(filter.Expression))
            return true;

        throw new InvalidOperationException(
            $"Entity type '{entityType.DisplayName()}' has a query filter named '{TenantQueryFilter.Name}' that " +
            "FS.EntityFramework.Library did not create. That name is reserved for the tenant filter of WithMultiTenancy(), " +
            "and another filter with it would replace the tenant isolation: give the application's filter another name.");
    }

    /// <summary>Whether <paramref name="filter"/> has the shape <see cref="CreateFilter"/> builds.</summary>
    private static bool IsLibraryFilter(LambdaExpression? filter) =>
        filter is { Parameters: [var entity], Body: BinaryExpression { NodeType: ExpressionType.Equal } body } &&
        body.Left is MemberExpression { Member.Name: nameof(ITenantEntity.TenantId) } member &&
        member.Expression == entity &&
        body.Right is MethodCallExpression { Arguments: [ConstantExpression { Value: DbContext }] } call &&
        call.Method == TenantFilterValueMethod;

    /// <summary>
    /// The root entity types that implement <see cref="ITenantEntity"/> (owned types skipped), validated: each maps
    /// <see cref="ITenantEntity.TenantId"/>, has no anonymous query filter, and no <see cref="ITenantEntity"/> type
    /// derives from a root that is not one.
    /// </summary>
    internal static List<IReadOnlyEntityType> TenantRoots(IReadOnlyModel model)
    {
        var roots = new List<IReadOnlyEntityType>();
        foreach (var entityType in model.GetEntityTypes())
        {
            if (!typeof(ITenantEntity).IsAssignableFrom(entityType.ClrType) || entityType.IsOwned())
                continue;

            var rootType = entityType.GetRootType();
            if (!ReferenceEquals(entityType, rootType))
            {
                if (!typeof(ITenantEntity).IsAssignableFrom(rootType.ClrType))
                    throw new InvalidOperationException(
                        $"Entity type '{entityType.DisplayName()}' implements {nameof(ITenantEntity)}, but its root entity type " +
                        $"'{rootType.DisplayName()}' does not. EF Core can only apply query filters to the root type of a " +
                        $"hierarchy, so '{entityType.DisplayName()}' rows could not be isolated by tenant. " +
                        $"Implement {nameof(ITenantEntity)} on '{rootType.DisplayName()}'.");
                continue;
            }

            if (entityType.FindProperty(nameof(ITenantEntity.TenantId)) == null)
                throw new InvalidOperationException(
                    $"Entity type '{entityType.DisplayName()}' implements {nameof(ITenantEntity)}, but its " +
                    $"{nameof(ITenantEntity.TenantId)} property is not mapped, so its rows could not be isolated by tenant.");

            if (entityType.GetDeclaredQueryFilters().Any(filter => filter.IsAnonymous))
                throw new InvalidOperationException(
                    $"Entity type '{entityType.DisplayName()}' already has an anonymous query filter. EF Core does not combine " +
                    $"anonymous and named filters: name it (HasQueryFilter(\"MyFilter\", e => ...)) so that it can be combined " +
                    $"with '{TenantQueryFilter.Name}'.");

            roots.Add(entityType);
        }

        return roots;
    }

    /// <summary>
    /// <c>e =&gt; e.TenantId == TenantFilterValue(context)</c>. The context is a constant of the context type, which EF
    /// Core replaces with the executing context, so the call becomes one query parameter evaluated once per execution.
    /// Without a tenant the value is a sentinel that matches no row (rows with a NULL TenantId included).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "TenantId is a mapped property of an EF Core entity type that implements ITenantEntity; EF Core's annotations on entity types (DbSet<TEntity>, Entity<TEntity>()) keep their public properties, and the interface property keeps the implementation.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The lambda delegate type is Func<TEntity, bool> over an EF Core mapped entity type, which is a reference type; its instantiation shares canonical code.")]
    internal static LambdaExpression CreateFilter(Type entityClrType, DbContext context)
    {
        var entity = Expression.Parameter(entityClrType, "e");
        var tenant = Expression.Call(TenantFilterValueMethod, Expression.Constant(context, context.GetType()));
        return Expression.Lambda(Expression.Equal(Expression.Property(entity, nameof(ITenantEntity.TenantId)), tenant), entity);
    }

    /// <summary>
    /// Ignores only the tenant filter (<see cref="TenantQueryFilter.Name"/>) in this query, for deliberate cross-tenant
    /// reads; the soft delete filter and the application's other named filters stay active.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="query">The query.</param>
    /// <returns>The query without the tenant filter.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    public static IQueryable<TEntity> IgnoreTenantFilter<TEntity>(this IQueryable<TEntity> query) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.IgnoreQueryFilters([TenantQueryFilter.Name]);
    }
}
