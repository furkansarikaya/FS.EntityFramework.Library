using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Tests.Specifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace FS.EntityFramework.Library.Tests.SoftDelete;

/// <summary>
/// Soft-deleting a principal must not lose the data of its dependents, nor undo what the application did to them.
/// <para>
/// Contexts configured by the library defer cascade and orphan deletion to SaveChanges; the save interceptor turns the
/// removed ISoftDelete entity into an update before EF Core cascades, so nothing below it changes and explicit changes
/// to other entities are saved as made.
/// </para>
/// <para>
/// A context with immediate cascade timing (set by the application) has already cascaded at Remove(); the library then
/// restores the cascaded dependents (heuristic, cannot tell an explicit change from a cascade).
/// </para>
/// </summary>
/// <remarks>
/// Runs for every configuration that converts deletes: audit only, soft delete only (no user: DeletedBy stays null),
/// and both; and once with immediate cascade timing.
/// </remarks>
public abstract class SoftDeleteDependentsTests : IDisposable
{
    private readonly TestHarness _host;
    private readonly string? _user;
    private readonly bool _immediate;

    protected SoftDeleteDependentsTests(bool audit, bool softDelete, bool immediateCascade = false)
    {
        _user = audit ? "alice" : null;
        _immediate = immediateCascade;
        _host = TestHost.Build(b =>
        {
            if (audit) b.WithAudit().UsingStaticUser("alice");
            if (softDelete) b.WithSoftDelete();
        });
        var db = _host.FreshContext();
        DomainRepositoryTests.SeedOrders(db);
        var a1 = db.Orders.Include(o => o.Lines).Single(o => o.Number == "A-1");
        db.Set<OrderComment>().AddRange(
            new OrderComment { OrderId = a1.Id, Text = "first" },
            new OrderComment { OrderId = a1.Id, Text = "second" });
        db.Set<LineRemark>().AddRange(a1.Lines.Select(l => new LineRemark { OrderLineId = l.Id, Text = "remark" }));
        db.ProductReviews.AddRange(new ProductReview { ProductId = 1, Text = "good" }, new ProductReview { ProductId = 1, Text = "bad" });
        db.SaveChanges();
    }

    public void Dispose() => _host.Dispose();

    /// <summary>The scope's context, with the cascade timing of this variant.</summary>
    private TestDbContext Db
    {
        get
        {
            var db = _host.Db;
            if (_immediate)
            {
                db.ChangeTracker.CascadeDeleteTiming = CascadeTiming.Immediate;
                db.ChangeTracker.DeleteOrphansTiming = CascadeTiming.Immediate;
            }
            return db;
        }
    }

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
    public void Library_contexts_defer_cascades_to_SaveChanges_when_deletes_are_converted()
    {
        var tracker = _host.Db.ChangeTracker;
        Assert.Equal((CascadeTiming.OnSaveChanges, CascadeTiming.OnSaveChanges), (tracker.CascadeDeleteTiming, tracker.DeleteOrphansTiming));
    }

    [Fact]
    public async Task Loaded_required_dependents_and_their_dependents_are_kept()
    {
        // Regression (data loss): the cascade deleted the loaded lines, their tags and the notes physically, while the
        // order itself was only soft-deleted
        var db = Db;
        var order = await db.Orders.Include(o => o.Lines).ThenInclude(l => l.Tags).Include(o => o.Notes)
            .SingleAsync(o => o.Number == "A-1", Ct);
        order.Lines[0].Quantity = 99;

        db.Orders.Remove(order);
        // Deferred: Remove() changes only the order. Immediate: EF Core cascaded at once.
        Assert.Equal(_immediate ? EntityState.Deleted : EntityState.Modified, db.Entry(order.Lines[0]).State);
        await db.SaveChangesAsync(Ct);

        Assert.Equal((true, 2, 2, 1), await StoredA1());
        // Deferred: the edit of the line is an explicit change and is saved. Immediate: the restore discards it.
        Assert.Equal(_immediate ? [1, 2] : [1, 99], await _host.FreshContext().OrderLines.Where(l => l.OrderId == order.Id).Select(l => l.Quantity).OrderBy(q => q).ToListAsync(Ct));
        Assert.All(db.ChangeTracker.Entries<OrderLine>(), e => Assert.Equal(EntityState.Unchanged, e.State));
    }

    [Fact]
    public async Task Dependents_that_are_not_loaded_are_not_touched()
    {
        var db = Db;
        db.Orders.Remove(await db.Orders.SingleAsync(o => o.Number == "A-1", Ct));
        await db.SaveChangesAsync(Ct);

        Assert.Equal((true, 2, 2, 1), await StoredA1());
        Assert.Equal(2, await _host.FreshContext().Set<OrderComment>().CountAsync(Ct)); // still live
    }

