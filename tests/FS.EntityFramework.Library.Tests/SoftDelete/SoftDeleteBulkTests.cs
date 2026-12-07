using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Repositories;
using FS.EntityFramework.Library.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.SoftDelete;

public sealed class SoftDeleteBulkTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build(b => b.WithAudit().UsingStaticUser("alice"));

    public SoftDeleteBulkTests() => Seed.Products(_host.Db);

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task Soft_delete_where_stamps_utc_user_and_leaves_already_deleted_rows_unchanged()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        var alreadyDeleted = await _host.Db.Products.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == 4, Ct);
        var changed = await repo.SoftDeleteWhereAsync(p => p.Id >= 2, Ct);

        Assert.Equal(2, changed); // tenant filter excludes the other tenant and deleted row 4 is untouched
        var deleted = await _host.FreshContext().Products.IgnoreQueryFilters().OrderBy(p => p.Id).ToListAsync(Ct);
        Assert.Equal((true, TestHost.Start.UtcDateTime, "alice"), (deleted[1].IsDeleted, deleted[1].DeletedAt, deleted[1].DeletedBy));
        Assert.Equal((alreadyDeleted.DeletedAt, alreadyDeleted.DeletedBy), (deleted[3].DeletedAt, deleted[3].DeletedBy));
    }

    [Fact]
    public async Task Restore_where_clears_delete_fields_and_stamps_modification_audit()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        _host.Time.Advance(TimeSpan.FromMinutes(3));
        var changed = await repo.RestoreWhereAsync(p => p.Id == 4, Ct);

        Assert.Equal(1, changed);
        var restored = await _host.FreshContext().Products.SingleAsync(p => p.Id == 4, Ct);
        Assert.False(restored.IsDeleted);
        Assert.Null(restored.DeletedAt);
        Assert.Null(restored.DeletedBy);
        Assert.Equal(TestHost.Start.AddMinutes(3).UtcDateTime, restored.UpdatedAt);
        Assert.Equal("alice", restored.UpdatedBy);
    }

    [Fact]
    public async Task Purge_uses_cutoff_and_keeps_tenant_filter_active()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        await _host.Db.Products.IgnoreQueryFilters().Where(p => (p.Id == 4 || p.Id == 5))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.DeletedAt, TestHost.Start.UtcDateTime), Ct);
        await _host.Db.Products.IgnoreQueryFilters().Where(p => p.Id == 5)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDeleted, true), Ct);
        await _host.Db.Products.IgnoreQueryFilters().Where(p => p.Id == 3)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDeleted, true).SetProperty(p => p.DeletedAt, TestHost.Start.UtcDateTime.AddHours(1)), Ct);
        var purged = await repo.PurgeDeletedAsync(TestHost.Start.UtcDateTime.AddTicks(1), Ct);

        Assert.Equal(1, purged);
        Assert.True(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 3, Ct)); // newer than the cutoff
        Assert.False(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 4, Ct));
        Assert.True(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 5, Ct));
    }

    [Fact]
    public async Task Execute_delete_soft_deletes_and_execute_update_applies_audit_stamps()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        Assert.Equal(1, await repo.ExecuteDeleteWhereAsync(p => p.Id == 1, Ct));

        _host.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await repo.ExecuteUpdateWhereAsync(p => p.Id == 2,
            setters => setters.SetProperty(p => p.Stock, p => p.Stock + 1), cancellationToken: Ct));
        var row = await _host.FreshContext().Products.SingleAsync(p => p.Id == 2, Ct);
        Assert.Equal(1, row.Stock);
        Assert.Equal(TestHost.Start.AddMinutes(2).UtcDateTime, row.UpdatedAt);
        Assert.Equal("alice", row.UpdatedBy);
    }

    [Fact]
    public async Task Soft_delete_operations_reject_entities_without_soft_delete_contract()
    {
        var repo = new BaseRepository<Category, int>(_host.Db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SoftDeleteWhereAsync(_ => true, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.RestoreWhereAsync(_ => true, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.PurgeDeletedAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task Soft_delete_where_is_one_sql_command_with_parameters_not_constants()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        var name = "Alpha"; // captured: EF parameterizes closures (literals in the predicate are inlined by EF itself)
        _host.Commands.Reset();
        await repo.SoftDeleteWhereAsync(p => p.Name == name, Ct);

        var command = Assert.Single(_host.Commands.Commands);
        Assert.StartsWith("UPDATE", command.TrimStart(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alpha", command);
        Assert.Contains("Alpha", _host.Commands.ParameterValues);
    }

    [Fact]
    public async Task Soft_delete_where_does_not_touch_other_tenants_or_deleted_rows()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        Assert.Equal(0, await repo.SoftDeleteWhereAsync(p => p.Id == 5 || p.Id == 4, Ct));
        var all = await _host.FreshContext().Products.IgnoreQueryFilters().AsNoTracking().Where(p => p.Id == 5).SingleAsync(Ct);
        Assert.False(all.IsDeleted);
    }

    [Fact]
    public async Task Hard_delete_where_removes_soft_deletable_rows_for_real_and_keeps_filters()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        Assert.Equal(1, await repo.HardDeleteWhereAsync(p => p.Id == 1, Ct));
        Assert.Equal(0, await repo.HardDeleteWhereAsync(p => p.Id == 5, Ct)); // other tenant
        Assert.Equal(0, await repo.HardDeleteWhereAsync(p => p.Id == 4, Ct)); // soft deleted: purge handles those
        var ids = await _host.FreshContext().Products.IgnoreQueryFilters().OrderBy(p => p.Id).Select(p => p.Id).ToListAsync(Ct);
        Assert.Equal([2, 3, 4, 5], ids);
    }

    [Fact]
    public async Task Execute_delete_where_hard_deletes_entities_without_soft_delete()
    {
        _host.Db.Categories.Add(new Category { Id = 9, Name = "Empty" });
        await _host.Db.SaveChangesAsync(Ct);
        var repo = new BaseRepository<Category, int>(_host.Db);
        Assert.Equal(1, await repo.ExecuteDeleteWhereAsync(c => c.Id == 9, Ct));
        Assert.False(await _host.FreshContext().Categories.AnyAsync(c => c.Id == 9, Ct));
    }

    [Fact]
    public async Task Execute_update_where_can_skip_audit_stamps()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        await repo.ExecuteUpdateWhereAsync(p => p.Id == 1,
            setters => setters.SetProperty(p => p.Stock, 9), stampAudit: false, cancellationToken: Ct);
        var row = await _host.FreshContext().Products.AsNoTracking().SingleAsync(p => p.Id == 1, Ct);
        Assert.Equal(9, row.Stock);
        Assert.Null(row.UpdatedAt);
        Assert.Null(row.UpdatedBy);
    }

    [Fact]
    public async Task Execute_update_where_with_own_updated_at_setter_works_with_stamp_audit_false()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        var custom = new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await repo.ExecuteUpdateWhereAsync(p => p.Id == 1,
            setters => setters.SetProperty(p => p.UpdatedAt, custom), stampAudit: false, cancellationToken: Ct);
        Assert.Equal(custom, (await _host.FreshContext().Products.AsNoTracking().SingleAsync(p => p.Id == 1, Ct)).UpdatedAt);
    }

    [Fact]
    public async Task Set_based_operations_increment_aggregate_version_with_optimistic_concurrency()
    {
        using var host = TestHost.Build(b => b.WithOptimisticConcurrency());
        var order = new Order { Number = "o" };
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);
        var repo = host.UnitOfWork.GetRepository<Order, Guid>();

        await repo.ExecuteUpdateWhereAsync(o => o.Id == order.Id, s => s.SetProperty(o => o.Priority, 3), cancellationToken: Ct);
        Assert.Equal(2, await VersionAsync(host, order.Id));
        await repo.SoftDeleteWhereAsync(o => o.Id == order.Id, Ct);
        Assert.Equal(3, await VersionAsync(host, order.Id));
        await repo.RestoreWhereAsync(o => o.Id == order.Id, Ct);
        Assert.Equal(4, await VersionAsync(host, order.Id));
    }

    [Fact]
    public async Task Set_based_operations_leave_version_alone_without_optimistic_concurrency()
    {
        var order = new Order { Number = "o" };
        _host.Db.Orders.Add(order);
        await _host.Db.SaveChangesAsync(Ct);
        var repo = _host.UnitOfWork.GetRepository<Order, Guid>();
        await repo.ExecuteUpdateWhereAsync(o => o.Id == order.Id, s => s.SetProperty(o => o.Priority, 3), cancellationToken: Ct);
        Assert.Equal(1, await VersionAsync(_host, order.Id));
    }

    private static Task<long> VersionAsync(TestHarness host, Guid id) =>
        host.FreshContext().Orders.IgnoreQueryFilters().AsNoTracking().Where(o => o.Id == id).Select(o => o.Version).SingleAsync(Ct);

    [Fact]
    public async Task Execute_update_where_stamps_nothing_when_audit_is_not_configured()
    {
        using var host = TestHost.Build();
        Seed.Products(host.Db);
        var repo = host.UnitOfWork.GetRepository<Product, int>();
        await repo.ExecuteUpdateWhereAsync(p => p.Id == 1, s => s.SetProperty(p => p.Stock, 9), cancellationToken: Ct);
        await repo.RestoreWhereAsync(p => p.Id == 4, Ct);
        Assert.All(await host.FreshContext().Products.AsNoTracking().Where(p => p.Id == 1 || p.Id == 4).ToListAsync(Ct),
            p => Assert.Null(p.UpdatedAt));
    }

    [Fact]
    public async Task Restore_where_only_touches_deleted_rows()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        _host.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await repo.RestoreWhereAsync(p => p.Id != 5, Ct)); // alpha, beta, gamma are live; delta is restored
        var live = await _host.FreshContext().Products.AsNoTracking().Where(p => p.Id == 1).SingleAsync(Ct);
        Assert.Null(live.UpdatedAt);
    }

    [Fact]
    public async Task Restore_where_keeps_the_tenant_filter_and_ignores_only_the_soft_delete_filter()
    {
        await _host.Db.Products.IgnoreQueryFilters().Where(p => p.Id == 5).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDeleted, true), Ct);
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        Assert.Equal(1, await repo.RestoreWhereAsync(_ => true, Ct)); // row 4 only: the other tenant's deleted row 5 stays deleted
        Assert.True((await _host.FreshContext().Products.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == 5, Ct)).IsDeleted);
    }

    [Fact]
    public async Task Purge_keeps_the_row_deleted_exactly_at_the_cutoff_and_rows_without_deleted_at_when_a_cutoff_is_given()
    {
        var cutoff = TestHost.Start.UtcDateTime;
        await _host.Db.Products.IgnoreQueryFilters().Where(p => p.Id == 4).ExecuteUpdateAsync(s => s.SetProperty(p => p.DeletedAt, cutoff), Ct);
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        Assert.Equal(0, await repo.PurgeDeletedAsync(cutoff, Ct));
        Assert.Equal(1, await repo.PurgeDeletedAsync(cutoff.AddTicks(1), Ct));
    }

    [Fact]
    public async Task Purge_without_cutoff_also_deletes_rows_without_deleted_at()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>(); // seeded row 4 is deleted with DeletedAt null
        Assert.Equal(1, await repo.PurgeDeletedAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task Purge_rejects_an_unspecified_cutoff_and_deletes_nothing()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await repo.PurgeDeletedAsync(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), Ct));
        Assert.True(await _host.FreshContext().Products.IgnoreQueryFilters().AnyAsync(p => p.Id == 4, Ct));
    }

    [Fact]
    public async Task Hard_delete_where_is_measured_too()
    {
        var repo = _host.UnitOfWork.GetRepository<Product, int>();
        _host.Commands.Reset();
        await repo.HardDeleteWhereAsync(p => p.Id == 1, Ct);
        Assert.Single(_host.Commands.Commands);
    }
}

/// <summary>Local cutoffs: run in Asia/Kathmandu (UTC+05:45), so a local time read as UTC is always wrong.</summary>
[Collection(LocalTimeZoneCollection.Name)]
public sealed class SoftDeleteBulkLocalCutoffTests
{
    [Fact]
    public async Task Purge_converts_a_local_cutoff_to_utc()
    {
        using var zone = LocalTimeZone.Kathmandu();
        using var host = TestHost.Build();
        Seed.Products(host.Db);
        var deletedAt = TestHost.Start.UtcDateTime;
        await host.Db.Products.IgnoreQueryFilters().Where(p => p.Id == 4).ExecuteUpdateAsync(s => s.SetProperty(p => p.DeletedAt, deletedAt), Ct);
        var repo = host.UnitOfWork.GetRepository<Product, int>();

        var boundary = DateTime.SpecifyKind(deletedAt, DateTimeKind.Utc).ToLocalTime(); // read as UTC it would be 5h45m later
        Assert.Equal(DateTimeKind.Local, boundary.Kind);
        Assert.Equal(0, await repo.PurgeDeletedAsync(boundary, Ct));
        Assert.Equal(1, await repo.PurgeDeletedAsync(boundary.AddTicks(1), Ct));
    }
}
