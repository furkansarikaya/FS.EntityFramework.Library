using System.Diagnostics.CodeAnalysis;

namespace FS.EntityFramework.Library.Infrastructure;

/// <summary>
/// The member requirements the library places on the type arguments it hands to EF Core, mirroring the annotations
/// EF Core declares on <c>DbContext.Set&lt;TEntity&gt;()</c> and <c>DbContext</c> registrations.
/// </summary>
internal static class TrimAnnotations
{
    /// <summary>Members EF Core needs on an entity type (see <c>DbContext.Set&lt;TEntity&gt;()</c>).</summary>
    internal const DynamicallyAccessedMemberTypes Entity =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors |
        DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields |
        DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties |
        DynamicallyAccessedMemberTypes.Interfaces;

    /// <summary>Members EF Core needs on a context type (see <c>IDbContextFactory&lt;TContext&gt;</c>).</summary>
    internal const DynamicallyAccessedMemberTypes Context =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors |
        DynamicallyAccessedMemberTypes.PublicProperties;

    /// <summary>Members the container needs on a service implementation it constructs.</summary>
    internal const DynamicallyAccessedMemberTypes Service = DynamicallyAccessedMemberTypes.PublicConstructors;

    /// <summary>Members needed on an interceptor: constructors for the container, interfaces to find its kinds.</summary>
    internal const DynamicallyAccessedMemberTypes Interceptor =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces;
}
