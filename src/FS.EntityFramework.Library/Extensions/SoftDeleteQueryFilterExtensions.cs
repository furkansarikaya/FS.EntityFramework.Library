using FS.EntityFramework.Library.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using FS.EntityFramework.Library.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Extension methods for configuring soft delete query filters
/// </summary>
public static class SoftDeleteQueryFilterExtensions
{
    private static readonly MethodInfo EfPropertyBoolMethod = ((Func<object, string, bool>)EF.Property<bool>).Method;
    private const string IsDeletedPropertyName = nameof(ISoftDelete.IsDeleted);

    /// <summary>
    /// Applies the named global query filter <see cref="SoftDeleteQueryFilter.Name"/>
    /// (<c>WHERE IsDeleted = false</c>) to every entity type hierarchy that implements <see cref="ISoftDelete"/>.
    /// </summary>
    /// <param name="modelBuilder">Model builder</param>
    /// <remarks>
    /// <para>
    /// EF Core allows query filters only on the root entity type of a hierarchy; a filter on the root also applies
    /// to every derived type. The filter is therefore added to root entity types only, and derived
    /// <see cref="ISoftDelete"/> types are covered through their root. Owned entity types are skipped.
    /// </para>
    /// <para>
    /// The filter is named, so the application's own <b>named</b> filters on the same entity type are kept.
    /// EF Core does not allow an anonymous filter together with named filters on one entity type: name your
    /// own filters (<c>HasQueryFilter("Tenant", e =&gt; ...)</c>).
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// An <see cref="ISoftDelete"/> entity type already has an anonymous query filter, or an <see cref="ISoftDelete"/>
    /// entity type derives from a root entity type that does not implement <see cref="ISoftDelete"/> (EF Core
    /// cannot filter a derived type on its own).
    /// </exception>
    public static void ApplySoftDeleteQueryFilters(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
        {
            if (!typeof(ISoftDelete).IsAssignableFrom(entityType.ClrType) || entityType.IsOwned())
                continue;

            var rootType = entityType.GetRootType();
            if (!ReferenceEquals(rootType, entityType))
            {
                // Covered by the filter on the root, which must itself be soft-deletable
                if (!typeof(ISoftDelete).IsAssignableFrom(rootType.ClrType))
                {
                    throw new InvalidOperationException(
                        $"Entity type '{entityType.DisplayName()}' implements {nameof(ISoftDelete)}, but its root entity type " +
                        $"'{rootType.DisplayName()}' does not. EF Core can only apply query filters to the root type of a " +
                        $"hierarchy, so soft-deleted '{entityType.DisplayName()}' rows could not be hidden. " +
                        $"Implement {nameof(ISoftDelete)} on '{rootType.DisplayName()}'.");
                }

                continue;
            }

            if (entityType.FindProperty(IsDeletedPropertyName) == null)
                continue;

            if (entityType.GetDeclaredQueryFilters().Any(filter => filter.IsAnonymous))
            {
                throw new InvalidOperationException(
                    $"Entity type '{entityType.DisplayName()}' already has an anonymous query filter. EF Core cannot combine " +
                    $"an anonymous filter with the named soft delete filter '{SoftDeleteQueryFilter.Name}'. Give your filter a " +
                    "name, for example HasQueryFilter(\"Tenant\", e => ...).");
            }

            entityType.SetQueryFilter(SoftDeleteQueryFilter.Name, BuildNotDeletedFilter(entityType.ClrType));
        }
    }

    /// <summary>
    /// Builds <c>e =&gt; !EF.Property&lt;bool&gt;(e, "IsDeleted")</c> for the given CLR type.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The lambda delegate type is Func<TEntity, bool> over an EF Core mapped entity type, which is a reference type; its instantiation shares canonical code.")]
    private static LambdaExpression BuildNotDeletedFilter(Type clrType)
    {
        var parameter = Expression.Parameter(clrType, "e");
        var isDeleted = Expression.Call(
            EfPropertyBoolMethod,
            parameter,
            Expression.Constant(IsDeletedPropertyName));

        return Expression.Lambda(Expression.Not(isDeleted), parameter);
    }

    /// <summary>
    /// Includes soft-deleted entities in the query by ignoring only the <see cref="SoftDeleteQueryFilter.Name"/>
    /// filter. Every other named query filter (for example a tenant filter) stays active.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="query">The query.</param>
    /// <returns>The query including soft-deleted entities.</returns>
    public static IQueryable<TEntity> IncludeDeleted<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity>(this IQueryable<TEntity> query)
        where TEntity : class
    {
        return query.IgnoreQueryFilters([SoftDeleteQueryFilter.Name]);
    }

    /// <summary>
    /// Returns only soft-deleted entities. Ignores only the <see cref="SoftDeleteQueryFilter.Name"/> filter;
    /// every other named query filter (for example a tenant filter) stays active.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="query">The query.</param>
    /// <returns>The query restricted to soft-deleted entities.</returns>
    public static IQueryable<TEntity> OnlyDeleted<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] TEntity>(this IQueryable<TEntity> query)
        where TEntity : class
    {
        return query.IgnoreQueryFilters([SoftDeleteQueryFilter.Name])
            .Where(e => EF.Property<bool>(e, IsDeletedPropertyName));
    }
}
