using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Implementation of soft delete setup
/// </summary>
public class SoftDeleteSetup(ISoftDeleteConfiguration configuration) : ISoftDeleteSetup
{
    /// <summary>
    /// Delegates to <see cref="ISoftDeleteConfiguration.Configure"/>, which adds the named
    /// <see cref="FS.EntityFramework.Library.Common.SoftDeleteQueryFilter.Name"/> filter to every <c>ISoftDelete</c> root entity type.
    /// </summary>
    /// <param name="modelBuilder">The model builder being configured.</param>
    /// <exception cref="InvalidOperationException">
    /// An <c>ISoftDelete</c> entity also has an anonymous query filter, or derives from a root type that is not <c>ISoftDelete</c>.
    /// </exception>
    public void ApplyConfiguration(ModelBuilder modelBuilder)
    {
        configuration.Configure(modelBuilder);
    }
}