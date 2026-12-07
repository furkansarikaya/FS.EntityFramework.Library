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

    /// <param name="instance">The parameter or member the path starts from.</param>
    /// <param name="path">The field path.</param>
    /// <param name="options">The field-path policy.</param>
    /// <param name="model">The EF Core model of the query, or <see langword="null"/> (in-memory).</param>
    /// <param name="projectionMembers">
    /// For an EF Core query over a projection (an element type that is not mapped), the members its last <c>Select</c>
    /// assigns (<see cref="FindProjectionMembers"/>); <see langword="null"/> when unknown.
    /// </param>
    internal static MemberExpression? Resolve(Expression instance, string? path, FilterOptions options, IModel? model,
        IReadOnlySet<string>? projectionMembers = null)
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
            if (model != null && mapped == null &&
                (projectionMembers != null ? !projectionMembers.Contains(property.Name) || IsNotMapped(property) : !IsProjectionMember(property)))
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

    private static bool IsNotMapped(PropertyInfo property) =>
        property.GetCustomAttribute<System.ComponentModel.DataAnnotations.Schema.NotMappedAttribute>() != null;

    /// <summary>
    /// The members usable as fields when the element type of <paramref name="query"/> is a projection: those its last
    /// <c>Select</c> assigns (object initializer bindings, anonymous type members), found by stepping back through every
    /// operator that keeps the element type (<c>Where</c>, <c>OrderBy</c>, <c>AsNoTracking</c>, <c>TagWith</c>, ...,
    /// whatever class declares it). Members passed only to a constructor (<c>new Dto(a, b)</c>, positional records)
    /// are not included: EF Core cannot translate them back. When <paramref name="model"/> does not map the element
    /// type and no such <c>Select</c> is recognised (a conditional projection, another source), the set is empty:
    /// every field is unknown. <see langword="null"/> (the mapped or in-memory rules apply) otherwise.
    /// </summary>
    internal static IReadOnlySet<string>? FindProjectionMembers(IQueryable query, IModel? model)
    {
        var elementType = query.ElementType;
        IReadOnlySet<string>? Unrecognised() =>
            model != null && model.FindEntityType(elementType) == null ? new HashSet<string>() : null;

        var current = query.Expression;
        while (current is MethodCallExpression call && call.Arguments.Count > 0)
        {
            if (call.Method.DeclaringType == typeof(Queryable) && call.Method.Name == nameof(Queryable.Select) &&
                call.Arguments.Count == 2 && StripQuotes(call.Arguments[1]) is LambdaExpression { Parameters.Count: 1 } selector &&
                selector.ReturnType == elementType)
            {
                return selector.Body switch
                {
                    MemberInitExpression init => init.Bindings.OfType<MemberAssignment>().Select(b => b.Member.Name)
                        .Concat(init.NewExpression.Members?.Select(m => m.Name) ?? [])
                        .ToHashSet(StringComparer.Ordinal),
                    NewExpression created => (created.Members?.Select(m => m.Name) ?? []).ToHashSet(StringComparer.Ordinal),
                    _ => Unrecognised()
                };
            }

            // Operators that keep the element type, from any class (Where, OrderBy, Skip, AsNoTracking, TagWith, ...)
            if (QueryElementType(call.Arguments[0].Type) != elementType || QueryElementType(call.Type) != elementType)
                break;
            current = call.Arguments[0];
        }

        return Unrecognised();
    }

    private static Type? QueryElementType(Type type)
    {
        static bool IsQueryable(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IQueryable<>);
        return IsQueryable(type) ? type.GenericTypeArguments[0] : type.GetInterfaces().FirstOrDefault(IsQueryable)?.GenericTypeArguments[0];
    }

    private static Expression StripQuotes(Expression expression) =>
        expression is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : expression;

    private static bool IsProjectionMember(PropertyInfo property) =>
        !IsNotMapped(property) &&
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
