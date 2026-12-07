using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.Infrastructure;

/// <summary>
/// Options extension of <c>WithMultiTenancy()</c>: registers <see cref="MultiTenancyConventionSetPlugin"/>, so every
/// context whose options come from the container gets the tenant filter and the tenant concurrency token, whatever its
/// type and constructor. Stateless; contexts with it share one internal service provider (and a model per context type).
/// </summary>
internal sealed class MultiTenancyOptionsExtension : IDbContextOptionsExtension
{
    public static readonly MultiTenancyOptionsExtension Instance = new();

    private DbContextOptionsExtensionInfo? _info;

    /// <inheritdoc />
    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public void ApplyServices(IServiceCollection services) =>
        new EntityFrameworkServicesBuilder(services).TryAdd<IConventionSetPlugin, MultiTenancyConventionSetPlugin>();

    /// <inheritdoc />
    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "FSMultiTenancy ";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["FS:MultiTenancy"] = "1";
    }
}

/// <summary>Adds <see cref="MultiTenancyConvention"/> for the context whose model is being built.</summary>
internal sealed class MultiTenancyConventionSetPlugin(
    IDbContextOptions options, ICurrentDbContext currentContext, IDatabaseProvider provider, ILoggerFactory loggerFactory)
    : IConventionSetPlugin
{
    /// <inheritdoc />
    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        if (options.FindExtension<MultiTenancyOptionsExtension>() != null)
        {
            var tenantOptions = options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<TenantOptions>();
            conventionSet.Add(new MultiTenancyConvention(currentContext.Context, provider.Name, tenantOptions,
                loggerFactory.CreateLogger(TenantCollationWarning.Category)));
        }

        return conventionSet;
    }
}

/// <summary>
/// Warns when tenant identifiers are compared case-insensitively on SQL Server: its default collation ignores case (and
/// trailing blanks), so the query filter matches another tenant's rows for a case-variant identifier, and the tenant
/// concurrency token lets a disconnected write through. Logged when the provider is SQL Server (by name: the library
/// references no provider), <see cref="TenantOptions.NormalizeTenantId"/> is not set, and a tenant root's
/// <see cref="ITenantEntity.TenantId"/> has no explicit column collation.
/// </summary>
internal static class TenantCollationWarning
{
    internal const string Category = "FS.EntityFramework.Library.MultiTenancy";

    /// <summary>EF Core's relational collation annotation name (the library does not reference Relational).</summary>
    internal const string CollationAnnotation = "Relational:Collation";

    internal static void Check(IReadOnlyModel model, string? providerName, TenantOptions? options, ILogger logger)
    {
        if (providerName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) != true || options?.NormalizeTenantId != null)
            return;

        var types = TenantQueryFilterExtensions.TenantRoots(model)
            .Where(e => e.FindProperty(nameof(ITenantEntity.TenantId))?.FindAnnotation(CollationAnnotation)?.Value == null)
            .Select(e => e.DisplayName())
            .ToList();
        if (types.Count == 0)
            return;

        logger.LogWarning(
            "WithMultiTenancy() on SQL Server without TenantOptions.NormalizeTenantId: the TenantId column of {EntityTypes} " +
            "uses the database collation, which by default ignores case and trailing blanks. A case-variant tenant " +
            "identifier then reads another tenant's rows and writes them through a disconnected Update()/Remove(). Set " +
            "NormalizeTenantId (for example id => id.ToLowerInvariant()) or give TenantId a binary collation " +
            "(UseCollation(\"Latin1_General_100_BIN2\")).",
            string.Join(", ", types));
    }
}

/// <summary>
/// Model finalizing convention of <c>WithMultiTenancy()</c>, for every <see cref="ITenantEntity"/> root type:
/// <list type="bullet">
/// <item>adds the named filter <see cref="TenantQueryFilter.Name"/> unless the model declares it already
/// (<c>ApplyTenantQueryFilters</c>), so a context that never calls it does not return every tenant's rows; an
/// application filter with that name throws;</item>
/// <item>marks <see cref="ITenantEntity.TenantId"/> as a concurrency token (convention source: explicit configuration
/// wins), so every UPDATE and DELETE carries <c>WHERE TenantId = @original</c>. A disconnected
/// <c>Update()</c>/<c>Remove()</c> that claims another tenant's row for the current tenant then affects no row and
/// fails with a concurrency exception instead of overwriting or deleting it.</item>
/// </list>
/// Then it logs <see cref="TenantCollationWarning"/> when it applies (once per model: the model is built once).
/// </summary>
/// <param name="context">The context whose model is being built; EF Core replaces it in the filter with the executing one.</param>
/// <param name="providerName">The database provider (<c>IDatabaseProvider.Name</c>), for <see cref="TenantCollationWarning"/>.</param>
/// <param name="options">The container's <see cref="TenantOptions"/>, when known.</param>
/// <param name="logger">Receives the <see cref="TenantCollationWarning"/>.</param>
internal sealed class MultiTenancyConvention(DbContext context, string? providerName, TenantOptions? options, ILogger logger)
    : IModelFinalizingConvention
{
    /// <inheritdoc />
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> conventionContext)
    {
        foreach (IConventionEntityType entityType in TenantQueryFilterExtensions.TenantRoots(modelBuilder.Metadata))
        {
            if (!TenantQueryFilterExtensions.HasLibraryFilter(entityType))
            {
                entityType.SetQueryFilter(TenantQueryFilter.Name, TenantQueryFilterExtensions.CreateFilter(entityType.ClrType, context));
                entityType.SetAnnotation(TenantQueryFilterExtensions.FilterMarker, true);
            }

            entityType.FindProperty(nameof(ITenantEntity.TenantId))?.Builder.IsConcurrencyToken(true);
        }

        TenantCollationWarning.Check(modelBuilder.Metadata, providerName, options, logger);
    }
}

