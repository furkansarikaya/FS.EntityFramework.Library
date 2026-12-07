using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.GuidV7.EntityFramework;
using FS.EntityFramework.Library.Outbox;
using FS.EntityFramework.Library.UlidGenerator.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FS.EntityFramework.Library.IntegrationTests.Infrastructure;

/// <summary>
/// The DbContext of every integration test. Its model never depends on per-test state: the tenant filter reads
/// <see cref="CurrentTenant"/>, which EF Core turns into a query parameter per context instance. The only
/// provider-dependent mapping is the native row version of <see cref="Ticket"/>.
/// </summary>
public class IntegrationDbContext(DbContextOptions<IntegrationDbContext> options) : DbContext(options)
{
    /// <summary>Shadow property holding the provider's native row version of <see cref="Ticket"/>.</summary>
    public const string RowVersion = "RowVersion";

    public int CurrentTenant { get; set; } = 1;

    public DbSet<Department> Departments => Set<Department>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Item> Items => Set<Item>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> OrderLines => Set<OrderLine>();
    public DbSet<OrderNote> OrderNotes => Set<OrderNote>();
    public DbSet<Parcel> Parcels => Set<Parcel>();
    public DbSet<Gadget> Gadgets => Set<Gadget>();
    public DbSet<LogEntry> LogEntries => Set<LogEntry>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<Binder> Binders => Set<Binder>();
    public DbSet<Sheet> Sheets => Set<Sheet>();
    public DbSet<SheetComment> SheetComments => Set<SheetComment>();
    public DbSet<Bookmark> Bookmarks => Set<Bookmark>();
    public DbSet<Shift> Shifts => Set<Shift>();
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Department>().Property(d => d.Id).ValueGeneratedNever();
        modelBuilder.Entity<Category>(b =>
        {
            b.Property(c => c.Id).ValueGeneratedNever();
            b.HasOne(c => c.Department).WithMany().HasForeignKey(c => c.DepartmentId);
        });

        modelBuilder.Entity<Item>(b =>
        {
            b.Property(i => i.Id).ValueGeneratedNever();
            b.Property(i => i.Price).HasPrecision(18, 4);
            b.HasQueryFilter("Tenant", i => i.Tenant == CurrentTenant);
            b.HasOne(i => i.Category).WithMany(c => c.Items).HasForeignKey(i => i.CategoryId);
        });

        modelBuilder.Entity<Order>(b =>
        {
            b.Property(o => o.Version).IsConcurrencyToken();
            b.HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
            b.HasMany(o => o.Notes).WithOne().HasForeignKey(n => n.OrderId);
            b.Ignore(o => o.DomainEvents);
        });

        modelBuilder.Entity<Binder>(b =>
        {
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasMany(x => x.Sheets).WithOne().HasForeignKey(s => s.BinderId);       // required: cascade
            b.HasMany(x => x.Bookmarks).WithOne().HasForeignKey(k => k.BinderId);    // optional: client set null
        });
        modelBuilder.Entity<Sheet>(b =>
        {
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasMany(x => x.Comments).WithOne().HasForeignKey(c => c.SheetId);
        });
        modelBuilder.Entity<SheetComment>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<Bookmark>().Property(x => x.Id).ValueGeneratedNever();

        modelBuilder.Entity<Shift>(b =>
        {
            b.Property(x => x.Id).ValueGeneratedNever();
            if (Database.IsNpgsql())
                b.Property(x => x.StartsAt).HasColumnType("timestamp without time zone");
        });

        modelBuilder.Entity<Parcel>().ConfigureAsGuidV7(p => p.Id);
        modelBuilder.Entity<LogEntry>().Property(l => l.Id).ValueGeneratedNever();

        modelBuilder.Entity<Ticket>(b =>
        {
            b.Property(t => t.Id).ValueGeneratedNever();
            if (Database.IsNpgsql())
                b.Property<uint>(RowVersion).IsRowVersion(); // PostgreSQL system column xmin
            else
                b.Property<byte[]>(RowVersion).IsRowVersion(); // SQL Server rowversion
        });

        modelBuilder.Entity<Account>(b =>
        {
            b.Property(a => a.Id).ValueGeneratedNever();
            b.Property(a => a.TenantId).HasMaxLength(64);
        });

        // Library model conventions under test
        modelBuilder.ConfigureUlidEntities();
        modelBuilder.ApplyTenantQueryFilters(this);
        modelBuilder.ApplySoftDeleteQueryFilters();
        modelBuilder.ApplyAuditTrail();
        modelBuilder.ApplyOutbox();
    }

    /// <summary>
    /// One batch that deletes every row of every table, dependents first (computed from the model's foreign keys).
    /// Each test starts with it, so tests of one class share a database but never its data.
    /// </summary>
    public string BuildResetSql()
    {
        var sql = this.GetService<ISqlGenerationHelper>();
        var tables = Model.GetEntityTypes()
            .Where(e => e.GetTableName() != null && !e.IsOwned())
            .GroupBy(e => e.GetTableName()!)
            .ToDictionary(g => g.Key, g => g.SelectMany(e => e.GetForeignKeys())
                .Select(fk => fk.PrincipalEntityType.GetTableName()!)
                .Where(principal => principal != g.Key)
                .ToHashSet());

        var ordered = new List<string>();
        while (tables.Count > 0)
        {
            // A table can be emptied once no remaining table references it
            var next = tables.Keys.Where(t => !tables.Any(other => other.Key != t && other.Value.Contains(t)))
                .Order(StringComparer.Ordinal)
                .First();
            ordered.Add(next);
            tables.Remove(next);
        }

        return string.Concat(ordered.Select(t => $"DELETE FROM {sql.DelimitIdentifier(t)};"));
    }
}
