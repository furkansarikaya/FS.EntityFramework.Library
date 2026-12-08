using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Common;

/// <summary>
/// Base DbContext that applies the FS.EntityFramework configuration registered in DI: the soft delete query filter
/// and the logging options. Derive from it and pass the injected <see cref="IServiceProvider"/> to the base constructor.
/// </summary>
public abstract class FSDbContext : DbContext
{
    private readonly IServiceProvider? _serviceProvider;

    /// <summary>
    /// Creates a context without a service provider. The library's model configuration (the soft delete filter of
    /// <c>WithSoftDelete()</c>) and the logging options are then NOT applied, because they are resolved from the
    /// provider. Use <see cref="FSDbContext(DbContextOptions, IServiceProvider?)"/> to get them.
    /// </summary>
    /// <param name="options">The context options.</param>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    protected FSDbContext(DbContextOptions options) : base(options)
    {
        _serviceProvider = null;
    }

    /// <summary>
    /// Creates a context that applies the library configuration registered in <paramref name="serviceProvider"/>:
    /// the soft delete query filter in <see cref="OnModelCreating"/> and the logging options in <c>OnConfiguring</c>.
    /// </summary>
    /// <param name="options">The context options.</param>
    /// <param name="serviceProvider">
    /// The provider that holds the library registrations, normally injected by DI. When <see langword="null"/>
    /// the context behaves like a plain <see cref="DbContext"/>.
    /// </param>
    [RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
    [RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
    protected FSDbContext(DbContextOptions options, IServiceProvider? serviceProvider) : base(options)
    {
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// Builds the model, then applies the registered soft delete configuration (the named
    /// <see cref="SoftDeleteQueryFilter.Name"/> filter) to every <c>ISoftDelete</c> root entity type. Derived contexts
    /// that override this method must call <c>base.OnModelCreating</c>. Application filters on the same entity must
    /// be named, because EF Core rejects an anonymous and a named filter on one entity.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <exception cref="InvalidOperationException">
    /// An <c>ISoftDelete</c> entity also has an anonymous query filter, or derives from a root type that is not
    /// <c>ISoftDelete</c>.
    /// </exception>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Automatically apply FS.EntityFramework configurations
        ApplyFSConfigurations(modelBuilder);
    }

    /// <summary>
    /// Applies the library's model configuration (the soft delete query filter of <c>WithSoftDelete()</c>) once.
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure</param>
    private void ApplyFSConfigurations(ModelBuilder modelBuilder)
    {
        if (_serviceProvider == null) return;

        // ISoftDeleteSetup wraps ISoftDeleteConfiguration, so only one of them is applied (both used to run, which built
        // the soft delete filters twice)
        var softDeleteSetup = _serviceProvider.GetService<ISoftDeleteSetup>();
        if (softDeleteSetup != null)
            softDeleteSetup.ApplyConfiguration(modelBuilder);
        else
            _serviceProvider.GetService<ISoftDeleteConfiguration>()?.Configure(modelBuilder);
    }

    /// <summary>
    /// Applies the registered logging configuration (<c>WithDetailedLogging()</c>) to the options builder, when the
    /// context was created with a service provider.
    /// </summary>
    /// <param name="optionsBuilder">The options builder</param>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);

        // Apply options-level configurations if we have a service provider
        if (_serviceProvider == null) return;
        var loggingConfig = _serviceProvider.GetService<IDbContextLoggingConfiguration>();
        loggingConfig?.Configure(optionsBuilder);
    }
}