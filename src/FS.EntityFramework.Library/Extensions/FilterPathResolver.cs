using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;
using FS.EntityFramework.Library.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Resolves the field names of <see cref="FilterModel"/> filters and sorts to property access expressions under a
/// <see cref="FilterOptions"/> policy. Returns <see langword="null"/> for every rejected or unknown field; it never throws.
/// </summary>
internal static partial class FilterPathResolver
{
    private const int MaxPathLength = 256;

    /// <summary>
    /// A field is one or more identifier segments separated by dots. The regex both validates and tokenizes: the
    /// segments are read from the <c>segment</c> captures, so nothing that is not a plain identifier can reach the
    /// property lookup.
    /// </summary>
    [GeneratedRegex(@"^(?<segment>[\p{L}_][\p{L}\p{Nd}_]*)(?:\.(?<segment>[\p{L}_][\p{L}\p{Nd}_]*))*$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldPathRegex();

    internal static MemberExpression? Resolve(Expression instance, string? path, FilterOptions options, IModel? model)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength)
            return null;

        var match = FieldPathRegex().Match(path);
        if (!match.Success)
            return null;

        var segments = match.Groups["segment"].Captures;
        if (segments.Count == 0)
            return null;

        ITypeBase? mapped = model?.FindEntityType(instance.Type);
        if (segments.Count > 1 && (!options.AllowNestedPaths || segments.Count - 1 > options.MaxNavigationDepth || mapped == null))
            return null;

        Expression current = instance;
        for (var i = 0; i < segments.Count; i++)
        {
            var property = FindClrProperty(current.Type, segments[i].Value);
            if (property == null)
                return null;

            // An EF Core query over a type that is not mapped (a DTO projection): only members a projection assigns
            // (a public setter in an object initializer, or an anonymous type's members) translate; a computed getter or
            // a [NotMapped] member would make EF Core throw with type names
            if (model != null && mapped == null && !IsProjectionMember(property))
                return null;

            if (mapped != null)
            {
                if (i < segments.Count - 1)
                {
                    mapped = FindReferenceTarget(mapped, property);
                    if (mapped == null)
                        return null;
                }
                else if (mapped.FindProperty(property.Name) is not { PropertyInfo: not null })
                {
                    return null; // the last segment must be a mapped scalar property with a CLR property
                }
            }

            current = Expression.Property(current, property);
        }

        return (MemberExpression)current;
    }

    /// <summary>The EF Core model of an EF Core query (from its query root), or <see langword="null"/>.</summary>
    internal static IModel? FindModel(IQueryable query)
    {
        var finder = new QueryRootFinder();
        finder.Visit(query.Expression);
        return finder.Model;
    }

    private static PropertyInfo? FindClrProperty(Type type, string name)
    {
        PropertyInfo? property;
        try
        {
            property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        }
        catch (AmbiguousMatchException)
        {
            return null; // names differing only by case, or a hidden property: refuse to guess
        }

        return property is { CanRead: true } && property.GetIndexParameters().Length == 0 ? property : null;
    }

    private static bool IsProjectionMember(PropertyInfo property) =>
        property.GetCustomAttribute<System.ComponentModel.DataAnnotations.Schema.NotMappedAttribute>() == null &&
        (property.SetMethod is { IsPublic: true } || IsAnonymousType(property.DeclaringType!));

    private static bool IsAnonymousType(Type type) =>
        type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false) &&
        type.Name.Contains("AnonymousType", StringComparison.Ordinal);

    private static ITypeBase? FindReferenceTarget(ITypeBase type, PropertyInfo property)
    {
        if (type is IEntityType entityType &&
            entityType.FindNavigation(property.Name) is { IsCollection: false, PropertyInfo: not null } navigation)
            return navigation.TargetEntityType;

        if (type.FindComplexProperty(property.Name) is { IsCollection: false, PropertyInfo: not null } complex)
            return complex.ComplexType;

        return null; // collection navigations, unmapped and shadow members
    }

    private sealed class QueryRootFinder : ExpressionVisitor
    {
        public IModel? Model { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (Model != null)
                return node;
            if (node is EntityQueryRootExpression root)
            {
                Model = root.EntityType.Model;
                return node;
            }

            return base.Visit(node);
        }
    }
}