    [Fact]
    public async Task Loaded_soft_deletable_dependents()
    {
        // Deferred: nothing below a soft-deleted entity changes, so they stay live (as when they are not loaded).
        // Immediate: EF Core cascaded them to Deleted, so they are soft-deleted with the principal.
        var db = Db;
        var order = await db.Orders.Include(o => o.Comments).SingleAsync(o => o.Number == "A-1", Ct);

        db.Orders.Remove(order);
        await db.SaveChangesAsync(Ct);

        var comments = await _host.FreshContext().Set<OrderComment>().IncludeDeleted().OrderBy(c => c.Text).ToListAsync(Ct);
        Assert.Equal(2, comments.Count);
        var expected = _immediate ? (true, _user, (DateTime?)TestHost.Start.UtcDateTime) : (false, null, null);
        Assert.All(comments, c => Assert.Equal(expected, (c.IsDeleted, c.DeletedBy, c.DeletedAt)));
    }

    [Fact]
    public async Task A_soft_deletable_grandchild_below_a_kept_child_stays_live()
    {
        // Regression (M2): Order (soft) -> OrderLine (plain, restored) -> LineRemark (soft) left the remark
        // soft-deleted, hidden under its live line
        var db = Db;
        var order = await db.Orders.Include(o => o.Lines).ThenInclude(l => l.Remarks).SingleAsync(o => o.Number == "A-1", Ct);

        db.Orders.Remove(order);
        await db.SaveChangesAsync(Ct);

        var remarks = await _host.FreshContext().Set<LineRemark>().IncludeDeleted().ToListAsync(Ct);
        Assert.Equal(2, remarks.Count);
        Assert.All(remarks, r => Assert.False(r.IsDeleted));
        Assert.Equal((true, 2, 2, 1), await StoredA1());
    }

    [Fact]
    public async Task Loaded_dependents_of_an_optional_relationship_keep_their_key()
    {
        // Regression (data loss): EF Core set ProductReview.ProductId to null on Remove(product) and the null was saved
        var db = Db;
        var product = await db.Products.SingleAsync(p => p.Id == 1, Ct);
        var reviews = await db.ProductReviews.Where(r => r.ProductId == 1).ToListAsync(Ct);

        db.Products.Remove(product);
        Assert.All(reviews, r => Assert.Equal(_immediate ? null : 1, r.ProductId)); // immediate: EF Core's fixup
        await db.SaveChangesAsync(Ct);

        Assert.All(reviews, r => Assert.Equal(1, r.ProductId));
        Assert.Equal(2, await _host.FreshContext().ProductReviews.CountAsync(r => r.ProductId == 1, Ct));
        Assert.True(await _host.FreshContext().Products.IncludeDeleted().Where(p => p.Id == 1).Select(p => p.IsDeleted).SingleAsync(Ct));
    }

    [Fact]
    public async Task Required_dependents_of_a_soft_deleted_product_are_kept()
    {
        var db = Db;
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
        var db = Db;
        var order = await db.Orders.Include(o => o.Lines).ThenInclude(l => l.Tags).Include(o => o.Notes).Include(o => o.Comments)
            .SingleAsync(o => o.Number == "A-1", Ct);

        await new FS.EntityFramework.Library.Repositories.BaseRepository<Order, Guid>(db).HardDeleteAsync(order, saveChanges: true, Ct);

        var fresh = _host.FreshContext();
        Assert.False(await fresh.Orders.IncludeDeleted().AnyAsync(o => o.Number == "A-1", Ct));
        Assert.Equal(1, await fresh.OrderLines.CountAsync(Ct)); // only A-3's line
        Assert.Equal(0, await fresh.Set<OrderComment>().IncludeDeleted().CountAsync(Ct));
        Assert.Equal(0, await fresh.Set<LineRemark>().IncludeDeleted().CountAsync(Ct));
    }

    [Fact]
    public async Task A_hard_delete_and_a_soft_delete_in_one_save_each_keep_their_kind()
    {
        // Regression (data loss): a pending hard delete turned every delete of the save into a physical one. Now the
        // requested order and its cascade are deleted, and the other order is soft-deleted with its line kept.
        var db = Db;
        var hard = await db.Orders.Include(o => o.Lines).ThenInclude(l => l.Tags).Include(o => o.Lines).ThenInclude(l => l.Remarks)
            .Include(o => o.Notes).Include(o => o.Comments).SingleAsync(o => o.Number == "A-1", Ct);
        var soft = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Number == "A-3", Ct);
        var orders = new FS.EntityFramework.Library.Repositories.BaseRepository<Order, Guid>(db);

        await orders.HardDeleteAsync(hard, cancellationToken: Ct);
        await orders.DeleteAsync(soft, cancellationToken: Ct);
        await orders.SaveChangesAsync(Ct);

        var fresh = _host.FreshContext();
        Assert.False(await fresh.Orders.IncludeDeleted().AnyAsync(o => o.Number == "A-1", Ct));
        var stored = await fresh.Orders.IncludeDeleted().SingleAsync(o => o.Number == "A-3", Ct);
        Assert.Equal((true, _user), (stored.IsDeleted, stored.DeletedBy));
        Assert.Equal(1, await fresh.OrderLines.CountAsync(l => l.OrderId == stored.Id, Ct));
        Assert.Equal(0, await fresh.Set<OrderComment>().IncludeDeleted().CountAsync(Ct));
        Assert.Equal(0, await fresh.Set<LineRemark>().IncludeDeleted().CountAsync(Ct));
    }
}

