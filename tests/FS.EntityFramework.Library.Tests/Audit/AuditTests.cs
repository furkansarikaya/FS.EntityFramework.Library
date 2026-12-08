using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Audit;

public sealed class AuditTests
{
    private static async Task<Product> AddAndUpdate(TestHarness host)
    {
        var db = host.Db;
        var product = new Product { Id = 10, Name = "Audited" };
        db.Products.Add(product);
        await db.SaveChangesAsync(Ct);

        host.Time.Advance(TimeSpan.FromHours(1));
        product.Stock = 3;
        await db.SaveChangesAsync(Ct);
        return product;
    }

    private static void AssertStamped(Product product, string? user)
    {
        Assert.Equal(TestHost.Start.UtcDateTime, product.CreatedAt);
        Assert.Equal(DateTimeKind.Utc, product.CreatedAt.Kind);
        Assert.Equal(user, product.CreatedBy);
        Assert.Equal(TestHost.Start.AddHours(1).UtcDateTime, product.UpdatedAt);
        Assert.Equal(DateTimeKind.Utc, product.UpdatedAt!.Value.Kind);
        Assert.Equal(user, product.UpdatedBy);
    }

    [Fact]
    public async Task Explicit_interface_implementations_are_stamped()
    {
        // Regression (M1): the stamps were set by reflection on public properties named CreatedAt/UpdatedAt..., so
        // entities implementing the audit interfaces explicitly were never stamped
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("explicit"));
        var memo = new Memo { Id = 1, Text = "a" };
        host.Db.Add(memo);
        await host.Db.SaveChangesAsync(Ct);
        host.Time.Advance(TimeSpan.FromSeconds(1));
        memo.Text = "b";
        await host.Db.SaveChangesAsync(Ct);