/// <summary>
/// Fails closed when a model used with <c>WithMultiTenancy()</c> lacks the tenant filter on a tenant root (for example
/// a model supplied with <c>UseModel()</c> that was built without multi-tenancy). Checked once per model, before its
/// first query compilation and save.
/// </summary>
internal static class TenantModelValidation
{
    private static readonly ConditionalWeakTable<IModel, object> Validated = new();
    private static readonly object Done = new();

    internal static void Validate(IModel model)
    {
        if (Validated.TryGetValue(model, out _))
            return;

        foreach (var entityType in TenantQueryFilterExtensions.TenantRoots(model))
        {
            if (!TenantQueryFilterExtensions.HasLibraryFilter(entityType))
                throw new InvalidOperationException(
                    $"Entity type '{entityType.DisplayName()}' implements {nameof(ITenantEntity)}, but the model has no " +
                    $"'{TenantQueryFilter.Name}' query filter on it, so its rows would not be isolated by tenant. The model " +
                    "was probably not built with WithMultiTenancy() (for example a model passed to UseModel()); use the runtime " +
                    "model of a context configured through AddFSEntityFramework<TContext>().WithMultiTenancy(...).Build().");
        }

        Validated.AddOrUpdate(model, Done);
    }
}

/// <summary>
/// Runs <see cref="TenantModelValidation"/> when a query is compiled (once per query shape) and rejects set-based updates
/// (<c>ExecuteUpdate</c>) that write <see cref="ITenantEntity.TenantId"/>, because those updates bypass the save-time
/// <c>TenantWriteGuard</c>. The rule depends on neither <c>BypassTenantChecks()</c> nor any <see cref="TenantOptions"/>
/// value: EF Core caches a compiled query by its shape, in a cache shared by every container of the process, so a
/// decision taken at compile time cannot depend on per-call or per-container state.
/// </summary>
internal sealed class TenantModelValidationInterceptor : IQueryExpressionInterceptor
{
    public static readonly TenantModelValidationInterceptor Instance = new();

    /// <inheritdoc />
    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        if (eventData.Context == null)
            return queryExpression;

        TenantModelValidation.Validate(eventData.Context.Model);
        if (TenantUpdateDetector.WritesTenantId(queryExpression))
            throw new InvalidOperationException(
                "Set-based updates cannot change TenantId; update tracked entities inside BypassTenantChecks() " +
                "(or set TenantOptions.BlockCrossTenantWrites to false) to move rows to another tenant.");
        return queryExpression;
    }
}

/// <summary>Finds <c>ExecuteUpdate</c> setters that target <see cref="ITenantEntity.TenantId"/> in a query expression.</summary>
internal sealed class TenantUpdateDetector : ExpressionVisitor
{
    private bool _found;

    public static bool WritesTenantId(Expression expression)
    {
        var detector = new TenantUpdateDetector();
        detector.Visit(expression);
        return detector._found;
    }

    /// <inheritdoc />
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Method.Name == "ExecuteUpdate" && node.Arguments.Count >= 2)
            Inspect(node.Arguments[1]);
        return base.VisitMethodCall(node);
    }

    private void Inspect(Expression setters)
    {
        // Setters are (selector, value) pairs, either as Tuple items or as SetProperty calls: only the selector counts
        new SelectorVisitor(this).Visit(setters);
    }

    private sealed class SelectorVisitor(TenantUpdateDetector owner) : ExpressionVisitor
    {
        protected override Expression VisitNew(NewExpression node)
        {
            if (node.Type.IsGenericType && node.Type.GetGenericTypeDefinition() == typeof(Tuple<,>))
            {
                Check(node.Arguments[0]);
                return node; // the value expression may read TenantId freely
            }

            return base.VisitNew(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == "SetProperty" && node.Arguments.Count > 0)
            {
                Check(node.Arguments[0]);
                return Visit(node.Object) ?? node; // the chained builder, not the arguments
            }

            return base.VisitMethodCall(node);
        }

        private void Check(Expression selector)
        {
            while (selector is UnaryExpression { NodeType: ExpressionType.Quote } quote)
                selector = quote.Operand;
            if (selector is not LambdaExpression { Parameters.Count: 1 } lambda
                || !typeof(ITenantEntity).IsAssignableFrom(lambda.Parameters[0].Type))
                return;

            var body = lambda.Body;
            while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
                body = convert.Operand;
            if (body is MemberExpression { Member.Name: nameof(ITenantEntity.TenantId) }
                || body is MethodCallExpression { Method.Name: "Property", Arguments: [_, ConstantExpression { Value: nameof(ITenantEntity.TenantId) }] })
                owner._found = true;
        }
    }
}
