using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Tests.Specifications;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.SoftDelete;

public sealed class SoftDeleteTests : IDisposable
{
    // WithAudit() is what turns deletes of ISoftDelete entities into soft deletes
    private readonly TestHarness _host = TestHost.Build(b => b.WithAudit().UsingStaticUser("alice"));
    private readonly IRepository<Product, int> _products;

    public SoftDeleteTests()
    {
        Seed.Products(_host.Db);
        _products = _host.UnitOfWork.GetRepository<Product, int>();
    }

    public void Dispose() => _host.Dispose();

    private async Task<Product> Stored(int id) =>
        await _host.FreshContext().Products.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == id, Ct);

    [Fact]
    public async Task Named_soft_delete_filter_coexists_with_the_tenant_filter()
    {
        var db = _host.Db;
        var filters = db.Model.FindEntityType(typeof(Product))!.GetDeclaredQueryFilters().Select(f => f.Key).ToList();

        Assert.Equal(["Tenant", SoftDeleteQueryFilter.Name], filters);
        Assert.Equal("FS.SoftDelete", SoftDeleteQueryFilter.Name);
        Assert.Equal(["Alpha", "Beta", "Gamma"], await db.Products.Select(p => p.Name).OrderBy(n => n).ToListAsync(Ct));
        Assert.Equal(["Alpha", "Beta", "Delta", "Gamma"], await db.Products.IncludeDeleted().Select(p => p.Name).OrderBy(n => n).ToListAsync(Ct));
        Assert.Equal(["Delta"], await db.Products.OnlyDeleted().Select(p => p.Name).ToListAsync(Ct));
        Assert.Equal(5, await db.Products.IgnoreQueryFilters().CountAsync(Ct));

        db.CurrentTenant = 2;
        Assert.Equal(["Epsilon"], await db.Products.IncludeDeleted().Select(p => p.Name).ToListAsync(Ct));
        Assert.Empty(await db.Products.OnlyDeleted().ToListAsync(Ct));
    }

    [Fact]
    public async Task DeleteAsync_soft_deletes_and_stamps_only_the_soft_delete_columns()
    {
        var beta = await _products.GetByIdAsync(2, cancellationToken: Ct);
        beta!.Name = "renamed but deleted";
        _host.Time.Advance(TimeSpan.FromMinutes(5));

        await _products.DeleteAsync(beta, saveChanges: true, Ct);

        var stored = await Stored(2);
        Assert.True(stored.IsDeleted);
        Assert.Equal(TestHost.Start.AddMinutes(5).UtcDateTime, stored.DeletedAt);
        Assert.Equal("alice", stored.DeletedBy);
        Assert.Equal("Beta", stored.Name); // other pending changes are not written by a soft delete
        Assert.Null(await _products.GetByIdAsync(2, cancellationToken: Ct));
        Assert.Equal(DateTimeKind.Utc, beta.DeletedAt!.Value.Kind);
    }

    [Fact]
    public async Task Soft_delete_leaves_a_not_auto_loaded_property_untouched()
    {
        // EF Core 11: a property with IsAutoLoaded = false is not read by queries (IsLoaded false, CLR default value)
        // and is excluded from updates. Soft delete must neither write that placeholder nor a pending edit of it.
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<NotLoadedContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<NotLoadedContext>().WithSoftDelete().Build();
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var seed = scope.ServiceProvider.GetRequiredService<NotLoadedContext>();
            await seed.Database.EnsureCreatedAsync(Ct);
            seed.Notes.AddRange(new Note { Id = 1, Title = "a", Body = "body 1" }, new Note { Id = 2, Title = "b", Body = "body 2" });
            await seed.SaveChangesAsync(Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NotLoadedContext>();
            var notes = await db.Notes.OrderBy(n => n.Id).ToListAsync(Ct);
            Assert.All(notes, n => Assert.Null(n.Body));
            Assert.False(db.Entry(notes[0]).Property(n => n.Body).IsLoaded);

            notes[1].Body = "pending edit";
            db.Notes.RemoveRange(notes);
            await db.SaveChangesAsync(Ct);

            // The tracked, soft-deleted entities are updated again: the not-loaded property is still excluded
            notes[0].Title = "a2";
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NotLoadedContext>();
            var stored = await db.Notes.IgnoreQueryFilters().OrderBy(n => n.Id)
                .Select(n => new { n.Title, n.Body, n.IsDeleted }).ToListAsync(Ct);
            Assert.Equal([("a2", "body 1", true), ("b", "body 2", true)], stored.Select(n => (n.Title, n.Body, n.IsDeleted)));
        }
    }

    public sealed class Note : BaseEntity<int>, ISoftDelete
    {
        public string Title { get; set; } = "";
        public string? Body { get; set; }
        public bool IsDeleted { get; set; }
        public DateTime? DeletedAt { get; set; }
        public string? DeletedBy { get; set; }
    }

    private sealed class NotLoadedContext(DbContextOptions<NotLoadedContext> options) : DbContext(options)
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Note>(b =>
            {
                b.Property(n => n.Id).ValueGeneratedNever();
                b.Property(n => n.Body).Metadata.IsAutoLoaded = false;
                b.Ignore(n => n.DomainEvents);
            });
            modelBuilder.ApplySoftDeleteQueryFilters();
        }
    }

    [Fact]
    public async Task DeleteAsync_by_id_and_BulkDeleteAsync_soft_delete()
    {
        await _products.DeleteAsync(1, saveChanges: true, Ct);
        await _products.BulkDeleteAsync(p => p.Stock >= 0, saveChanges: true, Ct);

        Assert.Equal(0, await _host.FreshContext().Products.CountAsync(Ct));
        Assert.Equal(4, await _host.FreshContext().Products.OnlyDeleted().CountAsync(Ct));
        Assert.All(await _host.FreshContext().Products.OnlyDeleted().ToListAsync(Ct), p => Assert.True(p.IsDeleted));
    }

    [Fact]
    public async Task HardDeleteAsync_removes_the_row_and_only_bypasses_the_next_save()
    {
        var alpha = await _products.GetByIdAsync(1, cancellationToken: Ct);
        await _products.HardDeleteAsync(alpha!, saveChanges: true, Ct);
        await _products.HardDeleteAsync(3, saveChanges: true, Ct);
        await _products.HardDeleteAsync(999, saveChanges: true, Ct);

        Assert.False(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 1 || p.Id == 3, Ct));

        await _products.DeleteAsync(2, saveChanges: true, Ct);
        Assert.True((await Stored(2)).IsDeleted); // soft again
    }

    [Fact]
    public async Task HardDeleteAsync_by_id_finds_soft_deleted_rows()
    {
        await _products.DeleteAsync(1, saveChanges: true, Ct);

        await _products.HardDeleteAsync(1, saveChanges: true, Ct);

        Assert.False(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 1, Ct));
    }

    [Fact]
    public async Task HardDeleteAsync_without_save_is_hard_when_the_unit_of_work_saves()
    {
        var alpha = await _products.GetByIdAsync(1, cancellationToken: Ct);

        await _products.HardDeleteAsync(alpha!, cancellationToken: Ct);
        await _host.UnitOfWork.SaveChangesAsync(Ct);

        Assert.False(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 1, Ct));
    }

    [Fact]
    public async Task A_hard_delete_request_covers_only_its_entity_when_saved_with_other_deletes()
    {
        // Regression (data loss): the request was one flag per context, so every delete saved with it was physical
        var hard = await _products.GetByIdAsync(1, cancellationToken: Ct);
        var soft = await _products.GetByIdAsync(2, cancellationToken: Ct);
        await _products.HardDeleteAsync(hard!, cancellationToken: Ct);
        await _products.DeleteAsync(soft!, cancellationToken: Ct);
        await _products.SaveChangesAsync(Ct);

        Assert.False(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 1, Ct));
        var stored = await Stored(2);
        Assert.Equal((true, "alice"), (stored.IsDeleted, stored.DeletedBy));
    }

    [Fact]
    public async Task After_a_failed_save_the_retry_hard_deletes_only_the_requested_entity()
    {
        // The request survives a failed save (a retry still hard deletes), but only for its own entity: a delete made
        // after the failure is soft
        var alpha = await _products.GetByIdAsync(1, cancellationToken: Ct);
        await _products.HardDeleteAsync(alpha!, cancellationToken: Ct);
        var duplicate = new Product { Id = 3, Name = "duplicate key" }; // Gamma is stored with id 3
        _host.Db.Products.Add(duplicate);
        await Assert.ThrowsAsync<DbUpdateException>(() => _products.SaveChangesAsync(Ct));

        _host.Db.Entry(duplicate).State = EntityState.Detached;
        var beta = await _products.GetByIdAsync(2, cancellationToken: Ct);
        await _products.DeleteAsync(beta!, cancellationToken: Ct);
        await _products.SaveChangesAsync(Ct);

        Assert.False(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 1, Ct));
        Assert.True((await Stored(2)).IsDeleted);

        // Consumed by the successful save
        await _products.DeleteAsync((await _products.GetByIdAsync(3, cancellationToken: Ct))!, saveChanges: true, Ct);
        Assert.True((await Stored(3)).IsDeleted);
    }

    [Fact]
    public async Task Hard_delete_bypass_is_per_context_instance()
    {
        var other = _host.FreshContext();
        var otherProducts = new FS.EntityFramework.Library.Repositories.BaseRepository<Product, int>(other);
        var alpha = await _products.GetByIdAsync(1, cancellationToken: Ct);
        var gamma = await otherProducts.GetByIdAsync(3, cancellationToken: Ct);

        await _products.HardDeleteAsync(alpha!, cancellationToken: Ct); // bypass armed on the default context only
        await otherProducts.DeleteAsync(gamma!, saveChanges: true, Ct);
        await _products.SaveChangesAsync(Ct);

        Assert.True((await Stored(3)).IsDeleted);
        Assert.False(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 1, Ct));
    }

    [Fact]
    public async Task HardDeleteAsync_without_the_audit_interceptor_resets_the_bypass_itself()
    {
        using var host = TestHost.Build();
        Seed.Products(host.Db);
        var products = host.UnitOfWork.GetRepository<Product, int>();

        await products.HardDeleteAsync(1, saveChanges: true, Ct);

        Assert.False(await host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 1, Ct));
    }

    [Fact]
    public async Task RestoreAsync_by_id_restores_own_tenant_rows_only()
    {
        var db = _host.Db;
        db.Products.Add(new Product { Id = 6, Name = "Zeta", Tenant = 2, IsDeleted = true });
        await db.SaveChangesAsync(Ct);

        await _products.RestoreAsync(6, saveChanges: true, Ct); // tenant 2: invisible, nothing happens
        await _products.RestoreAsync(4, saveChanges: true, Ct);
        await _products.RestoreAsync(12345, saveChanges: true, Ct);

        Assert.True((await Stored(6)).IsDeleted);
        var delta = await Stored(4);
        Assert.False(delta.IsDeleted);
        Assert.Null(delta.DeletedAt);
        Assert.Null(delta.DeletedBy);
        Assert.Equal("alice", delta.UpdatedBy);
    }

    [Fact]
    public async Task RestoreAsync_entity_clears_the_soft_delete_columns()
    {
        await _products.DeleteAsync(1, saveChanges: true, Ct);
        var alpha = await _host.Db.Products.OnlyDeleted().SingleAsync(p => p.Id == 1, Ct);

        await _products.RestoreAsync(alpha, cancellationToken: Ct);
        Assert.Equal(EntityState.Modified, _host.Db.Entry(alpha).State);
        await _products.SaveChangesAsync(Ct);

        Assert.False((await Stored(1)).IsDeleted);
    }

    [Fact]
    public async Task Derived_types_are_filtered_through_the_hierarchy_root()
    {
        var db = _host.Db;
        db.Animals.AddRange(new Dog { Name = "rex" }, new Dog { Name = "old", IsDeleted = true }, new Cat { Name = "tom" },
            new Cat { Name = "other-tenant", Tenant = 2 });
        await db.SaveChangesAsync(Ct);

        Assert.Empty(db.Model.FindEntityType(typeof(Dog))!.GetDeclaredQueryFilters());
        Assert.Equal(["rex"], await db.Set<Dog>().Select(d => d.Name).ToListAsync(Ct));
        Assert.Equal(["old", "rex", "tom"], await db.Animals.IncludeDeleted().Select(a => a.Name).OrderBy(n => n).ToListAsync(Ct));

        var tom = await db.Set<Cat>().SingleAsync(Ct);
        db.Remove(tom);
        await db.SaveChangesAsync(Ct);
        Assert.Equal(["old", "tom"], await _host.FreshContext().Animals.OnlyDeleted().Select(a => a.Name).OrderBy(n => n).ToListAsync(Ct));
    }

    [Fact]
    public async Task Soft_deleting_an_aggregate_keeps_its_owned_and_complex_values()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("alice"));
        DomainRepositoryTests.SeedOrders(host.FreshContext());
        var db = host.Db;
        var order = await db.Orders.SingleAsync(o => o.Number == "A-1", Ct);
        order.BillingAddress = new Address("Bill St", "Ankara");
        await db.SaveChangesAsync(Ct);

        db.Orders.Remove(order);
        await db.SaveChangesAsync(Ct);

        var stored = await host.FreshContext().Orders.IncludeDeleted().AsNoTracking().SingleAsync(o => o.Number == "A-1", Ct);
        Assert.True(stored.IsDeleted);
        Assert.Equal(new Address("Main St", "Izmir"), stored.ShippingAddress);
        Assert.Equal(new Address("Bill St", "Ankara"), stored.BillingAddress);
    }

    [Fact]
    public void Anonymous_filter_before_the_soft_delete_filter_fails_with_a_fix_hint()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        using var db = new AnonymousFilterFirstContext(new DbContextOptionsBuilder<AnonymousFilterFirstContext>().UseSqlite(connection).Options);

        var ex = Assert.Throws<InvalidOperationException>(() => db.Model);

        Assert.Contains("'TenantNote' already has an anonymous query filter", ex.Message);
        Assert.Contains("HasQueryFilter(\"Tenant\", e => ...)", ex.Message);
    }

    [Fact]
    public void Anonymous_filter_after_the_soft_delete_filter_is_rejected_by_EF_Core()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        using var db = new AnonymousFilterAfterContext(new DbContextOptionsBuilder<AnonymousFilterAfterContext>().UseSqlite(connection).Options);

        var ex = Assert.Throws<InvalidOperationException>(() => db.Model);

        Assert.Contains("anonymous and named query filters", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Soft_deletable_type_under_a_non_soft_deletable_root_is_rejected()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        using var db = new BadHierarchyContext(new DbContextOptionsBuilder<BadHierarchyContext>().UseSqlite(connection).Options);

        var ex = Assert.Throws<InvalidOperationException>(() => db.Model);

        Assert.StartsWith("Entity type 'Car' implements ISoftDelete, but its root entity type 'Vehicle' does not.", ex.Message);
    }

    [Fact]
    public void Owned_types_and_unmapped_IsDeleted_properties_are_skipped()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        using var db = new SkippedSoftDeleteContext(new DbContextOptionsBuilder<SkippedSoftDeleteContext>().UseSqlite(connection).Options);

        Assert.All(db.Model.GetEntityTypes(), e => Assert.Empty(e.GetDeclaredQueryFilters()));
        Assert.Throws<ArgumentNullException>(() => ((ModelBuilder)null!).ApplySoftDeleteQueryFilters());
    }

    [Fact]
    public async Task WithSoftDelete_applies_the_filter_to_FSDbContext_models()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<FsTestDbContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<FsTestDbContext>().WithSoftDelete().WithDetailedLogging().WithAudit().UsingStaticUser("bob").Build();
        services.Configure<DbContextLoggerOptions>(o => o.MinimumLevel = Microsoft.Extensions.Logging.LogLevel.None);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FsTestDbContext>();
        db.Database.EnsureCreated();
        db.Notes.AddRange(new TenantNote { Text = "keep" }, new TenantNote { Text = "drop" });
        await db.SaveChangesAsync(Ct);

        db.Notes.Remove(await db.Notes.SingleAsync(n => n.Text == "drop", Ct));
        await db.SaveChangesAsync(Ct);

        Assert.Equal([SoftDeleteQueryFilter.Name], db.Model.FindEntityType(typeof(TenantNote))!.GetDeclaredQueryFilters().Select(f => f.Key));
        Assert.Equal(["keep"], await db.Notes.Select(n => n.Text).ToListAsync(Ct));
        Assert.Equal("bob", (await db.Notes.OnlyDeleted().SingleAsync(Ct)).DeletedBy);
    }

    [Fact]
    public void FSDbContext_applies_the_soft_delete_configuration_once()
    {
        // Regression: OnModelCreating ran ISoftDeleteConfiguration directly and again through ISoftDeleteSetup
        using var connection = new SqliteConnection("DataSource=:memory:");
        var counting = new CountingSoftDeleteConfiguration();
        var services = new ServiceCollection();
        // no service provider caching: this test needs its own model build, not one cached by another test
        services.AddDbContext<FsTestDbContext>(o => o.UseSqlite(connection).EnableServiceProviderCaching(false));
        services.AddFSEntityFramework<FsTestDbContext>().WithSoftDelete().Build();
        services.AddSingleton<ISoftDeleteConfiguration>(counting);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var model = scope.ServiceProvider.GetRequiredService<FsTestDbContext>().Model;

        Assert.Equal(1, counting.Calls);
        Assert.Equal([SoftDeleteQueryFilter.Name], model.FindEntityType(typeof(TenantNote))!.GetDeclaredQueryFilters().Select(f => f.Key));
    }

    private sealed class CountingSoftDeleteConfiguration : ISoftDeleteConfiguration
    {
        private readonly SoftDeleteConfiguration _inner = new();
        public int Calls { get; private set; }

        public void Configure(ModelBuilder modelBuilder)
        {
            Calls++;
            _inner.Configure(modelBuilder);
        }
    }

    [Fact]
    public void FSDbContext_without_a_service_provider_applies_no_library_configuration()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        using var db = new PlainFsDbContext(new DbContextOptionsBuilder<PlainFsDbContext>().UseSqlite(connection).Options);

        Assert.Empty(db.Model.FindEntityType(typeof(TenantNote))!.GetDeclaredQueryFilters());
    }
}
