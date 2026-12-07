using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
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
    /// <param name="forSort">Check <see cref="FilterOptions.SortableProperties"/> instead of <see cref="FilterOptions.FilterableProperties"/>.</param>
    /// <param name="enforceAllowList">Apply the filter/sort allow-list (false for search, which has its own list).</param>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    internal static MemberExpression? Resolve(Expression instance, string? path, FilterOptions options, IModel? model,
        IReadOnlySet<string>? projectionMembers = null, bool forSort = false, bool enforceAllowList = true)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength)
            return null;

        var allowList = enforceAllowList ? forSort ? options.SortableProperties : options.FilterableProperties : null;
        if (allowList != null && !allowList.Contains(path, StringComparer.OrdinalIgnoreCase))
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
                var mappedProperty = mapped.FindProperty(property.Name);
                if (IsExcluded(mapped, property.Name))
                    return null;

                if (i < segments.Count - 1)
                {
                    mapped = FindReferenceTarget(mapped, property);
                    if (mapped == null)
                        return null;
                }
                else if (mappedProperty is not { PropertyInfo: not null })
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

    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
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
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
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
                IEnumerable<string>? assigned = selector.Body switch
                {
                    MemberInitExpression init => init.Bindings.OfType<MemberAssignment>().Select(b => b.Member.Name)
                        .Concat(init.NewExpression.Members?.Select(m => m.Name) ?? []),
                    NewExpression created => created.Members?.Select(m => m.Name) ?? [],
                    _ => null
                };
                return assigned == null ? Unrecognised() : assigned.ToHashSet(StringComparer.Ordinal);
            }

            // Operators that keep the element type, from any class (Where, OrderBy, Skip, AsNoTracking, TagWith, ...)
            if (QueryElementType(call.Arguments[0].Type) != elementType || QueryElementType(call.Type) != elementType)
                break;
            current = call.Arguments[0];
        }

        return Unrecognised();
    }

    private static bool IsExcluded(ITypeBase type, string propertyName) =>
        Equals(type.FindProperty(propertyName)?.FindAnnotation(FilterModelBuilderExtensions.FilterableAnnotation)?.Value, false);

    private static readonly ConditionalWeakTable<IModel, List<(Type Type, string Name)>> ExcludedMembersByModel = new();

    private static List<(Type Type, string Name)> ExcludedMembers(IModel model) =>
        ExcludedMembersByModel.GetValue(model, CollectExcludedMembers);

    private static List<(Type Type, string Name)> CollectExcludedMembers(IModel model)
    {
        var result = new List<(Type, string)>();
        void Collect(ITypeBase type)
        {
            foreach (var property in type.GetDeclaredProperties())
            {
                if (Equals(property.FindAnnotation(FilterModelBuilderExtensions.FilterableAnnotation)?.Value, false))
                    result.Add((type.ClrType, property.Name));
            }

            foreach (var complex in type.GetDeclaredComplexProperties())
                Collect(complex.ComplexType);
        }

        foreach (var entityType in model.GetEntityTypes())
            Collect(entityType);
        return result;
    }

    /// <summary>
    /// Whether the query cannot be filtered, sorted or searched with <see cref="FilterModel"/> input. Rule: a query whose
    /// tree contains a projection or combination (<c>Select</c>, <c>SelectMany</c>, <c>Join</c>, <c>GroupJoin</c>,
    /// <c>GroupBy</c>, a set operator) anywhere AND touches a property excluded from filtering anywhere (any member
    /// access, <c>EF.Property</c> with an excluded name, or with a name that is not a constant) is closed: the source of
    /// its fields can no longer be traced, so nothing is allowed (fail-closed). Queries without a projection, and
    /// queries without a model, use the model-based resolution.
    /// </summary>
    internal static bool IsClosed(IQueryable query, IModel? model)
    {
        var finder = new RawSqlFinder();
        finder.Visit(query.Expression);

        // A raw SQL SqlQuery root carries no model, so nothing is known about its exclusions: it fails closed when any
        // property was excluded from filtering anywhere in the process (ExclusionTracker), otherwise it is filterable.
        if (model == null && finder.SqlQueryRoot != null)
            return ExclusionTracker.Seen;

        if (model == null)
            return false;
        var excluded = ExcludedMembers(model);
        if (excluded.Count == 0)
            return false;
        if (finder.RawSql)
            return true;

        var scanner = new QueryScanner(excluded);
        scanner.Visit(query.Expression);
        return scanner.HasProjection && scanner.TouchesExcluded;
    }

    private static readonly HashSet<string> RawSqlOperators =
        ["FromSql", "FromSqlRaw", "FromSqlInterpolated", "FromSqlOnQueryable", "SqlQuery", "SqlQueryRaw"];

    private static bool IsRawSqlRoot(Expression node) =>
        node.NodeType == ExpressionType.Extension && node.GetType() is { Name: "FromSqlQueryRootExpression" or "SqlQueryRootExpression" } type &&
        IsEfCoreSigned(type.Assembly);

    /// <summary>Finds raw SQL roots and operators (by name, in EF Core signed assemblies; no reference to a provider package).</summary>
    private sealed class RawSqlFinder : ExpressionVisitor
    {
        public bool RawSql { get; private set; }
        public Expression? SqlQueryRoot { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (node != null && IsRawSqlRoot(node))
            {
                RawSql = true;
                if (node.GetType().Name == "SqlQueryRootExpression")
                    SqlQueryRoot = node;
            }

            return base.Visit(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (RawSqlOperators.Contains(node.Method.Name) && node.Method.DeclaringType is { } type && IsEfCoreSigned(type.Assembly))
                RawSql = true;
            return base.VisitMethodCall(node);
        }
    }

    /// <summary>Whether the model has any property excluded from filtering.</summary>
    internal static bool HasExclusions(IModel? model) => model != null && ExcludedMembers(model).Count > 0;

    /// <summary>Whether <paramref name="name"/> of the mapped type <paramref name="type"/> is excluded from filtering.</summary>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    internal static bool IsExcludedProperty(IModel? model, Type type, string name) =>
        model?.FindEntityType(type) is { } entityType && IsExcluded(entityType, name);

    private static readonly HashSet<string> ProjectionOperators =
    [
        nameof(Queryable.Select), nameof(Queryable.SelectMany), nameof(Queryable.Join), nameof(Queryable.GroupJoin),
        nameof(Queryable.GroupBy), nameof(Queryable.Concat), nameof(Queryable.Union), nameof(Queryable.Intersect),
        nameof(Queryable.Except), nameof(Queryable.Zip), "LeftJoin", "RightJoin"
    ];

    /// <summary>
    /// Whether <paramref name="method"/> is an operator of the query itself (not user code): LINQ, <c>EF</c>, EF Core's own
    /// extensions and the operators of Microsoft-signed EF Core provider assemblies (<c>AsSplitQuery</c>, ...). Decided by
    /// type identity and the assembly's public key token, never by a name a user assembly can choose.
    /// </summary>
    internal static bool IsQueryOperator(MethodInfo method)
    {
        var declaring = method.DeclaringType;
        if (declaring == null)
            return false;
        if (declaring == typeof(Queryable) || declaring == typeof(Enumerable) || declaring == typeof(EF) ||
            declaring == typeof(EntityFrameworkQueryableExtensions) || declaring.Assembly == typeof(DbContext).Assembly)
            return true;

        return IsEfCoreSigned(declaring.Assembly);
    }

    /// <summary>Whether <paramref name="assembly"/> is signed with the same key as EF Core (by token, never by name).</summary>
    private static bool IsEfCoreSigned(Assembly assembly)
    {
        var token = assembly.GetName().GetPublicKeyToken();
        var efToken = typeof(DbContext).Assembly.GetName().GetPublicKeyToken();
        return token is { Length: > 0 } && efToken is { Length: > 0 } && token.AsSpan().SequenceEqual(efToken);
    }

    private sealed class QueryScanner(List<(Type Type, string Name)> excluded) : ExpressionVisitor
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);

        public bool HasProjection { get; private set; }
        public bool TouchesExcluded { get; private set; }

        private bool Matches(Type owner, Type? declaring, string name)
        {
            foreach (var (type, excludedName) in excluded)
            {
                if (excludedName == name &&
                    (type.IsAssignableFrom(owner) ||
                     declaring != null && (type.IsAssignableFrom(declaring) || declaring.IsAssignableFrom(type))))
                    return true;
            }

            return false;
        }

        private void VisitQueryable(object? value)
        {
            if (value is IQueryable queryable && _seen.Add(queryable))
                Visit(queryable.Expression);
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Only the interfaces of types of query constants inside an already built expression tree are inspected to find nested queries; those types are alive because their instances are.")]
        public override Expression? Visit(Expression? node)
        {
            if (node != null && MustExamine(node))
                Examine(node);
            return base.Visit(node);
        }

        private static bool IsQueryLike(Type type) =>
            typeof(IQueryable).IsAssignableFrom(type) ||
            type != typeof(string) && type != typeof(byte[]) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type);

        /// <summary>
        /// Whether <paramref name="type"/> is a collection whose elements are queries or enumerables (<c>IQueryable&lt;T&gt;[]</c>,
        /// <c>List&lt;IEnumerable&lt;T&gt;&gt;</c>): it may carry queries that cannot be told from its static type.
        /// </summary>
        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Only the interfaces of types of query constants inside an already built expression tree are inspected to find nested queries; those types are alive because their instances are.")]
        private static bool HoldsQueries(Type type)
        {
            if (typeof(IQueryable).IsAssignableFrom(type))
                return false; // a query itself, scanned through its expression
            var element = type.IsArray
                ? type.GetElementType()
                : type.GetInterfaces().Append(type)
                    .FirstOrDefault(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GenericTypeArguments[0];
            return element != null && IsQueryLike(element);
        }

        /// <summary>
        /// Default is fail-closed: every node of a query-like type is examined unless it is a lambda parameter, a member chain
        /// of one, a known query operator, or part of the tree's own construction (its children are visited anyway).
        /// </summary>
        private static bool MustExamine(Expression node)
        {
            if (!IsQueryLike(node.Type))
                return false;

            return node switch
            {
                ParameterExpression => false,
                // the tree's own structure: the query root, and constructions whose children are visited on their own
                { NodeType: ExpressionType.Extension or ExpressionType.NewArrayInit or ExpressionType.NewArrayBounds
                    or ExpressionType.New or ExpressionType.ListInit or ExpressionType.MemberInit or ExpressionType.Quote } => false,
                MethodCallExpression call when FilterPathResolver.IsQueryOperator(call.Method) => false,
                _ => true
            };
        }

        /// <summary>
        /// A query held by a closure, a field or property chain or a constant is part of the executed query: its expression
        /// is scanned too. Only constants and field/property chains are evaluated (by reflection, never user methods or
        /// compiled code). Anything else that may produce a query (an array index, a user method, an invocation, a
        /// conditional, a coalesce, ...) is not evaluated: it fails closed.
        /// </summary>
        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Only the interfaces of types of query constants inside an already built expression tree are inspected to find nested queries; those types are alive because their instances are.")]
        private void Examine(Expression node)
        {
            if (IsParameterChain(node))
                return; // a member of an entity or DTO row

            if (HoldsQueries(node.Type) || !TryEvaluateChain(node, out var value))
            {
                TouchesExcluded = true;
                return;
            }

            VisitQueryable(value);
        }

        private static bool IsParameterChain(Expression node) => node switch
        {
            ParameterExpression => true,
            MemberExpression { Expression: { } inner } => IsParameterChain(inner),
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs, Operand: var operand } => IsParameterChain(operand),
            _ => false
        };

        private static bool TryEvaluateChain(Expression node, out object? value)
        {
            value = null;
            try
            {
                switch (node)
                {
                    case ConstantExpression constant:
                        value = constant.Value;
                        return true;
                    case MemberExpression { Member: FieldInfo field } member:
                        return TryEvaluateOwner(member, out var fieldOwner) && Read(() => field.GetValue(fieldOwner), out value);
                    case MemberExpression { Member: PropertyInfo { GetMethod: not null } property } member:
                        return TryEvaluateOwner(member, out var propertyOwner) && Read(() => property.GetValue(propertyOwner), out value);
                    case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } unary:
                        return TryEvaluateChain(unary.Operand, out value);
                    default:
                        return false;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryEvaluateOwner(MemberExpression member, out object? owner)
        {
            owner = null;
            if (member.Expression == null)
                return true; // static member
            return TryEvaluateChain(member.Expression, out owner) && owner != null;
        }

        private static bool Read(Func<object?> read, out object? value)
        {
            value = read();
            return true;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression != null && node.Member is PropertyInfo or FieldInfo &&
                Matches(node.Expression.Type, node.Member.DeclaringType, node.Member.Name))
                TouchesExcluded = true;

            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(Queryable) && ProjectionOperators.Contains(node.Method.Name))
                HasProjection = true;

            // EF.Property<T>(entity, name) reads a mapped or shadow property by name: a name that is not a constant
            // could be any property, so it counts as touching an excluded one
            if (node.Method.DeclaringType == typeof(EF) && node.Method.Name == nameof(EF.Property) && node.Arguments.Count == 2)
            {
                if (node.Arguments[1] is ConstantExpression { Value: string name })
                {
                    var entity = node.Arguments[0];
                    while (entity is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } unary)
                        entity = unary.Operand;
                    if (Matches(entity.Type, entity.Type, name))
                        TouchesExcluded = true;
                }
                else
                {
                    TouchesExcluded = true;
                }
            }

            return base.VisitMethodCall(node);
        }
    }

    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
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

    private static ITypeBase? FindReferenceTarget(ITypeBase type, PropertyInfo property) => FindReferenceTarget(type, property.Name);

    private static ITypeBase? FindReferenceTarget(ITypeBase type, string name)
    {
        if (type is IEntityType entityType &&
            entityType.FindNavigation(name) is { IsCollection: false, PropertyInfo: not null } navigation)
            return navigation.TargetEntityType;

        if (type.FindComplexProperty(name) is { IsCollection: false, PropertyInfo: not null } complex)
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
