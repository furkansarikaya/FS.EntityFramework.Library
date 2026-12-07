using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.Repositories;
using FS.EntityFramework.Library.UnitOfWorks;
using FS.EntityFramework.Library.ValueGeneration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Configuration;

/// <summary>
/// How <c>Build()</c> hooks into the ways a context can be registered: pooling, factories, lifetimes, the library's
/// save interceptor (added once, in a fixed place) and the per-context state that must not cross pool leases.
/// </summary>
public sealed class ContextRegistrationTests : IDisposable
{
    private static readonly ServiceProviderOptions Strict = new() { ValidateScopes = true, ValidateOnBuild = true };

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FakeTimeProvider _time = new(TestHost.Start);

    public ContextRegistrationTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    // ===== several contexts =====

    [Theory]
    [InlineData(Style.Scoped)]
    [InlineData(Style.Pool)]
    [InlineData(Style.Factory)]
    public async Task With_two_contexts_the_first_stays_the_default_and_each_has_its_own_unit_of_work(Style style)
    {
        // Regression: the second AddFSEntityFramework<TOther>() replaced the untyped IUnitOfWork of the first context
        using var otherConnection = new SqliteConnection("DataSource=:memory:");
        otherConnection.Open();
        var services = Services();
        Action<DbContextOptionsBuilder> options = o => o.UseSqlite(_connection);
        switch (style)
        {
            case Style.Pool: services.AddDbContextPool<TestDbContext>(options); break;
            case Style.Factory: services.AddDbContextFactory<TestDbContext>(options); break;
            default: services.AddDbContext<TestDbContext>(options); break;
        }
        services.AddDbContext<FsTestDbContext>(o => o.UseSqlite(otherConnection));
        services.AddFSEntityFramework<TestDbContext>().WithSoftDelete().Build();
        services.AddFSEntityFramework<FsTestDbContext>().WithSoftDelete().Build();
        services.AddDomainServices().AddDomainRepository<Warehouse, long>();
        await using var provider = services.BuildServiceProvider(Strict);
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var first = sp.GetRequiredService<TestDbContext>();
        var second = sp.GetRequiredService<FsTestDbContext>();

        // The untyped unit of work is the first context's typed one: one transaction state per scope
        Assert.Same(sp.GetRequiredService<IUnitOfWork<TestDbContext>>(), sp.GetRequiredService<IUnitOfWork>());
        Assert.Same(first, sp.GetRequiredService<IUnitOfWork>().Entry(new Product()).Context);
        Assert.Same(first, sp.GetRequiredService<DbContext>());
        Assert.Same(second, sp.GetRequiredService<IUnitOfWork<FsTestDbContext>>().Entry(new TenantNote()).Context);
        Assert.Single(services, d => d.ServiceType == typeof(IUnitOfWork));
        Assert.Single(services, d => d.ServiceType == typeof(DbContext));

        // Domain repositories and the domain unit of work bind to the default (first) context
        await first.Database.EnsureCreatedAsync(Ct);
        await sp.GetRequiredService<FS.EntityFramework.Library.Domain.IDomainRepository<Warehouse, long>>()
            .AddAsync(new Warehouse { Code = "W" }, Ct);
        await sp.GetRequiredService<FS.EntityFramework.Library.Domain.IDomainUnitOfWork>().SaveChangesAsync(Ct);
        Assert.Equal(1, await first.Set<Warehouse>().CountAsync(Ct));

        // Each typed unit of work saves its own context
        await second.Database.EnsureCreatedAsync(Ct);
        await sp.GetRequiredService<IUnitOfWork<FsTestDbContext>>().GetRepository<TenantNote, int>()
            .AddAsync(new TenantNote { Text = "n" }, saveChanges: true, Ct);
        Assert.Equal(1, await second.Notes.CountAsync(Ct));
    }

