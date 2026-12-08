using System.Data;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Tests.UnitOfWork;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FS.EntityFramework.Library.Tests.Configuration;

public sealed class FluentConfigurationTests
{
    [Fact]
    public void Build_requires_a_registered_DbContext()
    {
        var builder = new ServiceCollection().AddFSEntityFramework<TestDbContext>();

        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());

        Assert.StartsWith("DbContext of type TestDbContext is not registered.", ex.Message);
        Assert.Equal(typeof(TestDbContext), builder.DbContextType);
    }

    [Fact]
    public void ValidateConfiguration_checks_the_DbContext_and_the_unit_of_work()
    {
        var missingContext = new ServiceCollection().AddFSEntityFramework<TestDbContext>();
        Assert.Contains("is not registered", Assert.Throws<InvalidOperationException>(() => missingContext.ValidateConfiguration()).Message);

        var services = new ServiceCollection().AddDbContext<TestDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        var builder = services.AddFSEntityFramework<TestDbContext>();
        Assert.Same(builder, builder.ValidateConfiguration());

        services.RemoveAll<IUnitOfWork>();
        Assert.StartsWith("IUnitOfWork is not registered.", Assert.Throws<InvalidOperationException>(() => builder.ValidateConfiguration()).Message);
    }

    [Fact]
    public void Conditional_and_service_hooks_apply_only_when_asked()
    {
        var services = new ServiceCollection();
        var builder = services.AddFSEntityFramework<TestDbContext>();

        builder.When(true, b => b.WithMetrics())
            .When(false, b => b.WithSoftDelete())
            .When(b => b.Services.Count > 0, b => b.WithServices(s => s.AddSingleton(new EventLog())))
            .When(_ => false, b => b.WithDetailedLogging())
            .WithInterceptor<ConfigurationInterceptor>(ServiceLifetime.Transient);

        Assert.Contains(services, d => d.ServiceType == typeof(FS.EntityFramework.Library.Diagnostics.FSEntityFrameworkMetrics));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(ISoftDeleteConfiguration));
        Assert.Contains(services, d => d.ServiceType == typeof(EventLog));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IDbContextLoggingConfiguration));
        Assert.Equal(ServiceLifetime.Transient, services.Single(d => d.ServiceType == typeof(ConfigurationInterceptor)).Lifetime);
    }

    private sealed class ConfigurationInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor;

    [Fact]
    public void The_transaction_options_that_never_had_an_effect_are_gone()
    {
        // WithAutoTransactions/WithTransactionTimeout only filled TransactionOptions, which nothing read (removed in 11.0)
        var library = typeof(IFSEntityFrameworkBuilder).Assembly;

        Assert.Null(library.GetType("FS.EntityFramework.Library.FluentConfiguration.TransactionOptions"));
        Assert.Null(library.GetType("FS.EntityFramework.Library.FluentConfiguration.TransactionConfigurationExtensions"));
        Assert.DoesNotContain(library.GetExportedTypes().SelectMany(t => t.GetMethods()),
            m => m.Name is "WithAutoTransactions" or "WithTransactionTimeout");
    }

    [Fact]
    public async Task Detailed_logging_is_applied_to_the_resolved_context()
    {
        using var host = TestHost.Build(b => b.WithDetailedLogging(enableSensitiveDataLogging: true),
            s => s.Configure<DbContextLoggerOptions>(o => o.MinimumLevel = LogLevel.None));

        var core = host.Db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!;

        Assert.True(core.DetailedErrorsEnabled);
        Assert.True(core.IsSensitiveDataLoggingEnabled);
        Assert.Equal(0, await host.Db.Products.CountAsync(Ct));
    }

    [Fact]
    public void Logging_configuration_honours_its_options()
    {
        var defaults = new DbContextLoggerOptions();
        Assert.True(defaults.EnableDetailedErrors);
        Assert.False(defaults.EnableSensitiveDataLogging);
        Assert.Equal(LogLevel.Information, defaults.MinimumLevel);

        Assert.False(defaults.LogToConsole);

        var off = new DbContextOptionsBuilder();
        new DbContextLoggingConfiguration(Options.Create(new DbContextLoggerOptions { EnableDetailedErrors = false }))
            .Configure(off);
        var offCore = off.Options.FindExtension<CoreOptionsExtension>();
        Assert.False(offCore?.DetailedErrorsEnabled ?? false);
        Assert.Null(offCore?.DbContextLogger); // regression: the console logger used to be set unconditionally

        // The application's logger factory is used, not the console
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var app = new DbContextOptionsBuilder();
        new DbContextLoggingConfiguration(Options.Create(new DbContextLoggerOptions()), loggerFactory).Configure(app);
        Assert.Same(loggerFactory, app.Options.FindExtension<CoreOptionsExtension>()!.LoggerFactory);
        Assert.Null(app.Options.FindExtension<CoreOptionsExtension>()!.DbContextLogger);

        // The console only as an explicit opt-in
        var console = new DbContextOptionsBuilder();
        new DbContextLoggingConfiguration(Options.Create(new DbContextLoggerOptions { LogToConsole = true, MinimumLevel = LogLevel.None }), loggerFactory)
            .Configure(console);
        Assert.NotNull(console.Options.FindExtension<CoreOptionsExtension>()!.DbContextLogger);
        Assert.Null(console.Options.FindExtension<CoreOptionsExtension>()!.LoggerFactory);

        // Through the container: WithDetailedLogging() picks up the app's ILoggerFactory from AddLogging()
        var services = new ServiceCollection().AddLogging();
        services.AddFSEntityFramework<TestDbContext>().WithDetailedLogging();
        using var provider = services.BuildServiceProvider();
        var fromContainer = new DbContextOptionsBuilder();
        provider.GetRequiredService<IDbContextLoggingConfiguration>().Configure(fromContainer);
        Assert.Same(provider.GetRequiredService<ILoggerFactory>(), fromContainer.Options.FindExtension<CoreOptionsExtension>()!.LoggerFactory);
    }

    [Fact]
    public void Configuration_appliers_run_the_registered_soft_delete_and_logging_setup()
    {
        var services = new ServiceCollection();
        services.AddFSEntityFramework<TestDbContext>()
            .WithSoftDelete()
            .WithDetailedLogging(enableSensitiveDataLogging: true);
        services.Configure<DbContextLoggerOptions>(o => o.MinimumLevel = LogLevel.None);
        using var provider = services.BuildServiceProvider();

        var modelBuilder = new ModelBuilder(Microsoft.EntityFrameworkCore.Metadata.Conventions.SqliteConventionSetBuilder.Build());
        modelBuilder.Entity<TenantNote>();
        var optionsBuilder = new DbContextOptionsBuilder();
        provider.GetRequiredService<IFluentConfigurationApplier>().ApplyConfigurations(modelBuilder, optionsBuilder);
        Assert.Single(modelBuilder.Model.FindEntityType(typeof(TenantNote))!.GetDeclaredQueryFilters());
        Assert.True(optionsBuilder.Options.FindExtension<CoreOptionsExtension>()!.IsSensitiveDataLoggingEnabled);

        var viaExtension = new ModelBuilder(Microsoft.EntityFrameworkCore.Metadata.Conventions.SqliteConventionSetBuilder.Build());
        viaExtension.Entity<TenantNote>();
        viaExtension.ApplyFSEntityFrameworkConfigurations(provider);
        Assert.Single(viaExtension.Model.FindEntityType(typeof(TenantNote))!.GetDeclaredQueryFilters());
        var logging = new DbContextOptionsBuilder();
        logging.ApplyFSEntityFrameworkLogging(provider);
        Assert.True(logging.Options.FindExtension<CoreOptionsExtension>()!.IsSensitiveDataLoggingEnabled);

        using var empty = new ServiceCollection().BuildServiceProvider();
        var untouched = new ModelBuilder(Microsoft.EntityFrameworkCore.Metadata.Conventions.SqliteConventionSetBuilder.Build());
        untouched.Entity<TenantNote>();
        untouched.ApplyFSEntityFrameworkConfigurations(empty);
        new DbContextOptionsBuilder().ApplyFSEntityFrameworkLogging(empty);
        Assert.Empty(untouched.Model.FindEntityType(typeof(TenantNote))!.GetDeclaredQueryFilters());
    }

    [Fact]
    public async Task Factory_registered_contexts_built_from_container_options_are_audited()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(connection));
        services.AddScoped(sp => new TestDbContext(sp.GetRequiredService<DbContextOptions<TestDbContext>>()) { CurrentTenant = 7 });
        services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("f").Build();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();

        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        db.Database.EnsureCreated();
        db.Products.Add(new Product { Name = "x", Tenant = 7 });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(7, db.CurrentTenant);
        Assert.Equal("f", (await db.Products.IgnoreQueryFilters().SingleAsync(Ct)).CreatedBy);
    }

    [Fact]
    public void Contexts_built_from_options_outside_the_container_fail_loudly_when_library_features_are_configured()
    {
        // Regression: the factory's own options bypass the library's options configuration, and audit silently did
        // not run (CreatedBy stayed null). Resolution now fails with the fix in the message.
        using var connection = new SqliteConnection("DataSource=:memory:");
        var options = new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connection).Options;
        var services = new ServiceCollection();
        services.AddScoped(_ => new TestDbContext(options));
        services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("f").Build();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var ex = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TestDbContext>());

        Assert.StartsWith("The TestDbContext instance was created with options that did not come from the service container", ex.Message);
        Assert.Contains("sp.GetRequiredService<DbContextOptions<TestDbContext>>()", ex.Message);

        // Soft delete conversion alone would be missed too: deletes would silently be physical
        var softDelete = new ServiceCollection();
        softDelete.AddScoped(_ => new TestDbContext(options));
        softDelete.AddFSEntityFramework<TestDbContext>().WithSoftDelete().Build();
        using var softDeleteProvider = softDelete.BuildServiceProvider();
        using var softDeleteScope = softDeleteProvider.CreateScope();
        Assert.Throws<InvalidOperationException>(() => softDeleteScope.ServiceProvider.GetRequiredService<TestDbContext>());

        // Without save-time features there is nothing to miss, so the context resolves
        var plain = new ServiceCollection();
        plain.AddScoped(_ => new TestDbContext(options));
        plain.AddFSEntityFramework<TestDbContext>().Build();
        using var plainProvider = plain.BuildServiceProvider();
        using var plainScope = plainProvider.CreateScope();
        Assert.NotNull(plainScope.ServiceProvider.GetRequiredService<TestDbContext>());
    }

    [Fact]
    public void Contexts_configured_only_in_OnConfiguring_fail_loudly_when_library_features_are_configured()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        var services = new ServiceCollection().AddSingleton(connection);
        services.AddScoped<ServiceProviderContext>();
        services.AddFSEntityFramework<ServiceProviderContext>().WithAudit().UsingStaticUser("d").Build();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<ServiceProviderContext>());

        var plain = new ServiceCollection().AddSingleton(connection);
        plain.AddScoped<ServiceProviderContext>();
        plain.AddFSEntityFramework<ServiceProviderContext>().Build();
        using var plainProvider = plain.BuildServiceProvider();
        using var plainScope = plainProvider.CreateScope();
        Assert.Same(connection, plainScope.ServiceProvider.GetRequiredService<ServiceProviderContext>().Database.GetDbConnection());
    }

    [Fact]
    public void Contexts_the_container_cannot_create_fail_with_the_missing_dependency()
    {
        var services = new ServiceCollection();
        services.AddScoped<TestDbContext>(); // no options registered, no IServiceProvider constructor
        services.AddFSEntityFramework<TestDbContext>().Build();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var ex = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TestDbContext>());

        // Build() keeps container activation of the registered type, so the container reports the missing dependency
        Assert.Contains("DbContextOptions", ex.Message);
        Assert.Contains("TestDbContext", ex.Message);
    }

    [Fact]
    public void Repository_registration_helpers_scan_the_given_assembly()
    {
        var assembly = typeof(FluentConfigurationTests).Assembly;

        var all = new ServiceCollection();
        all.AddFSEntityFramework<TestDbContext>().WithRepositoriesFromAssembly(assembly, ServiceLifetime.Transient);
        var repository = all.Single(d => d.ServiceType == typeof(IRepository<Product, int>));
        Assert.Equal(typeof(UnitOfWorkTests.ProductRepository), repository.ImplementationType);
        Assert.Equal(ServiceLifetime.Transient, repository.Lifetime);

        var filtered = new ServiceCollection();
        filtered.AddFSEntityFramework<TestDbContext>()
            .WithRepositories(assembly, t => t.Name.StartsWith("Product"))
            .WithRepositories(assembly, t => false);
        Assert.Single(filtered, d => d.ServiceType == typeof(IRepository<Product, int>));
        var unfiltered = new ServiceCollection();
        unfiltered.AddFSEntityFramework<TestDbContext>().WithRepositories(assembly);
        Assert.Single(unfiltered, d => d.ServiceType == typeof(IRepository<Product, int>));
    }

    [Fact]
    public async Task Domain_repository_registration_variants()
    {
        var assembly = typeof(FluentConfigurationTests).Assembly;

        // The shared test model only: other test classes declare aggregates of their own (nested model fixtures)
        static ServiceDescriptor[] Repositories(IServiceCollection services) =>
            services.Where(d => d.ServiceType.IsGenericType && d.ServiceType.GetGenericTypeDefinition() == typeof(IDomainRepository<,>)
                                && d.ServiceType.GenericTypeArguments[0].Namespace == typeof(Order).Namespace).ToArray();

        var scanned = new ServiceCollection();
        scanned.AddDomainRepositoriesFromAssembly(assembly, ServiceLifetime.Transient);
        Assert.Equal([typeof(IDomainRepository<Order, Guid>), typeof(IDomainRepository<Warehouse, long>)],
            Repositories(scanned).Select(d => d.ServiceType).OrderBy(t => t.GenericTypeArguments[0].Name));
        Assert.All(Repositories(scanned), d => Assert.Equal(ServiceLifetime.Transient, d.Lifetime));

        // Regression: the parameterless overloads scanned this library (their own caller) instead of the application
        var calling = new ServiceCollection();
        calling.AddFSEntityFramework<TestDbContext>().WithDomainDrivenDesign().WithAutoRepositoryDiscovery().WithDomainValidation().Complete();
        Assert.Equal(2, Repositories(calling).Length);
        Assert.Equal(2, Repositories(new ServiceCollection().AddDomainRepositoriesFromCallingAssembly()).Length);
        Assert.Contains(typeof(OrderPlacedHandler), new ServiceCollection().AddDomainEventHandlersFromCallingAssembly()
            .Where(d => d.ServiceType == typeof(FS.EntityFramework.Library.Events.IDomainEventHandler<OrderPlaced>)).Select(d => d.ImplementationType));

        using var host = TestHost.Build(b => b.WithDomainDrivenDesign()
            .WithAutoRepositoryDiscovery(assembly)
            .WithCustomRepository<Warehouse, long, WarehouseRepository>()
            .Complete());
        Assert.IsType<DomainRepository<Order, Guid>>(host.Services.GetRequiredService<IDomainRepository<Order, Guid>>());
        var warehouses = host.Services.GetRequiredService<IDomainRepository<Warehouse, long>>();
        Assert.IsType<WarehouseRepository>(warehouses);
        await warehouses.AddAsync(new Warehouse { Id = 9, Code = "W9" }, Ct);
        await host.UnitOfWork.SaveChangesAsync(Ct);
        Assert.Equal("W9", (await warehouses.GetByIdAsync(9, cancellationToken: Ct))!.Code);

        var single = new ServiceCollection().AddDomainRepository<Order, Guid>(ServiceLifetime.Singleton);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(Repositories(single)).Lifetime);
        var customOnly = new ServiceCollection().AddCustomDomainRepository<Warehouse, long, WarehouseRepository>();
        Assert.Equal(typeof(WarehouseRepository), Assert.Single(Repositories(customOnly)).ImplementationType);
        Assert.Same(scanned, scanned.AddDomainValidation());
    }

    public sealed class WarehouseRepository(IUnitOfWork unitOfWork, DbContext context)
        : DomainRepository<Warehouse, long>(unitOfWork, context);

    /// <summary>A context with only an IServiceProvider constructor (created by the direct strategy).</summary>
    public sealed class ServiceProviderContext(IServiceProvider services) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseSqlite(services.GetRequiredService<SqliteConnection>());

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Category>();
    }
}
