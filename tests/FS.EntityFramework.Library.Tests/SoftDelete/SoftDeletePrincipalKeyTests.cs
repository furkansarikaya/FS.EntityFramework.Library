using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.SoftDelete;

/// <summary>
/// Whether a cascaded <c>ISoftDelete</c> entity belongs to a really deleted principal is decided by comparing key
/// values typed (the key's value comparers), composite keys included.
/// </summary>
public sealed class SoftDeletePrincipalKeyTests : IDisposable
{
    public class Batch
    {
        public DateTime At { get; set; }
        public int No { get; set; }
        public List<BatchItem> Items { get; set; } = [];
    }

    public class BatchItem : ISoftDelete
    {
        public int Id { get; set; }
        public DateTime BatchAt { get; set; }
        public int BatchNo { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
        public DateTime? DeletedAt { get; set; }
        public string? DeletedBy { get; set; }
    }

    public sealed class BatchContext(DbContextOptions<BatchContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Batch>(b =>
            {
                b.HasKey(x => new { x.At, x.No });
                b.HasMany(x => x.Items).WithOne().HasForeignKey(i => new { i.BatchAt, i.BatchNo });
            });
            modelBuilder.Entity<BatchItem>().Property(i => i.Id).ValueGeneratedNever();
            modelBuilder.ApplySoftDeleteQueryFilters();
        }
    }

    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public SoftDeletePrincipalKeyTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task An_orphan_of_a_live_principal_whose_key_is_500_ms_from_a_deleted_one_is_soft_deleted()
    {
        // Regression: keys were compared as invariant text with second precision, so the live batch (t + 500 ms) was
        // taken for the deleted one (t) and its orphan was hard-deleted instead of soft-deleted
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContext<BatchContext>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<BatchContext>().WithSoftDelete().Build();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var t = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        await using (var seed = provider.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<BatchContext>();
            await db.Database.EnsureCreatedAsync(Ct);
            db.AddRange(
                new Batch { At = t, No = 1, Items = [new BatchItem { Id = 1, Name = "a1" }] },
                new Batch { At = t.AddMilliseconds(500), No = 1, Items = [new BatchItem { Id = 2, Name = "b1" }, new BatchItem { Id = 3, Name = "b2" }] });
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BatchContext>();
            var batches = await db.Set<Batch>().Include(b => b.Items).OrderBy(b => b.At).ToListAsync(Ct);
            db.Remove(batches[0]);                                         // plain principal: its item goes with it
            batches[1].Items.Remove(batches[1].Items.Single(i => i.Id == 2)); // orphan of the live batch: soft delete
            await db.SaveChangesAsync(Ct);
        }

        await using var check = provider.CreateAsyncScope();
        var items = await check.ServiceProvider.GetRequiredService<BatchContext>().Set<BatchItem>().IgnoreQueryFilters()
            .OrderBy(i => i.Id).Select(i => new { i.Id, i.IsDeleted }).ToListAsync(Ct);
        Assert.Equal([(2, true), (3, false)], items.Select(i => (i.Id, i.IsDeleted)));
    }
}
