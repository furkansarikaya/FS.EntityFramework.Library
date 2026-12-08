using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.ValueGeneration;

/// <summary>
/// EF Core value generator for <c>BaseEntity&lt;TKey&gt;.Id</c> that delegates to the <see cref="IIdGenerator{TKey}"/>
/// registered in the application's service collection (for example the GUID v7 or ULID generator), so the key is
/// assigned when the entity is added (<c>Add()</c>), not only when it is saved.
/// </summary>
/// <remarks>
/// EF Core caches value generator instances across contexts and scopes, so this class holds no per-application
/// state: every call resolves <see cref="IIdGeneratorFactory"/> from the DI scope that resolved the context, or from
/// a short-lived scope of the context's application service provider for contexts created by
/// <c>IDbContextFactory&lt;TContext&gt;</c> (<see cref="DbContextServiceScopes.Acquire"/>). EF Core only calls a value generator when the key still has its CLR
/// default value, so keys assigned by the application are kept. When no generator can be resolved it throws
/// <see cref="InvalidOperationException"/> instead of inventing a key.
/// </remarks>
/// <param name="keyType">The CLR type of the key.</param>
internal sealed class IdGeneratorValueGenerator(Type keyType) : ValueGenerator
{
    /// <inheritdoc />
    public override bool GeneratesTemporaryValues => false;

    /// <inheritdoc />
    protected override object? NextValue(EntityEntry entry)
    {
        using var services = DbContextServiceScopes.Acquire(entry.Context);
        var generated = services.Get<IIdGeneratorFactory>()?.GetGeneratorForType(keyType)?.Generate();
        if (generated != null)
        {
            services.Get<FSEntityFrameworkMetrics>()?.RecordIdGeneration(FSEntityFrameworkTracing.TypeName(keyType));
            return generated;
        }

        // The model asks the library to generate this key, but no generator can be resolved for the context (it has no
        // application services, or the generator registration was removed). Before, a random v4 Guid or the default
        // value was used silently; that hides the misconfiguration and produces keys of the wrong kind.
        throw new InvalidOperationException(
            $"FS.EntityFramework.Library could not generate the '{entry.Metadata.DisplayName()}' key of type '{keyType.Name}': " +
            $"no IIdGenerator<{keyType.Name}> could be resolved from the services of the context. Register the generator " +
            "(WithGuidV7(), WithUlid() or WithIdGeneration().WithGenerator<...>()) in the container the context is " +
            "resolved from, and create the context from the container's options (AddDbContext, AddDbContextPool or " +
            "AddDbContextFactory), or assign the key before adding the entity.");
    }
}
