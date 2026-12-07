using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Configuration;

/// <summary>
/// <c>AddDbContext&lt;TContext, TImplementation&gt;()</c> and <c>AddDbContextPool&lt;TContext, TImplementation&gt;()</c>:
/// EF Core builds <c>DbContextOptions&lt;TImplementation&gt;</c>, so the library must configure those options.
/// </summary>
public sealed class ServiceImplementationRegistrationTests : IDisposable
{
    public class Note : BaseEntity<int>, ISoftDelete
    {
        public string Text { get; set; } = string.Empty;
        public List<NoteLine> Lines { get; set; } = [];
        public bool IsDeleted { get; set; }
        public DateTime? DeletedAt { get; set; }
        public string? DeletedBy { get; set; }
    }

    public class NoteLine : BaseEntity<int>
    {
        public int NoteId { get; set; }
    }

    public class SplitContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Note>().HasMany(n => n.Lines).WithOne().HasForeignKey(l => l.NoteId);
            modelBuilder.ApplySoftDeleteQueryFilters();
        }
    }

    public sealed class SplitImplementation(DbContextOptions<SplitImplementation> options) : SplitContext(options);

    public sealed class OtherImplementation(DbContextOptions<OtherImplementation> options) : SplitContext(options);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public ServiceImplementationRegistrationTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    public enum Style { AddDbContext, AddDbContextPool }

    private ServiceProvider Provider(Style style)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        if (style == Style.AddDbContext)
            services.AddDbContext<SplitContext, SplitImplementation>(o => o.UseSqlite(_connection));
        else
            services.AddDbContextPool<SplitContext, SplitImplementation>(o => o.UseSqlite(_connection), poolSize: 1);
        services.AddFSEntityFramework<SplitContext>().WithAudit().UsingStaticUser("alice").WithSoftDelete().Build();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Theory]
    [InlineData(Style.AddDbContext)]
    [InlineData(Style.AddDbContextPool)]
    public async Task The_library_applies_to_contexts_registered_with_an_implementation_type(Style style)
    {
        // Regression: Build() configured DbContextOptions<SplitContext>, which EF Core never builds here, so the library
        // silently did not run: no audit, and a soft delete became a physical delete
        await using var provider = Provider(style);
        await using (var seed = provider.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<SplitContext>();
            await db.Database.EnsureCreatedAsync(Ct);
            db.Set<Note>().AddRange(Enumerable.Range(1, 3).Select(i => new Note { Id = i, Text = $"n{i}", Lines = [new NoteLine { Id = i }] }));
            await db.SaveChangesAsync(Ct);
        }

        for (var id = 1; id <= 3; id++) // pooled: three leases of the same instance
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SplitContext>();
            Assert.Same(db, scope.ServiceProvider.GetRequiredService<SplitImplementation>());
            Assert.Equal((CascadeTiming.OnSaveChanges, CascadeTiming.OnSaveChanges),
                (db.ChangeTracker.CascadeDeleteTiming, db.ChangeTracker.DeleteOrphansTiming));

            var note = await db.Set<Note>().Include(n => n.Lines).SingleAsync(n => n.Id == id, Ct);
            db.Remove(note);
            await db.SaveChangesAsync(Ct);
        }

        await using var check = provider.CreateAsyncScope();
        var fresh = check.ServiceProvider.GetRequiredService<SplitContext>();
        var notes = await fresh.Set<Note>().IgnoreQueryFilters().OrderBy(n => n.Id).ToListAsync(Ct);
        Assert.Equal(3, notes.Count);
        Assert.All(notes, n => Assert.Equal((true, "alice"), (n.IsDeleted, n.DeletedBy)));
        Assert.Equal(3, await fresh.Set<NoteLine>().CountAsync(Ct));
    }

    public sealed class SplitFactory(DbContextOptions<SplitImplementation> options) : IDbContextFactory<SplitImplementation>
    {
        public SplitImplementation CreateDbContext() => new(options);
    }

    [Fact]
    public async Task The_library_applies_to_contexts_from_a_factory_type_registered_with_AddDbContextFactory()
    {
        // The factory equivalent: AddDbContextFactory<TContext, TFactory>() builds DbContextOptions<TContext>
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContextFactory<SplitImplementation, SplitFactory>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<SplitImplementation>().WithAudit().UsingStaticUser("alice").WithSoftDelete().Build();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var factory = provider.GetRequiredService<IDbContextFactory<SplitImplementation>>();

        await using (var db = await factory.CreateDbContextAsync(Ct))
        {
            await db.Database.EnsureCreatedAsync(Ct);
            db.Add(new Note { Id = 1, Text = "n", Lines = [new NoteLine { Id = 1 }] });
            await db.SaveChangesAsync(Ct);
            db.Remove(await db.Set<Note>().Include(n => n.Lines).SingleAsync(Ct));
            await db.SaveChangesAsync(Ct);
        }

        await using var check = await factory.CreateDbContextAsync(Ct);
        var note = await check.Set<Note>().IgnoreQueryFilters().SingleAsync(Ct);
        Assert.Equal((true, "alice"), (note.IsDeleted, note.DeletedBy));
        Assert.Equal(1, await check.Set<NoteLine>().CountAsync(Ct));
    }

    [Fact]
    public void Several_implementation_types_for_one_context_type_are_refused_at_Build()
    {
        var services = new ServiceCollection();
        services.AddDbContext<SplitContext, SplitImplementation>(o => o.UseSqlite(_connection));
        services.AddDbContext<SplitContext, OtherImplementation>(o => o.UseSqlite(_connection));

        var error = Assert.Throws<InvalidOperationException>(() => services.AddFSEntityFramework<SplitContext>().WithSoftDelete().Build());

        Assert.Contains("SplitImplementation", error.Message);
        Assert.Contains("OtherImplementation", error.Message);
    }
}