    [Fact]
    public async Task Domain_repositories_take_the_context_of_their_unit_of_work_not_the_registered_DbContext()
    {
        // Regression: the repository read through the registered DbContext and wrote through IUnitOfWork; with
        // DbContext pointed at another context the two halves worked on different contexts
        using var otherConnection = new SqliteConnection("DataSource=:memory:");
        otherConnection.Open();
        var services = Services();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection));
        services.AddDbContext<FsTestDbContext>(o => o.UseSqlite(otherConnection));
        services.AddFSEntityFramework<TestDbContext>().Build();
        services.AddFSEntityFramework<FsTestDbContext>().Build();
        services.AddScoped<DbContext>(sp => sp.GetRequiredService<FsTestDbContext>()); // the application's own choice
        services.AddDomainRepositoriesFromAssembly(typeof(Order).Assembly);         // Order: the scanning path
        services.AddDomainServices().AddDomainRepository<Warehouse, long>();      // Warehouse: the explicit path (last wins)
        await using var provider = services.BuildServiceProvider(Strict);
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var first = sp.GetRequiredService<TestDbContext>();
        await first.Database.EnsureCreatedAsync(Ct);

        var warehouses = sp.GetRequiredService<FS.EntityFramework.Library.Domain.IDomainRepository<Warehouse, long>>();
        await warehouses.AddAsync(new Warehouse { Code = "W" }, Ct);
        await sp.GetRequiredService<FS.EntityFramework.Library.Domain.IDomainUnitOfWork>().SaveChangesAsync(Ct);

        Assert.Equal(1, await warehouses.CountAsync(new TestSpec<Warehouse>(w => w.Code == "W"), Ct)); // read: same context
        Assert.Equal(0, await sp.GetRequiredService<FS.EntityFramework.Library.Domain.IDomainRepository<Order, Guid>>()
            .CountAsync(new TestSpec<Order>(), Ct)); // scanned repositories bind the same way (FsTestDbContext has no orders)

        // Built by hand with a context that is not the unit of work's: refused; without one: the unit of work's
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        Assert.Throws<ArgumentException>(() => new DomainRepository<Warehouse, long>(unitOfWork, sp.GetRequiredService<FsTestDbContext>()));
        Assert.Equal(1, await new DomainRepository<Warehouse, long>(unitOfWork).CountAsync(new TestSpec<Warehouse>(), Ct));
    }

    [Fact]
    public void A_context_configured_twice_registers_its_unit_of_work_once()
    {
        var services = Services();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<TestDbContext>().Build();
        services.AddFSEntityFramework<TestDbContext>().Build();

        Assert.Single(services, d => d.ServiceType == typeof(IUnitOfWork<TestDbContext>));
        Assert.Single(services, d => d.ServiceType == typeof(IUnitOfWork));
    }

    private ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton(new EventLog());
        return services;
    }

    // ===== pooling =====

    [Fact]
    public async Task Pooled_contexts_stay_pooled_and_audit_with_the_user_of_the_leasing_scope()
    {
        var services = Services();
        services.AddScoped<CurrentUser>();
        services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 1);
        services.AddFSEntityFramework<TestDbContext>()
            .WithAudit().UsingUserProvider(sp => sp.GetRequiredService<CurrentUser>().Name)
            .Build();
        await using var provider = services.BuildServiceProvider(Strict);

        TestDbContext first;
        await using (var scope = provider.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentUser>().Name = "ann";
            first = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await first.Database.EnsureCreatedAsync(Ct);
            first.Products.Add(new Product { Name = "a" });
            await first.SaveChangesAsync(Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentUser>().Name = "bob";
            var second = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Same(first, second); // the pool lease, not a new context
            second.Products.Add(new Product { Name = "b" });
            await second.SaveChangesAsync(Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Equal(["a:ann", "b:bob"], await db.Products.OrderBy(p => p.Name).Select(p => p.Name + ":" + p.CreatedBy).ToListAsync(Ct));
        }
    }

    [Fact]
    public async Task A_hard_delete_request_does_not_survive_a_pool_lease()
    {
        // The data-loss scenario: request 1 asks for a hard delete and never saves; request 2 gets the same pooled
        // context and soft deletes. Request 2's delete must stay soft.
        var services = Services();
        services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 1);
        services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("u").Build();
        await using var provider = services.BuildServiceProvider(Strict);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await db.Database.EnsureCreatedAsync(Ct);
            Seed.NumberedProducts(db, 3);
        }

        TestDbContext leased;
        await using (var scope = provider.CreateAsyncScope())
        {
            leased = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var products = new BaseRepository<Product, int>(leased);
            await products.HardDeleteAsync(1, cancellationToken: Ct); // no save: the request is pending
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Same(leased, db);
            Assert.Empty(db.ChangeTracker.Entries()); // the pool reset dropped request 1's pending Remove
            db.Products.Remove(await db.Products.SingleAsync(p => p.Id == 2, Ct));
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var stored = await db.Products.IgnoreQueryFilters().OrderBy(p => p.Id).Select(p => new { p.Id, p.IsDeleted, p.DeletedBy }).ToListAsync(Ct);
            Assert.Equal(3, stored.Count); // nothing was hard deleted
            Assert.Equal((2, true, "u"), (stored[1].Id, stored[1].IsDeleted, stored[1].DeletedBy));
            Assert.False(stored[0].IsDeleted);
        }
    }

    [Fact]
    public async Task A_hard_delete_request_does_not_survive_a_pooled_factory_lease()
    {
        var services = Services();
        services.AddPooledDbContextFactory<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 1);
        services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("u").Build();
        await using var provider = services.BuildServiceProvider(Strict);
        var factory = provider.GetRequiredService<IDbContextFactory<TestDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(Ct))
        {
            await db.Database.EnsureCreatedAsync(Ct);
            Seed.NumberedProducts(db, 2);
        }

        TestDbContext leased;
        await using (var db = await factory.CreateDbContextAsync(Ct))
        {
            leased = db;
            await new BaseRepository<Product, int>(db).HardDeleteAsync(1, cancellationToken: Ct);
        }

        await using (var db = await factory.CreateDbContextAsync(Ct))
        {
            Assert.Same(leased, db);
            db.Products.Remove(await db.Products.SingleAsync(p => p.Id == 2, Ct));
            await db.SaveChangesAsync(Ct);
            Assert.Equal(2, await db.Products.IgnoreQueryFilters().CountAsync(Ct));
            Assert.True(await db.Products.IgnoreQueryFilters().Where(p => p.Id == 2).Select(p => p.IsDeleted).SingleAsync(Ct));
        }
    }

    // ===== factories =====

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Factory_created_contexts_are_audited_and_get_library_keys(bool pooled)
    {
        var services = Services();
        if (pooled)
            services.AddPooledDbContextFactory<TestDbContext>(o => o.UseSqlite(_connection));
        else
            services.AddDbContextFactory<TestDbContext>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("factory").WithGuidV7().Build();
        await using var provider = services.BuildServiceProvider(Strict);

        await using var db = await provider.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync(Ct);
        await db.Database.EnsureCreatedAsync(Ct);
        var shipment = new Shipment { Label = "f" };
        db.Shipments.Add(shipment);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(7, shipment.Id.Version);
        Assert.Equal(TestHost.Start.ToUnixTimeMilliseconds(), IdGeneration.IdGenerationTests.V7Millis(shipment.Id));
        Assert.Equal("factory", shipment.CreatedBy);
        Assert.Equal(TestHost.Start.UtcDateTime, shipment.CreatedAt);
    }

    // ===== every registration style under ValidateScopes + ValidateOnBuild =====

    public enum Style { Scoped, Transient, Singleton, Pool, Factory, PooledFactory, FactoryOverContainerOptions }

    [Theory]
    [InlineData(Style.Scoped)]
    [InlineData(Style.Transient)]
    [InlineData(Style.Singleton)]
    [InlineData(Style.Pool)]
    [InlineData(Style.Factory)]
    [InlineData(Style.PooledFactory)]
    [InlineData(Style.FactoryOverContainerOptions)]
    public async Task Every_registration_style_validates_and_saves_with_library_behavior(Style style)
    {
        var services = Services();
        Action<DbContextOptionsBuilder> options = o => o.UseSqlite(_connection);
        switch (style)
        {
            case Style.Scoped: services.AddDbContext<TestDbContext>(options); break;
            case Style.Transient: services.AddDbContext<TestDbContext>(options, ServiceLifetime.Transient); break;
            case Style.Singleton: services.AddDbContext<TestDbContext>(options, ServiceLifetime.Singleton, ServiceLifetime.Singleton); break;
            case Style.Pool: services.AddDbContextPool<TestDbContext>(options); break;
            case Style.Factory: services.AddDbContextFactory<TestDbContext>(options); break;
            case Style.PooledFactory: services.AddPooledDbContextFactory<TestDbContext>(options); break;
            case Style.FactoryOverContainerOptions:
                services.AddDbContext<TestDbContext>(options);
                services.AddScoped(sp => new TestDbContext(sp.GetRequiredService<DbContextOptions<TestDbContext>>()));
                break;
        }

        services.AddFSEntityFramework<TestDbContext>()
            .WithAudit().UsingStaticUser("v")
            .WithGuidV7()
            .WithDomainEvents().UsingDefaultDispatcher().WithHandler<ShipmentShipped, ShipmentShippedHandler>().Complete()
            .Build();
        await using var provider = services.BuildServiceProvider(Strict); // ValidateOnBuild checks every registration

        await using var scope = provider.CreateAsyncScope();
        var db = style is Style.Factory or Style.PooledFactory
            ? await scope.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync(Ct)
            : scope.ServiceProvider.GetRequiredService<TestDbContext>();
        try
        {
            await db.Database.EnsureCreatedAsync(Ct);
            var shipment = new Shipment { Label = style.ToString() };
            shipment.Ship();
            db.Shipments.Add(shipment);
            await db.SaveChangesAsync(Ct);

            Assert.Equal("v", shipment.CreatedBy);
            Assert.Equal(7, shipment.Id.Version);
            Assert.Equal(["shipped"], provider.GetRequiredService<EventLog>().Entries);
        }
        finally
        {
            if (style is Style.Factory or Style.PooledFactory)
                await db.DisposeAsync();
        }
    }

    // ===== the library interceptor: added once, in a fixed place =====

    [Fact]
    public async Task Build_twice_adds_the_library_once_and_application_interceptors_run_once_per_save()
    {
        var counter = new CountingSaveInterceptor();
        var services = Services();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection).AddInterceptors(counter));
        var builder = services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("twice");
        builder.Build();
        builder.Build();
        await using var provider = services.BuildServiceProvider(Strict);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await db.Database.EnsureCreatedAsync(Ct);

        db.Products.Add(new Product { Name = "a" });
        await db.SaveChangesAsync(Ct);
        db.Products.Add(new Product { Name = "b" });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, counter.Saving);
        Assert.Equal(1, Interceptors(db).Count(i => i is ScopedSaveChangesInterceptor));
        Assert.Equal(1, Interceptors(db).Count(i => ReferenceEquals(i, counter)));
        Assert.Equal(1, services.Count(d => d.ServiceType == typeof(TestDbContext) && !d.IsKeyedService)); // the registration is wrapped once
        Assert.Equal("twice", (await db.Products.FirstAsync(Ct)).CreatedBy);
    }

    [Fact]
    public async Task Interceptor_order_is_options_action_then_library_then_OnConfiguring()
    {
        var calls = new List<string>();
        var fromOptions = new CountingSaveInterceptor("options", calls);
        var services = Services();
        services.AddSingleton(calls);
        services.AddDbContext<OrderedContext>(o => o.UseSqlite(_connection).AddInterceptors(fromOptions));
        services.AddFSEntityFramework<OrderedContext>().WithAudit().UsingStaticUser("o").Build();
        services.AddScoped<AuditInterceptor>(sp => new RecordingAudit(sp.GetRequiredService<List<string>>(), sp.GetRequiredService<TimeProvider>()));
        await using var provider = services.BuildServiceProvider(Strict);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderedContext>();
        await db.Database.EnsureCreatedAsync(Ct);

        var list = Interceptors(db);
        Assert.Equal(3, list.Count);
        Assert.Same(fromOptions, list[0]);
        Assert.IsType<ScopedSaveChangesInterceptor>(list[1]);
        Assert.Equal("configuring", Assert.IsType<CountingSaveInterceptor>(list[2]).Name);

        db.Categories.Add(new Category { Name = "c" });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(["options:saving", "audit:saving", "configuring:saving"], calls);
    }

    // ===== the synchronous domain event guard =====

    [Fact]
    public async Task Sync_guard_refuses_before_audit_so_nothing_is_changed()
    {
        using var host = TestHost.Build(b =>
        {
            b.WithAudit().UsingStaticUser("guard");
            b.WithDomainEvents().UsingDefaultDispatcher().WithHandler<OrderPlaced, OrderPlacedHandler>().Complete();
        });
        var product = new Product { Name = "p" };
        var order = new Order { Number = "G-1" };
        order.Place();
        host.Db.Products.Add(product);
        host.Db.Orders.Add(order);

        Assert.Throws<InvalidOperationException>(() => host.Db.SaveChanges());

        // audit did not run: no audit values were written into the entities, nothing reached the database
        Assert.Equal(default, product.CreatedAt);
        Assert.Null(product.CreatedBy);
        Assert.Empty(host.Commands.Commands);
        Assert.Single(order.DomainEvents);

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal("guard", product.CreatedBy);
        Assert.Equal(["placed:G-1"], host.Events.Entries);
    }

    // ===== AuditInterceptor subclasses get every interceptor call =====

    [Fact]
    public async Task A_registered_AuditInterceptor_subclass_receives_SaveChangesFailed()
    {
        var calls = new List<string>();
        using var host = TestHost.Build(b =>
        {
            b.WithAudit().UsingStaticUser("x");
            b.Services.AddScoped<AuditInterceptor>(sp => new RecordingAudit(calls, sp.GetRequiredService<TimeProvider>()));
        });
        Seed.NumberedProducts(host.FreshContext(), 1);
        calls.Clear(); // the seed's own save

        var failingAsync = host.FreshContext();
        failingAsync.Products.Add(new Product { Id = 1, Name = "duplicate" });
        await Assert.ThrowsAsync<DbUpdateException>(() => failingAsync.SaveChangesAsync(Ct));

        var failingSync = host.FreshContext();
        failingSync.Products.Add(new Product { Id = 1, Name = "duplicate" });
        Assert.Throws<DbUpdateException>(() => failingSync.SaveChanges());

        Assert.Equal(["audit:saving", "audit:failed-async", "audit:saving-sync", "audit:failed"], calls);
    }

    // ===== And / Or / Not carry the operands' settings =====

    [Fact]
    public void Composite_specifications_combine_the_operands_query_settings()
    {
        var plain = new TestSpec<Order>(o => o.Priority > 0);
        var softDeleted = new TestSpec<Order>(o => o.Number != "").IgnoreSoftDelete().Split().Inc(o => o.Lines).Where(o => o.Tenant == 1);
        var everything = new TestSpec<Order>().IgnoreAllFilters().IdentityResolution().IncPath("Notes");
        var tracked = new TestSpec<Order>().Tracking().Inc(o => o.Customer!);

        var and = plain.And(softDeleted);
        Assert.True(and.IgnoreSoftDeleteFilter);
        Assert.False(and.IgnoreQueryFilters);
        Assert.True(and.AsSplitQuery);
        Assert.False(and.UseIdentityResolution);
        Assert.True(and.DisableTracking);
        Assert.Single(and.Includes);
        Assert.False(and.ToExpression().Compile()(new Order { Priority = 1, Number = "x", Tenant = 2 })); // AdditionalCriteria kept
        Assert.True(and.ToExpression().Compile()(new Order { Priority = 1, Number = "x", Tenant = 1 }));

        var or = softDeleted.Or(everything);
        Assert.True(or.IgnoreQueryFilters);
        Assert.True(or.IgnoreSoftDeleteFilter);
        Assert.True(or.UseIdentityResolution);
        Assert.Equal(["Notes"], or.IncludeStrings);
        Assert.Single(or.Includes);

        var trackedAnd = plain.And(tracked).And(softDeleted);
        Assert.False(trackedAnd.DisableTracking); // tracked when any operand is
        Assert.Equal(2, trackedAnd.Includes.Count); // union, in operand order
        Assert.True(trackedAnd.IgnoreSoftDeleteFilter);

        var not = ((TestSpec<Order>)softDeleted).Not();
        Assert.True(not.IgnoreSoftDeleteFilter);
        Assert.True(not.AsSplitQuery);
        Assert.False(not.IgnoreQueryFilters);
        Assert.False(plain.Not().IgnoreSoftDeleteFilter);
    }

    // ===== compiled-model friendly value generation =====

    [Fact]
    public void Library_keys_use_the_public_value_generator_factory_set_by_the_convention()
    {
        using var host = TestHost.Build(b => b.WithGuidV7());
        // the design-time model keeps the configuration (the runtime model drops the annotation, keeping the delegate)
        var key = host.Db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Shipment))!.FindPrimaryKey()!.Properties.Single();

        // A compiled model stores the factory as a type and creates it with its public parameterless constructor
        Assert.Equal(typeof(IdGeneratorValueGeneratorFactory), key["ValueGeneratorFactoryType"]);
        Assert.IsType<IdGeneratorValueGenerator>(key.GetValueGeneratorFactory()!(key, key.DeclaringType));
        Assert.True(typeof(IdGeneratorValueGeneratorFactory).IsPublic);
        var factory = (IdGeneratorValueGeneratorFactory)Activator.CreateInstance(typeof(IdGeneratorValueGeneratorFactory))!;
        var generator = factory.Create(key, key.DeclaringType);
        Assert.False(generator.GeneratesTemporaryValues);
        Assert.Throws<ArgumentNullException>(() => { factory.Create(null!, key.DeclaringType); });
    }

    // ===== state of library-less pools and lazy contexts =====

    [Fact]
    public async Task A_hard_delete_request_does_not_survive_a_pool_lease_with_an_application_internal_service_provider()
    {
        // With UseInternalServiceProvider the library cannot register its pool reset service in EF Core's services;
        // the context wrapper clears the request whenever the container hands out a lease
        var internalServices = new ServiceCollection().AddEntityFrameworkSqlite().BuildServiceProvider();
        var services = Services();
        services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(_connection).UseInternalServiceProvider(internalServices), poolSize: 1);
        services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("u").Build();
        await using var provider = services.BuildServiceProvider(Strict);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await db.Database.EnsureCreatedAsync(Ct);
            Seed.NumberedProducts(db, 2);
        }

        TestDbContext leased;
        await using (var scope = provider.CreateAsyncScope())
        {
            leased = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await new BaseRepository<Product, int>(leased).HardDeleteAsync(1, cancellationToken: Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Same(leased, db);
            db.Products.Remove(await db.Products.SingleAsync(p => p.Id == 2, Ct));
            await db.SaveChangesAsync(Ct);
            Assert.True(await db.Products.IgnoreQueryFilters().Where(p => p.Id == 2).Select(p => p.IsDeleted).SingleAsync(Ct));
        }

        internalServices.Dispose();
    }

    [Fact]
    public async Task Resolving_a_context_registered_with_container_options_does_not_initialize_it()
    {
        // Regression (F11): the options check initialized every resolved context (OnConfiguring, EF Core's service
        // scope), even in requests that never used it
        var configured = new ConfigureCounter();
        var services = Services();
        services.AddSingleton(configured);
        services.AddDbContext<CountingContext>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<CountingContext>().WithAudit().UsingStaticUser("lazy").Build();
        await using var provider = services.BuildServiceProvider(Strict);
        await using var scope = provider.CreateAsyncScope();

        var db = scope.ServiceProvider.GetRequiredService<CountingContext>();
        Assert.Equal(0, configured.Calls);

        await db.Database.EnsureCreatedAsync(Ct);
        db.Categories.Add(new Category { Name = "c" });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(1, configured.Calls);
    }

    [Fact]
    public void Contexts_activated_with_hand_registered_options_are_still_verified()
    {
        var services = Services();
        services.AddSingleton(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(_connection).Options); // not built by EF Core's AddDbContext
        services.AddScoped<TestDbContext>();
        services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("x").Build();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TestDbContext>());
    }

    [Fact]
    public void RemoveDbContext_configuration_only_removes_library_options_and_resolution_detects_it()
    {
        var services = Services();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<TestDbContext>()
            .WithAudit().UsingStaticUser("u").Build();

        services.RemoveDbContext<TestDbContext>(removeConfigurationOnly: true);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Without the check the context would resolve and audit would silently not run
        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TestDbContext>());
        Assert.Contains("RemoveDbContext", error.Message);
    }

    [Fact]
    public void RemoveDbContext_configuration_only_is_detected_when_only_soft_delete_is_configured()
    {
        var services = Services();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<TestDbContext>().WithSoftDelete().Build();

        services.RemoveDbContext<TestDbContext>(removeConfigurationOnly: true);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TestDbContext>());
        Assert.Contains("RemoveDbContext", error.Message);
    }

    [Fact]
    public void Options_reconfigured_after_RemoveDbContext_do_not_turn_soft_deletes_into_physical_deletes()
    {
        // The usual test-host pattern: remove the configuration, configure another connection, keep using the context
        var services = Services();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        services.AddFSEntityFramework<TestDbContext>().WithSoftDelete().Build();
        services.RemoveDbContext<TestDbContext>(removeConfigurationOnly: true);
        services.ConfigureDbContext<TestDbContext>(o => o.UseSqlite(_connection));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Without the check this flow ends with the row physically deleted
        Assert.Throws<InvalidOperationException>(() =>
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            db.Database.EnsureCreated();
            var product = new Product { Id = 1, Name = "p" };
            db.Products.Add(product);
            db.SaveChanges();
            db.Products.Remove(product);
            db.SaveChanges();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposing_the_unit_of_work_does_not_return_a_pooled_lease_its_scope_still_uses(bool scopedFromPooledFactory)
    {
        // Regression: UnitOfWork.Dispose disposed the leased context. A context the scope creates from a pooled factory
        // (AddScoped(sp => factory.CreateDbContext())) went back to the pool while its scope still used it: a second
        // scope leased the same instance at the same time, and the first scope's disposal returned it once more.
        // (AddDbContextPool's scoped lease ignored the early Dispose; it is pinned here as well.)
        var services = Services();
        if (scopedFromPooledFactory)
        {
            services.AddPooledDbContextFactory<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 2);
            services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContext());
        }
        else
        {
            services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(_connection), poolSize: 2);
        }

        services.AddFSEntityFramework<TestDbContext>().WithAudit().UsingStaticUser("u").Build();
        await using var provider = services.BuildServiceProvider(Strict);
        await using (var setup = provider.CreateAsyncScope())
            await setup.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync(Ct);

        TestDbContext first, second;
        await using (var one = provider.CreateAsyncScope())
        {
            first = one.ServiceProvider.GetRequiredService<TestDbContext>();
            var uow = one.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await uow.GetRepository<Product, int>().AddAsync(new Product { Name = "one" }, true, Ct);
            uow.Dispose();

            await using (var two = provider.CreateAsyncScope())
            {
                second = two.ServiceProvider.GetRequiredService<TestDbContext>();
                Assert.NotSame(first, second);
                second.Products.Add(new Product { Name = "two" });
                await second.SaveChangesAsync(Ct);
            }

            // The first scope's context is still its own, with its tracked entity
            Assert.Single(first.ChangeTracker.Entries<Product>());
            Assert.Equal(2, await first.Products.CountAsync(Ct));
        }

        // Both leases came back exactly once: two scopes in parallel get the two pooled instances, clean
        await using var three = provider.CreateAsyncScope();
        await using var four = provider.CreateAsyncScope();
        TestDbContext[] leased = [three.ServiceProvider.GetRequiredService<TestDbContext>(), four.ServiceProvider.GetRequiredService<TestDbContext>()];
        Assert.NotSame(leased[0], leased[1]);
        Assert.Equal(new HashSet<TestDbContext>([first, second]), new HashSet<TestDbContext>(leased));
        Assert.All(leased, db => Assert.Empty(db.ChangeTracker.Entries()));
        Assert.Equal(2, await leased[0].Products.CountAsync(Ct));
    }

    // ===== every save interceptor member reaches the resolved interceptors =====

    [Fact]
    public async Task Concurrency_conflicts_go_through_the_bridge_and_surface_unchanged()
    {
        var calls = new List<string>();
        using var host = TestHost.Build(b =>
        {
            b.WithAudit().UsingStaticUser("x");
            b.Services.AddScoped<AuditInterceptor>(sp => new RecordingAudit(calls, sp.GetRequiredService<TimeProvider>()));
        });
        Seed.NumberedProducts(host.FreshContext(), 2);

        var stale = host.FreshContext();
        (await stale.Products.SingleAsync(p => p.Id == 1, Ct)).Stock = 99;
        await host.FreshContext().Products.Where(p => p.Id == 1).ExecuteDeleteAsync(Ct);
        calls.Clear();
        var asyncConflict = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync(Ct));

        var staleSync = host.FreshContext();
        (await staleSync.Products.SingleAsync(p => p.Id == 2, Ct)).Stock = 98;
        await host.FreshContext().Products.Where(p => p.Id == 2).ExecuteDeleteAsync(Ct);
        var syncConflict = Assert.Throws<DbUpdateConcurrencyException>(() => staleSync.SaveChanges());

        Assert.Single(asyncConflict.Entries);
        Assert.Single(syncConflict.Entries);
        Assert.Equal(["audit:saving", "audit:concurrency-async", "audit:saving-sync", "audit:concurrency"], calls);
    }

    [Fact]
    public async Task A_save_canceled_while_saving_goes_through_the_bridge()
    {
        var calls = new List<string>();
        using var cancel = new CancellationTokenSource();
        using var host = TestHost.Build(b =>
        {
            b.WithAudit().UsingStaticUser("x");
            b.Services.AddScoped<AuditInterceptor>(sp => new RecordingAudit(calls, sp.GetRequiredService<TimeProvider>()) { CancelOnSaving = cancel });
        });

        host.Db.Categories.Add(new Category { Name = "c" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Db.SaveChangesAsync(cancel.Token));

        Assert.Equal(["audit:saving", "audit:canceled-async"], calls);
        Assert.Equal(0, await host.FreshContext().Categories.CountAsync(Ct));
    }

    // ===== keys without a generator =====

    [Fact]
    public void A_library_key_without_a_resolvable_generator_fails_with_the_fix_instead_of_inventing_one()
    {
        // Regression: the generator silently fell back to a random v4 Guid (or the default value) when no generator
        // could be resolved, which hid the misconfiguration
        using var db = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(_connection).Options); // no application services
        var entry = db.Entry(new Shipment());
        var generator = new IdGeneratorValueGenerator(typeof(Guid));

        var ex = Assert.Throws<InvalidOperationException>(() => generator.Next(entry));

        Assert.StartsWith("FS.EntityFramework.Library could not generate the 'Shipment' key of type 'Guid'", ex.Message);
        Assert.Contains("no IIdGenerator<Guid> could be resolved", ex.Message);
        Assert.Throws<InvalidOperationException>(() => new IdGeneratorValueGenerator(typeof(string)).Next(db.Entry(new Document())));
    }

    // ===== aggregate identifiers from a given time =====

    [Fact]
    public void Aggregate_identifiers_can_take_their_timestamp_from_a_clock()
    {
        var time = new FakeTimeProvider(TestHost.Start);

        var order = new Order(time.GetUtcNow());

        Assert.Equal(7, order.Id.Version);
        Assert.Equal(TestHost.Start.ToUnixTimeMilliseconds(), IdGeneration.IdGenerationTests.V7Millis(order.Id));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Order(new DateTimeOffset(1969, 12, 31, 0, 0, 0, TimeSpan.Zero)));
    }

    // GC-based leak checks (a pooled context or a disposed scope being collected) are not included: they depend on
    // when the GC runs and on JIT liveness of locals, so they cannot be made deterministic without timing or retries.

    private static IReadOnlyList<IInterceptor> Interceptors(DbContext db) =>
        db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.Interceptors?.ToList() ?? [];

    // ===== helpers =====

    public sealed class CurrentUser
    {
        public string? Name { get; set; }
    }

    public sealed class CountingSaveInterceptor(string name = "app", List<string>? calls = null) : SaveChangesInterceptor
    {
        public string Name { get; } = name;
        public int Saving { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saving++;
            calls?.Add($"{Name}:saving");
            return ValueTask.FromResult(result);
        }
    }

    public sealed class RecordingAudit(List<string> calls, TimeProvider time) : AuditInterceptor(() => "recorded", timeProvider: time)
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            calls.Add("audit:saving-sync");
            return base.SavingChanges(eventData, result);
        }

        public CancellationTokenSource? CancelOnSaving { get; init; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            calls.Add("audit:saving");
            CancelOnSaving?.Cancel(); // the token is canceled while the save runs: EF Core reports it as canceled
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
        {
            calls.Add("audit:concurrency");
            return base.ThrowingConcurrencyException(eventData, result);
        }

        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            calls.Add("audit:concurrency-async");
            return base.ThrowingConcurrencyExceptionAsync(eventData, result, cancellationToken);
        }

        public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
        {
            calls.Add("audit:canceled-async");
            return Task.CompletedTask;
        }

        public override void SaveChangesFailed(DbContextErrorEventData eventData) => calls.Add("audit:failed");

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            calls.Add("audit:failed-async");
            return Task.CompletedTask;
        }
    }

    public sealed class ConfigureCounter
    {
        public int Calls { get; set; }
    }

    public sealed class CountingContext(DbContextOptions<CountingContext> options, ConfigureCounter counter) : DbContext(options)
    {
        public DbSet<Category> Categories => Set<Category>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => counter.Calls++;

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Category>().Ignore(c => c.Products);
    }

    public sealed class OrderedContext(DbContextOptions<OrderedContext> options, List<string> calls) : DbContext(options)
    {
        public DbSet<Category> Categories => Set<Category>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.AddInterceptors(new CountingSaveInterceptor("configuring", calls));

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Category>().Ignore(c => c.Products);
    }
}
