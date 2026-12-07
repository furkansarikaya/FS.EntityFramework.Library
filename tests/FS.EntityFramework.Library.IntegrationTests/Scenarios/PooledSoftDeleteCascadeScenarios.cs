using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// Soft delete with loaded dependents on a pooled context, across leases of the same instance (pool size 1): EF Core
/// restores its pool snapshot (Immediate cascade timing) on every lease after the first, so the library must defer
/// cascades again on each lease. Seed: Binders 1 and 2, each with Sheets (each with a soft-deletable Comment) and
/// Bookmarks (optional FK).
/// </summary>
public abstract class PooledSoftDeleteCascadeScenarios(DatabaseServer server) : ProviderTest(server)
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await SeedAsync(db =>
        {
            foreach (var id in new[] { 1, 2 })
            {
                db.Binders.Add(new Binder
                {
                    Id = id, Name = $"binder{id}",
                    Sheets =
                    [
                        new Sheet { Id = id * 10, Title = "a", Comments = [new SheetComment { Id = id * 100, Text = "x" }] },
                        new Sheet { Id = id * 10 + 1, Title = "b", Comments = [new SheetComment { Id = id * 100 + 10, Text = "y" }] }
                    ],
                    Bookmarks = [new Bookmark { Id = id * 1000, Label = "p" }, new Bookmark { Id = id * 1000 + 1, Label = "q" }]
                });
            }
        });
    }

    private ServiceProvider PooledProvider(bool factory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(IntegrationHost.Start));
        if (factory)
            services.AddPooledDbContextFactory<IntegrationDbContext>(o => Server.UseProvider(o, ConnectionString), poolSize: 1);
        else
            services.AddDbContextPool<IntegrationDbContext>(o => Server.UseProvider(o, ConnectionString), poolSize: 1);
        services.AddFSEntityFramework<IntegrationDbContext>().WithAudit().UsingStaticUser("alice").WithSoftDelete().Build();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>"binder soft-deleted | sheets | live comments | bookmark keys" for one binder.</summary>
    private async Task<string> Stored(int id)
    {
        await using var db = NewContext();
        var binder = await db.Binders.IgnoreQueryFilters().SingleAsync(b => b.Id == id, Ct);
        var sheets = await db.Sheets.Where(s => s.BinderId == id).OrderBy(s => s.Id).Select(s => s.Id).ToArrayAsync(Ct);
        var comments = await db.SheetComments.IgnoreQueryFilters().Where(c => sheets.Contains(c.SheetId) && !c.IsDeleted)
            .OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync(Ct);
        var bookmarks = await db.Bookmarks.Where(k => k.Id / 1000 == id).OrderBy(k => k.Id).Select(k => k.BinderId).ToArrayAsync(Ct);
        return $"{binder.IsDeleted} | {string.Join(",", sheets)} | {string.Join(",", comments)} | " +
               string.Join(",", bookmarks.Select(k => k?.ToString() ?? "null"));
    }

    private static async Task<(CascadeTiming, CascadeTiming, EntityState)> SoftDeleteWithLoadedChildren(IntegrationDbContext db, int id)
    {
        var binder = await db.Binders.Include(b => b.Sheets).ThenInclude(s => s.Comments).Include(b => b.Bookmarks)
            .SingleAsync(b => b.Id == id, Ct);
        db.Binders.Remove(binder);
        var sheetState = db.Entry(binder.Sheets[0]).State;
        await db.SaveChangesAsync(Ct);
        return (db.ChangeTracker.CascadeDeleteTiming, db.ChangeTracker.DeleteOrphansTiming, sheetState);
    }

    [Theory]
    [InlineData(false)] // AddDbContextPool, leased through DI scopes
    [InlineData(true)]  // AddPooledDbContextFactory
    public async Task Every_lease_of_a_pooled_context_keeps_loaded_dependents_of_a_soft_deleted_principal(bool factory)
    {
        await using var provider = PooledProvider(factory);
        var expected = (CascadeTiming.OnSaveChanges, CascadeTiming.OnSaveChanges, EntityState.Unchanged);
        IntegrationDbContext? first = null;

        foreach (var id in new[] { 1, 2 })
        {
            await using var scope = provider.CreateAsyncScope();
            await using var lease = factory
                ? await scope.ServiceProvider.GetRequiredService<IDbContextFactory<IntegrationDbContext>>().CreateDbContextAsync(Ct)
                : null;
            var db = lease ?? scope.ServiceProvider.GetRequiredService<IntegrationDbContext>();
            if (first == null)
                first = db;
            else
                Assert.Same(first, db); // really the second lease of the same pooled instance

            Assert.Equal(expected, await SoftDeleteWithLoadedChildren(db, id));
        }

        Assert.Equal("True | 10,11 | 100,110 | 1,1", await Stored(1));
        Assert.Equal("True | 20,21 | 200,210 | 2,2", await Stored(2));
    }
}

public sealed class PostgresPooledSoftDeleteCascadeTests(DatabaseServers servers) : PooledSoftDeleteCascadeScenarios(servers.Postgres);

public sealed class SqlServerPooledSoftDeleteCascadeTests(DatabaseServers servers) : PooledSoftDeleteCascadeScenarios(servers.SqlServer);
