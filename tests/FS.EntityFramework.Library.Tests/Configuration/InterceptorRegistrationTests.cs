using System.Data.Common;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Configuration;

/// <summary>
/// WithInterceptor&lt;T&gt;() attaches the interceptor to the context. Regression: it only registered the service,
/// and the interceptor never ran.
/// </summary>
public sealed class InterceptorRegistrationTests
{
    public sealed class Calls
    {
        private readonly List<string> _entries = [];

        public IReadOnlyList<string> Entries
        {
            get { lock (_entries) return _entries.ToArray(); }
        }

        public void Add(string entry)
        {
            lock (_entries) _entries.Add(entry);
        }
    }

    /// <summary>Records each call with its own instance number and whether audit already ran (CreatedBy set).</summary>
    public sealed class RecordingSaveInterceptor(Calls calls) : SaveChangesInterceptor
    {
        private static int _instances;
        private readonly int _instance = Interlocked.Increment(ref _instances);

        public int Instance => _instance;

        private void Record(string member, DbContext? context) =>
            calls.Add($"{member}:{_instance}:{context?.ChangeTracker.Entries<Product>().All(e => e.Entity.CreatedBy != null)}");

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Record("saving", eventData.Context);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record("saving-async", eventData.Context);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Record("saved-async", eventData.Context);
            return ValueTask.FromResult(result);
        }
    }

    public sealed class CountingCommandInterceptor(Calls calls) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            calls.Add("command");
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Both kinds at once: only allowed as a singleton.</summary>
    public sealed class SaveAndCommandInterceptor : DbCommandInterceptor, ISaveChangesInterceptor;

    private static TestHarness Host(Action<IFSEntityFrameworkBuilder> configure, Action<IServiceCollection>? services = null) =>
        TestHost.Build(b =>
        {
            b.WithAudit().UsingStaticUser("auditor");
            configure(b);
        }, s =>
        {
            s.AddSingleton(new Calls());
            services?.Invoke(s);
        });

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    [InlineData(ServiceLifetime.Singleton)]
    public async Task A_registered_save_interceptor_runs_after_the_library_interceptors(ServiceLifetime lifetime)
    {
        using var host = Host(b => b.WithInterceptor<RecordingSaveInterceptor>(lifetime));
        var calls = host.Services.GetRequiredService<Calls>();

        host.Db.Products.Add(new Product { Name = "p" });
        await host.Db.SaveChangesAsync(Ct);
        host.Db.Products.Add(new Product { Name = "q" });
        host.Db.SaveChanges();

        // "True": audit had already set CreatedBy when the application interceptor ran
        Assert.Equal(["saving-async", "saved-async", "saving"], calls.Entries.Select(e => e.Split(':')[0]));
        Assert.All(calls.Entries, e => Assert.EndsWith(":True", e));
        var instances = calls.Entries.Select(e => e.Split(':')[1]).Distinct().Count();
        Assert.Equal(lifetime == ServiceLifetime.Transient ? 3 : 1, instances);
    }

    [Fact]
    public async Task Scoped_interceptors_come_from_the_scope_that_resolved_the_context()
    {
        using var host = Host(b => b.WithInterceptor<RecordingSaveInterceptor>());
        var calls = host.Services.GetRequiredService<Calls>();

        var first = host.CreateScope();
        var second = host.CreateScope();
        var firstInterceptor = first.ServiceProvider.GetRequiredService<RecordingSaveInterceptor>();
        var secondInterceptor = second.ServiceProvider.GetRequiredService<RecordingSaveInterceptor>();
        var firstDb = first.ServiceProvider.GetRequiredService<TestDbContext>();
        var secondDb = second.ServiceProvider.GetRequiredService<TestDbContext>();
        firstDb.Products.Add(new Product { Name = "a" });
        await firstDb.SaveChangesAsync(Ct);
        secondDb.Products.Add(new Product { Name = "b" });
        await secondDb.SaveChangesAsync(Ct);

        Assert.Equal(
            [$"saving-async:{firstInterceptor.Instance}", $"saved-async:{firstInterceptor.Instance}", $"saving-async:{secondInterceptor.Instance}", $"saved-async:{secondInterceptor.Instance}"],
            calls.Entries.Select(e => string.Join(':', e.Split(':')[..2])));
    }

    [Fact]
    public async Task Singleton_interceptors_of_any_kind_are_attached()
    {
        using var host = Host(b => b.WithInterceptor<CountingCommandInterceptor>(ServiceLifetime.Singleton));
        var calls = host.Services.GetRequiredService<Calls>();

        await host.Db.Products.CountAsync(Ct);

        Assert.Equal(["command"], calls.Entries);
    }

    [Fact]
    public void Scoped_or_transient_interceptors_must_be_save_changes_interceptors_only()
    {
        var builder = new ServiceCollection().AddFSEntityFramework<TestDbContext>();

        var command = Assert.Throws<ArgumentException>(() => builder.WithInterceptor<CountingCommandInterceptor>());
        Assert.Contains("WithInterceptor<CountingCommandInterceptor>(ServiceLifetime.Singleton)", command.Message);
        Assert.Throws<ArgumentException>(() => builder.WithInterceptor<SaveAndCommandInterceptor>(ServiceLifetime.Transient));
        builder.WithInterceptor<SaveAndCommandInterceptor>(ServiceLifetime.Singleton);
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Singleton)]
    public async Task An_interceptor_the_application_also_added_in_AddDbContext_runs_once(ServiceLifetime lifetime)
    {
        var calls = new Calls();
        var own = new RecordingSaveInterceptor(calls);
        using var host = TestHost.Build(
            b => b.WithInterceptor<RecordingSaveInterceptor>(lifetime),
            s =>
            {
                s.AddSingleton(calls);
                s.AddDbContext<TestDbContext>(o => o.AddInterceptors(own)); // added to the same options action chain
            });

        host.Db.Products.Add(new Product { Name = "p" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal([$"saving-async:{own.Instance}", $"saved-async:{own.Instance}"], calls.Entries.Select(e => string.Join(':', e.Split(':')[..2])));
    }

    [Theory]
    [InlineData(typeof(AuditInterceptor), "WithAudit()")]
    [InlineData(typeof(SoftDeleteInterceptor), "WithSoftDelete()")]
    [InlineData(typeof(DomainEventInterceptor), "WithDomainEvents()")]
    [InlineData(typeof(IdGenerationInterceptor), "WithIdGeneration()")]
    [InlineData(null, "part of the library")]
    public void A_library_interceptor_is_rejected_and_its_registration_kept(Type? type, string hint)
    {
        // Regression (m6): WithAudit().WithInterceptor<AuditInterceptor>() replaced the audit factory registration
        // with a plain type registration, and every save then failed to resolve Func<string>
        type ??= typeof(AuditInterceptor).Assembly.GetType("FS.EntityFramework.Library.Interceptors.ScopedSaveChangesInterceptor", throwOnError: true)!;
        var services = new ServiceCollection();
        var builder = services.AddFSEntityFramework<TestDbContext>();
        builder.WithAudit().UsingStaticUser("x");
        var before = services.ToList();
        var method = typeof(ConfigurationExtensions).GetMethod(nameof(ConfigurationExtensions.WithInterceptor))!.MakeGenericMethod(type);

        var error = Assert.IsType<ArgumentException>(Assert.Throws<System.Reflection.TargetInvocationException>(
            () => method.Invoke(null, [builder, ServiceLifetime.Scoped])).InnerException);

        Assert.Contains(hint, error.Message);
        Assert.Equal(before, services);
    }

    [Fact]
    public async Task Audit_still_works_after_a_rejected_registration()
    {
        using var host = TestHost.Build(b =>
        {
            b.WithAudit().UsingStaticUser("x");
            Assert.Throws<ArgumentException>(() => b.WithInterceptor<AuditInterceptor>());
        });

        host.Db.Products.Add(new Product { Name = "p" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal("x", host.FreshContext().Products.Single().CreatedBy);
    }

    [Fact]
    public void Registering_an_application_interceptor_keeps_its_existing_registration_and_lifetime()
    {
        var services = new ServiceCollection();
        var builder = services.AddFSEntityFramework<TestDbContext>();
        services.AddScoped(_ => new CountingInterceptor(new List<string>()));

        builder.WithInterceptor<CountingInterceptor>(ServiceLifetime.Transient).WithInterceptor<CountingInterceptor>();

        var registration = Assert.Single(services, d => d.ServiceType == typeof(CountingInterceptor));
        Assert.NotNull(registration.ImplementationFactory);
        var attachment = Assert.Single(services.Select(d => d.ImplementationInstance).OfType<FSInterceptorRegistration>(),
            r => r.InterceptorType == typeof(CountingInterceptor));
        Assert.Equal(ServiceLifetime.Scoped, attachment.Lifetime);
    }

    [Fact]
    public async Task An_interceptor_registered_with_a_factory_runs_with_its_constructor_arguments()
    {
        // Regression (nit 8): the type registration WithInterceptor<T>() added won over the application's factory, so
        // T was activated by the container and failed (no service for List<string>)
        var calls = new List<string>();
        using var host = TestHost.Build(b => b.WithInterceptor<CountingInterceptor>(),
            s => s.AddScoped(_ => new CountingInterceptor(calls)));

        host.Db.Products.Add(new Product { Name = "p" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["saving"], calls);
    }

    private sealed class CountingInterceptor(List<string> calls) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            calls.Add("saving");
            return ValueTask.FromResult(result);
        }
    }

    private class BaseRecordingContext(DbContextOptions options) : DbContext(options);

    private sealed class DerivedRecordingContext(DbContextOptions<DerivedRecordingContext> options) : BaseRecordingContext(options);

    private sealed class SingletonCommandProbe : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor;

    [Fact]
    public void A_singleton_interceptor_registered_for_a_base_context_type_applies_to_derived_contexts()
    {
        // Nit 8: singletons were matched with ContextType ==, scoped ones with IsInstanceOfType
        var services = new ServiceCollection();
        services.AddDbContext<DerivedRecordingContext>(o => o.UseSqlite("Data Source=:memory:"));
        services.AddFSEntityFramework<DerivedRecordingContext>().Build();
        services.AddSingleton(new FS.EntityFramework.Library.Interceptors.FSInterceptorRegistration(typeof(BaseRecordingContext), typeof(SingletonCommandProbe), ServiceLifetime.Singleton));
        services.AddSingleton<SingletonCommandProbe>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var interceptors = scope.ServiceProvider.GetRequiredService<DerivedRecordingContext>()
            .GetService<IDbContextOptions>().FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()!.Interceptors!;

        Assert.Contains(interceptors, i => i is SingletonCommandProbe);
    }
}
