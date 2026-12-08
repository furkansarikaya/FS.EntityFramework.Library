using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Repositories;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Repositories;

public sealed class BaseRepositoryCrudTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build();
    private readonly IRepository<Product, int> _products;
    private readonly IRepository<Category, int> _categories;

    public BaseRepositoryCrudTests()
    {
        Seed.Products(_host.Db);
        _products = _host.UnitOfWork.GetRepository<Product, int>();
        _categories = _host.UnitOfWork.GetRepository<Category, int>();
    }

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task AddAsync_without_save_only_tracks_the_entity()
    {
        var product = new Product { Name = "New" };

        var returned = await _products.AddAsync(product, cancellationToken: Ct);

        Assert.Same(product, returned);
        Assert.Equal(EntityState.Added, _host.Db.Entry(product).State);
        Assert.False(await _host.FreshContext().Products.AnyAsync(p => p.Name == "New", Ct));

        Assert.Equal(1, await _products.SaveChangesAsync(Ct));
        Assert.True(product.Id > 5);
        Assert.True(await _host.FreshContext().Products.AnyAsync(p => p.Name == "New", Ct));
    }

    [Fact]
    public async Task AddAsync_with_save_persists_immediately()
    {
        await _products.AddAsync(new Product { Name = "Saved" }, saveChanges: true, Ct);

        Assert.Equal(EntityState.Unchanged, _host.Db.ChangeTracker.Entries<Product>().Single().State);
        Assert.Equal(1, await _host.FreshContext().Products.CountAsync(p => p.Name == "Saved", Ct));
    }

    [Fact]
    public async Task AddAsync_failure_propagates_the_provider_exception()
    {
        // Name is required (non-nullable string): SQLite rejects NULL
        await Assert.ThrowsAsync<DbUpdateException>(() => _products.AddAsync(new Product { Name = null! }, true, Ct));
    }

    [Fact]
    public async Task GetByIdAsync_tracks_by_default_and_can_disable_tracking()
    {
        var tracked = await _products.GetByIdAsync(1, cancellationToken: Ct);
        Assert.NotNull(tracked);
        Assert.Equal("Alpha", tracked.Name);
        Assert.Equal(EntityState.Unchanged, _host.Db.Entry(tracked).State);
        Assert.Null(tracked.Category);

        _host.Db.ChangeTracker.Clear();
        var untracked = await _products.GetByIdAsync(1, disableTracking: true, cancellationToken: Ct);
        Assert.NotNull(untracked);
        Assert.Empty(_host.Db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task GetByIdAsync_loads_includes_and_returns_null_for_missing_deleted_or_foreign_tenant_rows()
    {
        var withCategory = await _products.GetByIdAsync(1, [p => p.Category!], cancellationToken: Ct);
        Assert.Equal("Tools", withCategory!.Category!.Name);

        Assert.Null(await _products.GetByIdAsync(999, cancellationToken: Ct));
        Assert.Null(await _products.GetByIdAsync(4, cancellationToken: Ct)); // soft deleted
        Assert.Null(await _products.GetByIdAsync(5, cancellationToken: Ct)); // tenant 2
    }

    [Fact]
    public async Task GetAllAsync_returns_visible_rows_untracked_with_optional_includes()
    {
        var all = await _products.GetAllAsync(cancellationToken: Ct);
        Assert.Equal(["Alpha", "Beta", "Gamma"], all.Select(p => p.Name).Order());
        Assert.Empty(_host.Db.ChangeTracker.Entries());

        var withCategories = await _products.GetAllAsync([p => p.Category!], cancellationToken: Ct);
        Assert.All(withCategories, p => Assert.NotNull(p.Category));

        var tracked = await _products.GetAllAsync(disableTracking: false, cancellationToken: Ct);
        Assert.Equal(3, tracked.Count);
        Assert.Equal(3, _host.Db.ChangeTracker.Entries<Product>().Count());
    }

    [Fact]
    public async Task UpdateAsync_marks_the_entity_modified_and_saves_on_request()
    {
        var detached = await _products.GetByIdAsync(2, disableTracking: true, cancellationToken: Ct);
        detached!.Name = "Beta v2";

        await _products.UpdateAsync(detached, cancellationToken: Ct);
        Assert.Equal(EntityState.Modified, _host.Db.Entry(detached).State);
        Assert.Equal("Beta", (await _host.FreshContext().Products.SingleAsync(p => p.Id == 2, Ct)).Name);

        await _products.UpdateAsync(detached, saveChanges: true, Ct);
        Assert.Equal("Beta v2", (await _host.FreshContext().Products.SingleAsync(p => p.Id == 2, Ct)).Name);
    }

    [Fact]
    public async Task DeleteAsync_removes_entities_that_are_not_soft_deletable()
    {
        var toys = await _categories.GetByIdAsync(2, cancellationToken: Ct);
        var beta = await _products.GetByIdAsync(2, cancellationToken: Ct);
        beta!.CategoryId = null;
        await _products.SaveChangesAsync(Ct);

        await _categories.DeleteAsync(toys!, cancellationToken: Ct);
        Assert.Equal(EntityState.Deleted, _host.Db.Entry(toys!).State);
        await _categories.SaveChangesAsync(Ct);

        Assert.False(await _host.FreshContext().Categories.AnyAsync(c => c.Id == 2, Ct));
    }

    [Fact]
    public async Task DeleteAsync_by_id_deletes_and_ignores_unknown_ids()
    {
        var db = _host.Db;
        db.Categories.Add(new Category { Id = 10, Name = "Empty" });
        await db.SaveChangesAsync(Ct);

        await _categories.DeleteAsync(10, saveChanges: true, Ct);
        await _categories.DeleteAsync(12345, saveChanges: true, Ct);

        Assert.Equal(["Tools", "Toys"], await _host.FreshContext().Categories.Select(c => c.Name).OrderBy(n => n).ToListAsync(Ct));
    }

    [Fact]
    public async Task RestoreAsync_entity_throws_for_entities_that_are_not_soft_deletable()
    {
        var tools = await _categories.GetByIdAsync(1, cancellationToken: Ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _categories.RestoreAsync(tools!, cancellationToken: Ct));
        Assert.Contains("Category does not implement ISoftDelete", ex.Message);
    }

    [Fact]
    public async Task BulkInsertAsync_adds_all_and_saves_on_request()
    {
        await _products.BulkInsertAsync([new Product { Name = "B1" }, new Product { Name = "B2" }], cancellationToken: Ct);
        Assert.Equal(2, _host.Db.ChangeTracker.Entries<Product>().Count(e => e.State == EntityState.Added));
        await _products.SaveChangesAsync(Ct);

        await _products.BulkInsertAsync([new Product { Name = "B3" }], saveChanges: true, Ct);

        Assert.Equal(["B1", "B2", "B3"],
            await _host.FreshContext().Products.Where(p => p.Name.StartsWith("B") && p.Name.Length == 2)
                .Select(p => p.Name).OrderBy(n => n).ToListAsync(Ct));
    }

    [Fact]
    public async Task BulkUpdate_updates_all_detached_entities()
    {
        var items = await _products.GetAllAsync(cancellationToken: Ct);
        foreach (var item in items)
            item.Stock += 100;

        await _products.BulkUpdateAsync(items, cancellationToken: Ct);
        Assert.All(items, i => Assert.Equal(EntityState.Modified, _host.Db.Entry(i).State));
        await _products.BulkUpdateAsync(items, saveChanges: true, Ct);

        Assert.Equal([105, 100, 110], await _host.FreshContext().Products.OrderBy(p => p.Id).Select(p => p.Stock).ToListAsync(Ct));
    }

    [Fact]
    public async Task BulkDeleteAsync_hard_deletes_matching_entities_that_are_not_soft_deletable()
    {
        _host.Db.Categories.AddRange(new Category { Id = 20, Name = "x-one" }, new Category { Id = 21, Name = "x-two" });
        await _host.Db.SaveChangesAsync(Ct);

        await _categories.BulkDeleteAsync(c => c.Name.StartsWith("x-"), cancellationToken: Ct);
        Assert.Equal(2, _host.Db.ChangeTracker.Entries<Category>().Count(e => e.State == EntityState.Deleted));
        await _categories.SaveChangesAsync(Ct);

        Assert.Equal(2, await _host.FreshContext().Categories.CountAsync(Ct));
    }

    [Fact]
    public async Task GetQueryable_respects_the_tracking_flag()
    {
        _ = await _products.GetQueryable().ToListAsync(Ct);
        Assert.Empty(_host.Db.ChangeTracker.Entries());

        _ = await _products.GetQueryable(disableTracking: false).ToListAsync(Ct);
        Assert.Equal(3, _host.Db.ChangeTracker.Entries().Count());
    }

    [Fact]
    public async Task SaveChangesAsync_returns_the_number_of_written_rows()
    {
        var alpha = await _products.GetByIdAsync(1, cancellationToken: Ct);
        var gamma = await _products.GetByIdAsync(3, cancellationToken: Ct);
        alpha!.Stock = 1;
        gamma!.Stock = 1;

        Assert.Equal(2, await _products.SaveChangesAsync(Ct));
        Assert.Equal(0, await _products.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Repository_can_be_constructed_directly_without_metrics_or_clock()
    {
        var repository = new BaseRepository<Product, int>(_host.Db);

        await repository.AddAsync(new Product { Name = "Direct" }, saveChanges: true, Ct);

        Assert.Equal(1, await repository.CountAsync(p => p.Name == "Direct", Ct));
    }

    [Fact]
    public async Task Entities_with_string_long_and_aggregate_keys_work_through_the_generic_repository()
    {
        var documents = _host.UnitOfWork.GetRepository<Document, string>();
        await documents.AddAsync(new Document { Id = "doc-1", Title = "Spec" }, true, Ct);
        Assert.Equal("Spec", (await documents.GetByIdAsync("doc-1", cancellationToken: Ct))!.Title);

        var customers = _host.UnitOfWork.GetRepository<Customer, long>();
        var customer = new Customer { Name = "Ada" };
        await customers.AddAsync(customer, true, Ct);
        Assert.True(customer.Id > 0);
        Assert.Equal("Ada", (await customers.GetByIdAsync(customer.Id, cancellationToken: Ct))!.Name);

        var warehouses = _host.UnitOfWork.GetRepository<Warehouse, long>();
        var warehouse = new Warehouse { Code = "W1" };
        await warehouses.AddAsync(warehouse, true, Ct);
        Assert.Equal("W1", (await warehouses.GetByIdAsync(warehouse.Id, cancellationToken: Ct))!.Code);
    }

    [Fact]
    public void BaseEntity_equality_is_by_type_and_id()
    {
        var a = new Product { Id = 1 };
        var b = new Product { Id = 1 };
        var c = new Product { Id = 2 };
        BaseEntity<int>? none = null;

        Assert.True(a == b);
        Assert.True(a.Equals((object)b));
        Assert.False(a == c);
        Assert.True(a != c);
        Assert.False(a.Equals(new Category { Id = 1 }));
        Assert.False(a.Equals("not an entity"));
        Assert.True(a.Equals(a));
        Assert.False(a == none);
        Assert.True(none == null);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void BaseEntity_domain_event_collection_supports_add_remove_and_clear()
    {
        var shipment = new Shipment();
        var first = new ShipmentPinged();
        var second = new ShipmentPinged();

        shipment.AddDomainEvent(first);
        shipment.AddDomainEvent(second);
        shipment.RemoveDomainEvent(first);
        Assert.Equal([second], shipment.DomainEvents);

        shipment.ClearDomainEvents();
        Assert.Empty(shipment.DomainEvents);
    }
}
