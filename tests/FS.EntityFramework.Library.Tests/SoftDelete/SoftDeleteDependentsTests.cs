using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Tests.Specifications;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.SoftDelete;

/// <summary>
/// Soft-deleting a principal must not lose the data of its dependents. EF Core cascades a Remove() to the loaded
/// dependents at once (Deleted for required relationships, key set to null for optional ones); the soft delete undoes
/// that. Dependents that implement ISoftDelete and were cascaded to Deleted are soft-deleted with the principal.
/// </summary>
/// <remarks>
/// Runs for every configuration that converts deletes: audit only, soft delete only (no user: DeletedBy stays null),
/// and both.
/// </remarks>
public abstract class SoftDeleteDependentsTests : IDisposable
{
    private readonly TestHarness _host;
    private readonly string? _user;

    protected SoftDeleteDependentsTests(bool audit, bool softDelete)
    {
        _user = audit ? "alice" : null;
        _host = TestHost.Build(b =>
        {
            if (audit) b.WithAudit().UsingStaticUser("alice");
            if (softDelete) b.WithSoftDelete();
        });

        var db = _host.FreshContext();
        DomainRepositoryTests.SeedOrders(db);
        var a1 = db.Orders.Single(o => o.Number == "A-1");
        db.Set<OrderComment>().AddRange(
            new OrderComment { OrderId = a1.Id, Text = "first" },
            new OrderComment { OrderId = a1.Id, Text = "second" });
        db.ProductReviews.AddRange(new ProductReview { ProductId = 1, Text = "good" }, new ProductReview { ProductId = 1, Text = "bad" });
        db.SaveChanges();
    }

    public void Dispose() => _host.Dispose();

    private async Task<(bool Deleted, int Lines, int Tags, int Notes)> StoredA1()
    {
        var db = _host.FreshContext();
        var order = await db.Orders.IncludeDeleted().SingleAsync(o => o.Number == "A-1", Ct);
        var lineIds = await db.OrderLines.Where(l => l.OrderId == order.Id).Select(l => l.Id).ToListAsync(Ct);
        return (order.IsDeleted,
                lineIds.Count,
                await db.Set<LineTag>().CountAsync(t => lineIds.Contains(t.OrderLineId), Ct),
                await db.Set<OrderNote>().CountAsync(n => n.OrderId == order.Id, Ct));
    }

    [Fact]
    public async Task Loaded_required_dependents_and_their_dependents_are_kept()
    {
        // Regression (data loss): the cascade deleted the loaded lines, their tags and the notes physically, while the
        // order itself was only soft-deleted
        var db = _host.Db;
        var order = await db.Orders.Include(o => o.Lines).ThenInclude(l => l.Tags).Include(o => o.Notes)
            .SingleAsync(o => o.Number == "A-1", Ct);
        order.Lines[0].Quantity = 99; // a pending edit of a cascaded dependent is discarded, like the principal's own

        db.Orders.Remove(order);
        Assert.Equal(EntityState.Deleted, db.Entry(order.Lines[0]).State); // what EF Core's cascade did
        await db.SaveChangesAsync(Ct);

        Assert.Equal((true, 2, 2, 1), await StoredA1());
        Assert.Equal([1, 2], await _host.FreshContext().OrderLines.Where(l => l.OrderId == order.Id).Select(l => l.Quantity).OrderBy(q => q).ToListAsync(Ct));
        Assert.All(db.ChangeTracker.Entries<OrderLine>(), e => Assert.Equal(EntityState.Unchanged, e.State));
    }

    [Fact]
    public async Task Dependents_that_are_not_loaded_are_not_touched()
    {
        var db = _host.Db;
        db.Orders.Remove(await db.Orders.SingleAsync(o => o.Number == "A-1", Ct));
        await db.SaveChangesAsync(Ct);

        Assert.Equal((true, 2, 2, 1), await StoredA1());
        Assert.Equal(2, await _host.FreshContext().Set<OrderComment>().CountAsync(Ct)); // still live
    }

    [Fact]
    public async Task Loaded_soft_deletable_dependents_are_soft_deleted_with_the_principal()
    {
        // ISoftDelete dependents cascaded to Deleted were asked to be deleted: they are soft-deleted (recoverable)
        // instead of physically deleted
        var db = _host.Db;
        var order = await db.Orders.Include(o => o.Comments).SingleAsync(o => o.Number == "A-1", Ct);

        db.Orders.Remove(order);
        await db.SaveChangesAsync(Ct);

        var comments = await _host.FreshContext().Set<OrderComment>().IncludeDeleted().OrderBy(c => c.Text).ToListAsync(Ct);
        Assert.Equal(2, comments.Count);
        Assert.All(comments, c => Assert.Equal((true, _user, TestHost.Start.UtcDateTime), (c.IsDeleted, c.DeletedBy, c.DeletedAt)));
    }

    [Fact]
    public async Task Loaded_dependents_of_an_optional_relationship_keep_their_key()
    {
        // Regression (data loss): EF Core set ProductReview.ProductId to null on Remove(product) and the null was saved
        var db = _host.Db;
        var product = await db.Products.SingleAsync(p => p.Id == 1, Ct);
        var reviews = await db.ProductReviews.Where(r => r.ProductId == 1).ToListAsync(Ct);

        db.Products.Remove(product);
        Assert.All(reviews, r => Assert.Null(r.ProductId)); // what EF Core's fixup did
        await db.SaveChangesAsync(Ct);

        Assert.All(reviews, r => Assert.Equal(1, r.ProductId));
        Assert.Equal(2, await _host.FreshContext().ProductReviews.CountAsync(r => r.ProductId == 1, Ct));
        Assert.True(await _host.FreshContext().Products.IncludeDeleted().Where(p => p.Id == 1).Select(p => p.IsDeleted).SingleAsync(Ct));
    }

    [Fact]
    public async Task Required_dependents_of_a_soft_deleted_product_are_kept()
    {
        var db = _host.Db;
        var product = await db.Products.SingleAsync(p => p.Id == 1, Ct);
        var lines = await db.OrderLines.Where(l => l.ProductId == 1).ToListAsync(Ct);
        Assert.Equal(2, lines.Count);

        db.Products.Remove(product);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, await _host.FreshContext().OrderLines.CountAsync(l => l.ProductId == 1, Ct));
    }

    [Fact]
    public async Task A_hard_delete_still_cascades()
    {
        var db = _host.Db;
        var order = await db.Orders.Include(o => o.Lines).ThenInclude(l => l.Tags).Include(o => o.Notes).Include(o => o.Comments)
            .SingleAsync(o => o.Number == "A-1", Ct);

        await new FS.EntityFramework.Library.Repositories.BaseRepository<Order, Guid>(db).HardDeleteAsync(order, saveChanges: true, Ct);

        var fresh = _host.FreshContext();
        Assert.False(await fresh.Orders.IncludeDeleted().AnyAsync(o => o.Number == "A-1", Ct));
        Assert.Equal(1, await fresh.OrderLines.CountAsync(Ct)); // only A-3's line
        Assert.Equal(0, await fresh.Set<OrderComment>().IncludeDeleted().CountAsync(Ct));
    }
}

public sealed class SoftDeleteDependentsWithAuditTests() : SoftDeleteDependentsTests(audit: true, softDelete: false);

public sealed class SoftDeleteDependentsWithoutAuditTests() : SoftDeleteDependentsTests(audit: false, softDelete: true);

public sealed class SoftDeleteDependentsWithAuditAndSoftDeleteTests() : SoftDeleteDependentsTests(audit: true, softDelete: true);
