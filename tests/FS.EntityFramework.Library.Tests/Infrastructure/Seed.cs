namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>Deterministic test data. Ids are assigned explicitly so assertions never depend on insert order.</summary>
public static class Seed
{
    public static readonly Guid AlphaExternalId = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    /// <summary>
    /// Tenant 1: Alpha(1), Beta(2), Gamma(3) live, Delta(4) soft deleted. Tenant 2: Epsilon(5) live.
    /// Categories: Tools(1) = Alpha, Gamma, Delta; Toys(2) = Beta.
    /// </summary>
    public static void Products(TestDbContext db)
    {
        var tools = new Category { Id = 1, Name = "Tools" };
        var toys = new Category { Id = 2, Name = "Toys" };
        db.Categories.AddRange(tools, toys);
        db.Products.AddRange(
            new Product
            {
                Id = 1, Name = "Alpha", Description = "first item", Price = 10m, Stock = 5, Views = 100, Rating = 4.5,
                Weight = 1.5f, Rank = 1, IsActive = true, Status = ProductStatus.Active,
                ReleasedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), AvailableFrom = new DateOnly(2030, 1, 1),
                ExternalId = AlphaExternalId, ParentStock = 1, Category = tools
            },
            new Product
            {
                Id = 2, Name = "Beta", Description = null, Price = 20m, Stock = 0, Views = 200, Rating = 3.0,
                Weight = 2.5f, Rank = 2, IsActive = false, Status = ProductStatus.Draft, Category = toys
            },
            new Product
            {
                Id = 3, Name = "Gamma", Description = "", Price = 30.5m, Stock = 10, Views = 300, Rating = 5.0,
                Weight = 3.5f, Rank = 3, IsActive = true, Status = ProductStatus.Discontinued,
                ReleasedAt = new DateTime(2030, 2, 1, 0, 0, 0, DateTimeKind.Utc), AvailableFrom = new DateOnly(2030, 2, 1),
                Category = tools
            },
            new Product
            {
                Id = 4, Name = "Delta", Description = "deleted", Price = 40m, Stock = 3, Views = 400, Rating = 1.0,
                Rank = 4, IsActive = true, Status = ProductStatus.Active, Category = tools, IsDeleted = true
            },
            new Product { Id = 5, Name = "Epsilon", Price = 50m, Stock = 7, Views = 500, Rank = 5, Tenant = 2 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    /// <summary>Tenant 1 products with Ids 1..<paramref name="count"/>, named P01, P02, ... (no categories).</summary>
    public static void NumberedProducts(TestDbContext db, int count)
    {
        for (var i = 1; i <= count; i++)
            db.Products.Add(new Product { Id = i, Name = $"P{i:00}", Stock = i, Views = i * 10, IsActive = i % 2 == 0 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }
}
