using FS.EntityFramework.Library.Common;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace FS.EntityFramework.Library.ValueGeneration;

/// <summary>
/// Adds <see cref="OptimisticConcurrencyConvention"/> to the model building conventions of contexts configured with
/// <see cref="OptimisticConcurrencyOptionsExtension"/> (<c>WithOptimisticConcurrency()</c>).
/// </summary>
/// <param name="options">The context options.</param>
internal sealed class OptimisticConcurrencyConventionSetPlugin(IDbContextOptions options) : IConventionSetPlugin
{
    /// <inheritdoc />
    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        if (options.FindExtension<OptimisticConcurrencyOptionsExtension>() != null)
            conventionSet.Add(new OptimisticConcurrencyConvention());

        return conventionSet;
    }
}

/// <summary>
/// Model finalizing convention: marks the mapped <see cref="IAggregateRoot.Version"/> property of every aggregate root
/// entity type as a concurrency token.
/// </summary>
/// <remarks>
/// Set with convention priority, so explicit configuration (<c>IsConcurrencyToken(false)</c>, a data annotation) wins.
/// It only writes model metadata, so a compiled model built with the feature carries the token like any other model
/// configuration; at run time nothing depends on the convention having run.
/// </remarks>
internal sealed class OptimisticConcurrencyConvention : IModelFinalizingConvention
{
    /// <inheritdoc />
    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
        {
            if (entityType.BaseType != null || entityType.IsOwned() || !typeof(IAggregateRoot).IsAssignableFrom(entityType.ClrType))
                continue;

            var property = entityType.FindProperty(nameof(IAggregateRoot.Version));
            // Convention source: the builder ignores it when the token was configured explicitly or by annotation
            property?.Builder.IsConcurrencyToken(true);
        }
    }
}
