using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Audit;

namespace FS.EntityFramework.Library.FluentConfiguration;

/// <summary>
/// Interface for configuring audit functionality
/// </summary>
public interface IAuditConfigurationBuilder
{
    /// <summary>
    /// Gets the parent FS.EntityFramework builder
    /// </summary>
    IFSEntityFrameworkBuilder Builder { get; }
    
    /// <summary>
    /// Configures the user provider using a delegate function.
    /// Audit timestamps come from the <see cref="TimeProvider"/> registered in the container
    /// (<see cref="TimeProvider.System"/> unless replaced) and are always UTC.
    /// </summary>
    /// <param name="getCurrentUser">Function to get the current user identifier</param>
    /// <returns>The parent builder for method chaining</returns>
    IFSEntityFrameworkBuilder UsingUserProvider(Func<IServiceProvider, string?> getCurrentUser)
    {
#pragma warning disable CS0618 // Default implementation for implementers written against 10.x
        return UsingUserProvider(getCurrentUser, null);
#pragma warning restore CS0618
    }

    /// <summary>
    /// Configures the user provider using a delegate function and a custom time function.
    /// </summary>
    /// <param name="getCurrentUser">Function to get the current user identifier</param>
    /// <param name="getCurrentTime">
    /// Optional function that returns the audit timestamp. When <see langword="null"/> the registered
    /// <see cref="TimeProvider"/> is used (UTC).
    /// </param>
    /// <returns>The parent builder for method chaining</returns>
    [Obsolete(TimeProviderDefaults.AuditTimeFunctionObsoleteMessage)]
    IFSEntityFrameworkBuilder UsingUserProvider(
        Func<IServiceProvider, string?> getCurrentUser,
        Func<IServiceProvider, DateTime>? getCurrentTime = null);
    
    /// <summary>
    /// Configures the user provider using an interface-based approach
    /// </summary>
    /// <typeparam name="TUserContext">The user context interface implementation</typeparam>
    /// <returns>The parent builder for method chaining</returns>
    IFSEntityFrameworkBuilder UsingUserContext<TUserContext>()
        where TUserContext : class, IUserContext;
    
    /// <summary>
    /// Configures the user provider using a static user ID (typically for testing)
    /// </summary>
    /// <param name="userId">The static user ID to use</param>
    /// <returns>The parent builder for method chaining</returns>
    IFSEntityFrameworkBuilder UsingStaticUser(string userId);

    /// <summary>Enables change history entries for saves made by this context.</summary>
    /// <param name="configure">Optional configuration for included entities and masked properties.</param>
    /// <returns>The parent builder for method chaining.</returns>
    [RequiresUnreferencedCode("Change history serializes entity values with System.Text.Json reflection.")]
    [RequiresDynamicCode("Change history serializes entity values with System.Text.Json reflection.")]
    IAuditConfigurationBuilder WithChangeHistory(Action<AuditTrailOptions>? configure = null);
}
