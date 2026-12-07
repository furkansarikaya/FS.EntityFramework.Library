using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.Diagnostics;
using FS.EntityFramework.Library.Infrastructure;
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
/// default value, so keys assigned by the application are kept.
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
            services.Get<FSEntityFrameworkMetrics>()?.RecordIdGeneration(keyType.Name);
            return generated;
        }

        // No generator registered in the context's services, or no services at all (a context created with new from
        // options built without the container): behave as EF Core would without this generator. Guid keys get a
        // random Guid; other key types keep their default value and must be set by the application.
        if (keyType == typeof(Guid))
            return Guid.NewGuid();

        return keyType.IsValueType ? Activator.CreateInstance(keyType) : null;
    }
}
