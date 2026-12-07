using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Common;

/// <summary>
/// Base DbContext that automatically applies FS.EntityFramework configurations
/// Now with improved configuration application that actually works
/// </summary>
public abstract class FSDbContext : DbContext
{
    private readonly IServiceProvider? _serviceProvider;

    protected FSDbContext(DbContextOptions options) : base(options)
    {
        _serviceProvider = null;
    }

    protected FSDbContext(DbContextOptions options, IServiceProvider? serviceProvider) : base(options)
    {
        _serviceProvider = serviceProvider;
    }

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
    /// IMPROVED: Override OnConfiguring to apply options-level configurations
    /// This is the appropriate place for DbContextOptions modifications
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