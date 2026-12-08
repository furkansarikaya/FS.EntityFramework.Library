using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.GuidV7.EntityFramework;
using FS.EntityFramework.Library.UlidGenerator.EntityFramework;
using FS.EntityFramework.Library.Tests.Domain;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>
/// The DbContext used by almost every test. Its model never depends on per-test state (EF Core caches the model per
/// context type and internal service provider): the tenant filter reads <see cref="CurrentTenant"/>, which EF Core
/// turns into a query parameter per context instance.
/// </summary>
public class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    public int CurrentTenant { get; set; } = 1;

    public DbSet<Vault> Vaults => Set<Vault>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> OrderLines => Set<OrderLine>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<Shipment> Shipments => Set<Shipment>();
    public DbSet<Parcel> Parcels => Set<Parcel>();
    public DbSet<Gadget> Gadgets => Set<Gadget>();
    public DbSet<Animal> Animals => Set<Animal>();
    public DbSet<Warehouse> Warehouses => Set<Warehouse>();
    public DbSet<ProductReview> ProductReviews => Set<ProductReview>();
    public DbSet<TrailRecord> TrailRecords => Set<TrailRecord>();
    public DbSet<LedgerAccount> LedgerAccounts => Set<LedgerAccount>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Product>(b =>
        {
            b.HasQueryFilter("Tenant", p => p.Tenant == CurrentTenant);
            b.HasOne(p => p.Category).WithMany(c => c.Products).HasForeignKey(p => p.CategoryId);
        });

        modelBuilder.Entity<Order>(b =>
        {
            b.HasQueryFilter("Tenant", o => o.Tenant == CurrentTenant);
            b.OwnsOne(o => o.ShippingAddress);
            b.ComplexProperty(o => o.BillingAddress, address => address.Property(a => a.City).ExcludeFromFiltering());
            b.HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
            b.HasMany(o => o.Notes).WithOne().HasForeignKey(n => n.OrderId);
            b.HasMany(o => o.Comments).WithOne().HasForeignKey(c => c.OrderId);
            b.HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId);
            b.Ignore(o => o.DomainEvents);
        });
        modelBuilder.Entity<Customer>().Property(customer => customer.PasswordHash).ExcludeFromFiltering();
        modelBuilder.Entity<Vault>().Property(v => v.Secret).ExcludeFromFiltering();
        modelBuilder.Entity<Customer>().Property<string?>("ShadowSecret").ExcludeFromFiltering();
        modelBuilder.Entity<OrderLine>().HasMany(l => l.Tags).WithOne().HasForeignKey(t => t.OrderLineId);
        modelBuilder.Entity<LineTag>();
        modelBuilder.Entity<OrderLine>().HasMany(l => l.Remarks).WithOne().HasForeignKey(r => r.OrderLineId);
        modelBuilder.Entity<ProductReview>().HasOne<Product>().WithMany().HasForeignKey(r => r.ProductId);

        modelBuilder.Entity<Animal>().HasQueryFilter("Tenant", a => a.Tenant == CurrentTenant);
        modelBuilder.Entity<Dog>();
        modelBuilder.Entity<Cat>();

        modelBuilder.Entity<Parcel>().ConfigureAsGuidV7(p => p.Id);
        modelBuilder.Entity<Widget>().ConfigureAsUlid(w => w.Id);
        modelBuilder.Entity<GadgetPart>();
        modelBuilder.Entity<Memo>();
        modelBuilder.Entity<Trip>(b =>
        {
            b.Property(t => t.Id).ValueGeneratedNever();
            b.OwnsMany(t => t.Legs, l =>
            {
                l.WithOwner().HasForeignKey("TripId");
                l.HasKey(x => x.Id);
                l.Property(x => x.Id).ValueGeneratedNever();
            });
        });
        modelBuilder.Entity<SecretDerived>().Property(e => e.Id).ValueGeneratedNever();
        modelBuilder.Entity<Route>(b =>
        {
            b.Property(r => r.Id).ValueGeneratedNever();
            b.OwnsMany(r => r.Stops, s =>
            {
                s.WithOwner().HasForeignKey("RouteId");
                s.HasKey("RouteId", nameof(RouteStop.No));
                s.Property(x => x.No).ValueGeneratedNever();
            });
            b.OwnsOne(r => r.Secret);
            b.ComplexProperty(r => r.Hq);
        });
        modelBuilder.Entity<TrailRecord>(b =>
        {
            b.HasKey(r => new { r.Region, r.Number });
            b.Property(nameof(TrailRecord.Hidden)).ExcludeFromAuditTrail(); // non-generic builder
            b.Property(r => r.Code).HasConversion(c => c.Value, v => new TrailCode(v));
        });

        modelBuilder.Entity<LedgerAccount>().OwnsOne(a => a.Limit);
        modelBuilder.Entity<SavingsLedgerAccount>();
        modelBuilder.Entity<OrderNote>().HasOne<Warehouse>().WithMany().HasForeignKey("WarehouseId").IsRequired(false); // reference to another aggregate
        modelBuilder.Entity<DvTagged>().HasMany(t => t.Labels).WithMany(l => l.Items);
        modelBuilder.Entity<LoopNode>().HasOne(n => n.Next).WithMany(n => n.Previous).HasForeignKey(n => n.NextId);

        // Library model conventions under test
        modelBuilder.ConfigureUlidEntities();
        modelBuilder.ApplySoftDeleteQueryFilters();
        modelBuilder.ApplyAuditTrail();
    }
}
