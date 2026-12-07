using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Interface for soft delete setup
/// </summary>
public interface ISoftDeleteSetup
{
    /// <summary>Adds the named <see cref="FS.EntityFramework.Library.Common.SoftDeleteQueryFilter.Name"/> filter to the model.</summary>
    /// <param name="modelBuilder">The model builder being configured.</param>
    /// <exception cref="InvalidOperationException">
    /// An <c>ISoftDelete</c> entity also has an anonymous query filter, or derives from a root type that is not <c>ISoftDelete</c>.
    /// </exception>
    void ApplyConfiguration(ModelBuilder modelBuilder);
}