/// <summary>Explicit changes made together with a soft delete (only possible to honor with deferred cascades).</summary>
public abstract class SoftDeleteExplicitChangesTests : IDisposable
{
    private readonly TestHarness _host;

    protected SoftDeleteExplicitChangesTests(bool audit, bool softDelete)
    {
        _host = TestHost.Build(b =>
        {
            if (audit) b.WithAudit().UsingStaticUser("alice");
            if (softDelete) b.WithSoftDelete();
        });
        var db = _host.FreshContext();
        DomainRepositoryTests.SeedOrders(db);
        var a1 = db.Orders.Single(o => o.Number == "A-1");
        db.Set<OrderComment>().AddRange(new OrderComment { OrderId = a1.Id, Text = "first" }, new OrderComment { OrderId = a1.Id, Text = "second" });
        db.ProductReviews.AddRange(new ProductReview { ProductId = 1, Text = "good" }, new ProductReview { ProductId = 1, Text = "bad" });
        db.SaveChanges();
    }

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task A_dependent_removed_explicitly_in_the_same_save_is_deleted()
    {
        // Regression (M1): the explicit delete of a line was taken for a cascade and the line was restored
        var db = _host.Db;
        var order = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Number == "A-1", Ct);
        var removed = order.Lines.OrderBy(l => l.Quantity).First();

        db.OrderLines.Remove(removed);
        db.Orders.Remove(order);
        await db.SaveChangesAsync(Ct);

        var fresh = _host.FreshContext();
        Assert.Equal([2], await fresh.OrderLines.Where(l => l.OrderId == order.Id).Select(l => l.Quantity).ToListAsync(Ct));
        Assert.True(await fresh.Orders.IncludeDeleted().Where(o => o.Id == order.Id).Select(o => o.IsDeleted).SingleAsync(Ct));
    }

    [Fact]
    public async Task A_foreign_key_set_to_null_explicitly_in_the_same_save_stays_null()
    {
        // Regression (M1): the explicit detach was taken for EF Core's fixup and the key was restored
        var db = _host.Db;
        var product = await db.Products.SingleAsync(p => p.Id == 1, Ct);
        var reviews = await db.ProductReviews.Where(r => r.ProductId == 1).OrderBy(r => r.Text).ToListAsync(Ct);

        reviews[0].ProductId = null;
        db.Products.Remove(product);
        await db.SaveChangesAsync(Ct);

        var stored = await _host.FreshContext().ProductReviews.OrderBy(r => r.Text).Select(r => r.ProductId).ToListAsync(Ct);
        Assert.Equal([null, 1], stored); // "bad" detached, "good" kept
    }

    [Fact]
    public async Task An_orphaned_soft_deletable_dependent_is_soft_deleted_and_a_plain_one_deleted()
    {
        // Orphan deletion runs at save time; the library still soft-deletes ISoftDelete orphans
        var db = _host.Db;
        var order = await db.Orders.Include(o => o.Comments).Include(o => o.Lines).SingleAsync(o => o.Number == "A-1", Ct);

        order.Comments.Remove(order.Comments.Single(c => c.Text == "first"));
        order.Lines.Remove(order.Lines.OrderBy(l => l.Quantity).First());
        await db.SaveChangesAsync(Ct);

        var fresh = _host.FreshContext();
        var comments = await fresh.Set<OrderComment>().IncludeDeleted().OrderBy(c => c.Text).Select(c => new { c.Text, c.IsDeleted }).ToListAsync(Ct);
        Assert.Equal([("first", true), ("second", false)], comments.Select(c => (c.Text, c.IsDeleted)));
        Assert.Equal(1, await fresh.OrderLines.CountAsync(l => l.OrderId == order.Id, Ct));
    }
}

public sealed class SoftDeleteDependentsWithAuditTests() : SoftDeleteDependentsTests(audit: true, softDelete: false);

public sealed class SoftDeleteDependentsWithoutAuditTests() : SoftDeleteDependentsTests(audit: false, softDelete: true);

public sealed class SoftDeleteDependentsWithAuditAndSoftDeleteTests() : SoftDeleteDependentsTests(audit: true, softDelete: true);

/// <summary>The application set immediate cascade timing: the restore heuristic runs (including the M2 fix).</summary>
public sealed class SoftDeleteDependentsWithImmediateCascadeTests() : SoftDeleteDependentsTests(audit: true, softDelete: true, immediateCascade: true);

public sealed class SoftDeleteExplicitChangesWithAuditTests() : SoftDeleteExplicitChangesTests(audit: true, softDelete: false);

public sealed class SoftDeleteExplicitChangesWithoutAuditTests() : SoftDeleteExplicitChangesTests(audit: false, softDelete: true);
