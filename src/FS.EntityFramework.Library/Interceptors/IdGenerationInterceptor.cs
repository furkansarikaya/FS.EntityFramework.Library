using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.ValueGeneration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Interceptor that automatically generates IDs for new entities using registered generators.
/// Generates IDs before saving added entities.
/// </summary>
public class IdGenerationInterceptor : SaveChangesInterceptor
{
    private readonly IIdGeneratorFactory _idGeneratorFactory;
    private readonly FSEntityFrameworkMetrics? _metrics;

    /// <summary>
    /// Per entity type of a model: its <c>BaseEntity&lt;TKey&gt;</c> key type and mapped <c>Id</c> property, or
    /// <see langword="null"/>. Keyed by the model's entity type, so models (and their CLR types) stay collectable.
    /// </summary>
    private static readonly ConditionalWeakTable<IEntityType, IdMetadata> IdMetadataCache = new();

    /// <summary>The key type and <c>Id</c> property of one entity type; <see cref="IdProperty"/> is null when none.</summary>
    private sealed record IdMetadata(Type? KeyType, IProperty? IdProperty);

    /// <summary>
    /// Initializes the interceptor with the ID generator factory
    /// </summary>
    /// <param name="idGeneratorFactory">Factory for resolving ID generators by type</param>
    /// <param name="metrics">Optional metrics instance</param>
    public IdGenerationInterceptor(IIdGeneratorFactory idGeneratorFactory, FSEntityFrameworkMetrics? metrics = null)
    {
        _idGeneratorFactory = idGeneratorFactory;
        _metrics = metrics;
    }

    /// <summary>
    /// Synchronous save changes interception
    /// </summary>
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        GenerateIds(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    /// <summary>
    /// Asynchronous save changes interception
    /// </summary>
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, 
        InterceptionResult<int> result, 
        CancellationToken cancellationToken = default)
    {
        GenerateIds(eventData.Context);
        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// Generates IDs for added entities that have no key value.
    /// </summary>
    /// <param name="context">The DbContext being saved</param>
    private void GenerateIds(DbContext? context)
    {
        if (context == null) return;

        var addedEntries = context.ChangeTracker.Entries()
            .Where(e => e.State == EntityState.Added)
            .ToList();

        foreach (var entry in addedEntries)
        {
            var metadata = IdMetadataCache.GetValue(entry.Metadata, static entityType =>
                GetBaseEntityType(entityType.ClrType)?.GetGenericArguments()[0] is { } key
                    ? new IdMetadata(key, entityType.FindProperty(nameof(BaseEntity<int>.Id)))
                    : new IdMetadata(null, null));
            if (metadata is not { KeyType: { } keyType, IdProperty: { } idProperty })
                continue;

            var property = entry.Property(idProperty);
            if (!HasNoValue(property))
                continue;

            var generator = _idGeneratorFactory.GetGeneratorForType(keyType);
            if (generator == null) continue;

            var newId = generator.Generate();

            if (newId != null)
            {
                property.CurrentValue = newId;
                _metrics?.RecordIdGeneration(FSEntityFrameworkTracing.TypeName(keyType));
            }
        }
    }

    /// <summary>
    /// Whether the <c>Id</c> property still needs a value: <see langword="null"/>, an empty string or its sentinel
    /// (the CLR default unless configured). <see cref="EntityEntry.IsKeySet"/> is not used: it counts a default value
    /// of a key that is not store-generated (<c>ValueGeneratedNever</c>) as set. A temporary value is never replaced:
    /// it marks a store-generated key (identity, sequence; EF Core's temporary value generator), whose value comes from
    /// the database, the same rule as <see cref="IdGenerationConvention"/> (which never marks integer keys). The
    /// library's own value generator does not produce temporary values.
    /// </summary>
    private static bool HasNoValue(PropertyEntry property) =>
        !property.IsTemporary
        && (property.CurrentValue is null or ""
            || Equals(property.CurrentValue, property.Metadata.Sentinel));

    /// <summary>
    /// Finds the BaseEntity type in the inheritance hierarchy.
    /// This method walks up the inheritance chain to find our base entity.
    /// </summary>
    /// <param name="type">The entity type to examine</param>
    /// <returns>The BaseEntity type or null if not found</returns>
    internal static Type? GetBaseEntityType(Type type)
    {
        var current = type;
        while (current != null)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(BaseEntity<>))
            {
                return current;
            }
            current = current.BaseType;
        }
        return null;
    }

}
