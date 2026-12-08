using System.ComponentModel;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.ValueGeneration;

namespace FS.EntityFramework.Library.ValueGeneration;

/// <summary>
/// Value generator factory that the library configures (by convention) for <c>BaseEntity&lt;TKey&gt;.Id</c> keys whose
/// <c>TKey</c> has a registered <c>IIdGenerator&lt;TKey&gt;</c>. The generated key comes from that generator, resolved
/// from the DI scope of the context, when the entity is added.
/// </summary>
/// <remarks>
/// Infrastructure type: it is public only because EF Core compiled models (<c>dotnet ef dbcontext optimize</c>)
/// reference the factory type in generated code. Applications do not use it directly.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class IdGeneratorValueGeneratorFactory : ValueGeneratorFactory
{
    /// <summary>
    /// Creates the value generator for <paramref name="property"/>.
    /// </summary>
    /// <param name="property">The key property (its CLR type is the <c>TKey</c> of the generator to use).</param>
    /// <param name="typeBase">The entity type the generator is used for.</param>
    /// <returns>A generator that delegates to the registered <c>IIdGenerator&lt;TKey&gt;</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="property"/> is <see langword="null"/>.</exception>
    public override ValueGenerator Create(IProperty property, ITypeBase typeBase)
    {
        ArgumentNullException.ThrowIfNull(property);
        return new IdGeneratorValueGenerator(property.ClrType);
    }
}
