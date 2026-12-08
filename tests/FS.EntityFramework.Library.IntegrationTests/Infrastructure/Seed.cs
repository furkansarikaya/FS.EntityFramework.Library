namespace FS.EntityFramework.Library.IntegrationTests.Infrastructure;

/// <summary>Deterministic test data. Keys are assigned explicitly so assertions never depend on insert order.</summary>
public static class Seed
{
    public static readonly Guid AlphaExternalId = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    public static readonly Guid BetaExternalId = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    /// <summary>Creation time of seeded rows (UTC: PostgreSQL timestamptz accepts nothing else).</summary>
    public static readonly DateTime CreatedAt = new(2029, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Departments: Hardware(1), Toys(2). Categories: Tools(1, Hardware), Games(2, Toys), Misc(3, no department).
    /// Tenant 1 live: Alpha(1, Tools), beta(2, Games), Gamma(3, Tools), "Sale 50% off"(6), "Sale 500 off"(7).
    /// Tenant 1 soft deleted: Delta(4, Tools). Tenant 2 live: Epsilon(5, Misc).
    /// </summary>
    public static void Items(IntegrationDbContext db)
    {
        var hardware = new Department { Id = 1, Name = "Hardware" };
        var toys = new Department { Id = 2, Name = "Toys" };
        var tools = new Category { Id = 1, Name = "Tools", Department = hardware };
        var games = new Category { Id = 2, Name = "Games", Department = toys };
        var misc = new Category { Id = 3, Name = "Misc" };
        db.AddRange(hardware, toys);
        db.AddRange(tools, games, misc);
        db.Items.AddRange(
            new Item
            {
                Id = 1, Name = "Alpha", Description = "first item", Price = 10.5m, Stock = 5, IsActive = true,
                Status = ItemStatus.Active, ReleasedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ListedAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), ExternalId = AlphaExternalId,
                Category = tools, CreatedAt = CreatedAt
            },
            new Item
            {
                Id = 2, Name = "beta", Description = null, Price = 20m, Stock = 0, IsActive = false,
                Status = ItemStatus.Draft, ExternalId = BetaExternalId, Category = games, CreatedAt = CreatedAt
            },
            new Item
            {
                Id = 3, Name = "Gamma", Description = "", Price = 30.25m, Stock = 10, IsActive = true,
                Status = ItemStatus.Discontinued, ReleasedAt = new DateTime(2030, 2, 1, 0, 0, 0, DateTimeKind.Utc),
                ListedAt = new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), Category = tools, CreatedAt = CreatedAt
            },
            new Item
            {
                Id = 4, Name = "Delta", Description = "deleted", Price = 40m, Stock = 3, IsActive = true,
                Status = ItemStatus.Active, Category = tools, IsDeleted = true,
                DeletedAt = CreatedAt, DeletedBy = "seed", CreatedAt = CreatedAt
            },
            new Item
            {
                Id = 5, Name = "Epsilon", Price = 50m, Stock = 7, Status = ItemStatus.Active, Tenant = 2, Category = misc,
                CreatedAt = CreatedAt
            },
            new Item
            {
                Id = 6, Name = "Sale 50% off", Description = "code_a", Price = 5m, Stock = 1, Status = ItemStatus.Active,
                CreatedAt = CreatedAt
            },
            new Item
            {
                Id = 7, Name = "Sale 500 off", Description = "codeXa", Price = 6m, Stock = 2, Status = ItemStatus.Draft,
                CreatedAt = CreatedAt
            });
    }

    /// <summary>Tenant 1 items with Ids 1..<paramref name="count"/>, named N01, N02, ... (no categories).</summary>
    public static void NumberedItems(IntegrationDbContext db, int count)
    {
        for (var i = 1; i <= count; i++)
            db.Items.Add(new Item { Id = i, Name = $"N{i:00}", Stock = i, Price = i * 1.5m, CreatedAt = CreatedAt });
    }
}