        var stored = await host.FreshContext().Set<Memo>().SingleAsync(Ct);
        Assert.Equal(TestHost.Start.UtcDateTime, stored.Written);
        Assert.Equal("explicit", stored.Author);
        Assert.Equal(TestHost.Start.UtcDateTime.AddSeconds(1), stored.Edited);
        Assert.Equal("explicit", stored.Editor);
    }

    [Fact]
    public async Task UsingStaticUser_stamps_created_and_updated_from_the_TimeProvider()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("alice"));

        var product = await AddAndUpdate(host);

        AssertStamped(product, "alice");
        var stored = await host.FreshContext().Products.AsNoTracking().SingleAsync(p => p.Id == 10, Ct);
        Assert.Equal(TestHost.Start.UtcDateTime, stored.CreatedAt);
        Assert.Equal(TestHost.Start.AddHours(1).UtcDateTime, stored.UpdatedAt);
    }

    [Fact]
    public async Task Timestamps_are_utc_even_when_the_clock_has_a_local_offset()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2030, 1, 2, 8, 4, 5, TimeSpan.FromHours(5)));
        time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("UTC+5", TimeSpan.FromHours(5), "UTC+5", "UTC+5"));
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("alice"), s => s.AddSingleton<TimeProvider>(time));

        host.Db.Products.Add(new Product { Id = 10, Name = "x" });
        await host.Db.SaveChangesAsync(Ct);

        var product = await host.Db.Products.SingleAsync(Ct);
        Assert.Equal(new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc), product.CreatedAt);
        Assert.Equal(DateTimeKind.Utc, product.CreatedAt.Kind);
    }

    [Fact]
    public async Task UsingUserProvider_resolves_the_user_from_the_scope_at_save_time()
    {
        var current = new CurrentUser { Name = "first" };
        using var host = TestHost.Build(b => b.WithAudit().UsingUserProvider(sp => sp.GetRequiredService<CurrentUser>().Name),
            s => s.AddSingleton(current));

        var db = host.Db;
        db.Products.Add(new Product { Id = 10, Name = "x" });
        await db.SaveChangesAsync(Ct);
        current.Name = null;
        db.Products.Add(new Product { Id = 11, Name = "y" });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(["first", null], await db.Products.OrderBy(p => p.Id).Select(p => p.CreatedBy).ToListAsync(Ct));
    }

    [Fact]
    public async Task UsingUserContext_reads_the_registered_user_context()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingUserContext<TestUserContext>(),
            s => s.AddScoped<TestUserContext>());

        var product = await AddAndUpdate(host);

        AssertStamped(product, "context-user");
    }

    [Fact]
    public async Task Obsolete_time_function_overrides_the_TimeProvider()
    {
        var fixedTime = new DateTime(2040, 5, 6, 7, 8, 9, DateTimeKind.Utc);
#pragma warning disable CS0618 // the obsolete overload is under test
        using var host = TestHost.Build(b => b.WithAudit().UsingUserProvider(_ => "legacy", _ => fixedTime));
        using var withoutTime = TestHost.Build(b => b.WithAudit().UsingUserProvider(_ => "legacy", null));
        Assert.Throws<ArgumentNullException>(() =>
            TestHost.Build(b => b.WithAudit().UsingUserProvider(null!, _ => fixedTime)));
#pragma warning restore CS0618
        Assert.Throws<ArgumentNullException>(() => TestHost.Build(b => b.WithAudit().UsingUserProvider(null!)));

        host.Db.Products.Add(new Product { Id = 10, Name = "x" });
        withoutTime.Db.Products.Add(new Product { Id = 10, Name = "x" });
        await host.Db.SaveChangesAsync(Ct);
        await withoutTime.Db.SaveChangesAsync(Ct);

        Assert.Equal(fixedTime, (await host.Db.Products.SingleAsync(Ct)).CreatedAt);
        Assert.Equal("legacy", (await host.Db.Products.SingleAsync(Ct)).CreatedBy);
        Assert.Equal(TestHost.Start.UtcDateTime, (await withoutTime.Db.Products.SingleAsync(Ct)).CreatedAt);
    }

    [Fact]
    public void Sync_SaveChanges_is_audited_too()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("sync"));

        host.Db.Products.Add(new Product { Id = 10, Name = "x" });
        host.Db.SaveChanges();

        Assert.Equal("sync", host.Db.Products.Single().CreatedBy);
    }

    [Fact]
    public async Task Non_auditable_entities_are_left_alone_and_unchanged_entities_are_not_stamped()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("alice"));
        var db = host.Db;
        db.Categories.Add(new Category { Id = 1, Name = "c" });
        db.Products.Add(new Product { Id = 10, Name = "x" });
        await db.SaveChangesAsync(Ct);

        host.Time.Advance(TimeSpan.FromHours(1));
        await db.SaveChangesAsync(Ct);

        Assert.Null((await db.Products.SingleAsync(Ct)).UpdatedAt);
    }

    [Fact]
    public async Task Interceptor_without_clock_or_time_function_uses_the_system_clock()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connection)
            .AddInterceptors(new AuditInterceptor(() => "plain")).Options;
        await using var db = new TestDbContext(options);
        db.Database.EnsureCreated();

        db.Products.Add(new Product { Id = 10, Name = "x" });
        await db.SaveChangesAsync(Ct);

        var product = await db.Products.SingleAsync(Ct);
        Assert.Equal("plain", product.CreatedBy);
        Assert.Equal(DateTimeKind.Utc, product.CreatedAt.Kind);
        Assert.NotEqual(default, product.CreatedAt);
    }

    [Fact]
    public async Task AddGenericUnitOfWorkWithAudit_overloads_register_a_working_interceptor()
    {
        var fixedTime = new DateTime(2041, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal("func", await SaveWith(s => s.AddGenericUnitOfWorkWithAudit<TestDbContext>(_ => "func")));
#pragma warning disable CS0618 // the obsolete overload is under test
        Assert.Equal("func-time", await SaveWith(s => s.AddGenericUnitOfWorkWithAudit<TestDbContext>(_ => "func-time", _ => fixedTime), fixedTime));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddGenericUnitOfWorkWithAudit<TestDbContext>(null!, null));
#pragma warning restore CS0618
        Assert.Equal("context-user", await SaveWith(s => s
            .AddScoped<TestUserContext>()
            .AddGenericUnitOfWorkWithAudit<TestDbContext, TestUserContext>()));
        Assert.Null(await SaveWith(s => s.AddGenericUnitOfWork<TestDbContext>(), audited: false));
    }

    private static async Task<string?> SaveWith(Action<IServiceCollection> register, DateTime? expectedTime = null, bool audited = true)
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var time = new FakeTimeProvider(TestHost.Start);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddDbContext<TestDbContext>((sp, o) =>
        {
            o.UseSqlite(connection);
            if (audited)
                o.AddInterceptors(sp.GetRequiredService<AuditInterceptor>());
        });
        register(services);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreated();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        await unitOfWork.GetRepository<Product, int>().AddAsync(new Product { Id = 10, Name = "x" }, saveChanges: true, Ct);

        var product = await scope.ServiceProvider.GetRequiredService<TestDbContext>().Products.SingleAsync(Ct);
        if (audited)
            Assert.Equal(expectedTime ?? TestHost.Start.UtcDateTime, product.CreatedAt);
        return product.CreatedBy;
    }

    [Fact]
    public async Task Property_lookups_are_cached_per_entity_type_across_contexts()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("alice"));

        for (var i = 1; i <= 3; i++)
        {
            var db = host.FreshContext();
            db.Products.Add(new Product { Id = i, Name = $"p{i}" });
            db.Shipments.Add(new Shipment { Label = $"s{i}" });
            await db.SaveChangesAsync(Ct);
        }

        var products = await host.Db.Products.ToListAsync(Ct);
        var shipments = await host.Db.Shipments.ToListAsync(Ct);
        Assert.All(products, p => Assert.Equal("alice", p.CreatedBy));
        Assert.All(shipments, s => Assert.Equal(TestHost.Start.UtcDateTime, s.CreatedAt));
    }

    public sealed class CurrentUser
    {
        public string? Name { get; set; }
    }

    public sealed class TestUserContext : IUserContext
    {
        public string? CurrentUser => "context-user";
    }
}
