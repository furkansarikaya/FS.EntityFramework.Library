using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.Tests.MultiTenancy;
using FS.EntityFramework.Library.Tests.Infrastructure;
using FS.EntityFramework.Library.Repositories;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static FS.EntityFramework.Library.Tests.MultiTenancy.TenantHost;

namespace FS.EntityFramework.Library.Tests.SoftDelete;

/// <summary>Set-based operations on a pooled context (scoped user) and next to the real tenant filter.</summary>
public sealed class SoftDeleteBulkScopeTests
{
    private sealed class UserHolder
    {
        public string? Name { get; set; }
    }

    private static TenantHarness<TenantDbContext> Build(Registration registration = Registration.Context, bool audit = true)
    {
        var host = TenantHost.Build<TenantDbContext>(b =>
        {
            var tenant = b.WithMultiTenancy<TestTenant>().WithSoftDelete();
            if (audit)
                tenant.WithAudit().UsingUserProvider(sp => sp.GetRequiredService<UserHolder>().Name);
        }, registration, services => services.AddScoped<UserHolder>());
        SeedInvoices(host.Context(null));
        return host;
    }

    private static (IServiceScope Scope, IRepository<Invoice, int> Repo) Open(TenantHarness<TenantDbContext> host, string tenant, string? user)
    {
        var scope = host.Root.CreateScope();
        ((TestTenant)scope.ServiceProvider.GetRequiredService<ITenantProvider>()).CurrentTenantId = tenant;
        scope.ServiceProvider.GetRequiredService<UserHolder>().Name = user;
        return (scope, scope.ServiceProvider.GetRequiredService<IUnitOfWork>().GetRepository<Invoice, int>());
    }

    [Fact]
    public async Task Pooled_contexts_stamp_the_user_of_the_current_scope()
    {
        using var host = Build(Registration.Pool);

        var (first, repoOne) = Open(host, A, "alice");
        Assert.Equal(1, await repoOne.SoftDeleteWhereAsync(i => i.Number == "A-1", Ct));
        first.Dispose(); // the single pooled instance goes back to the pool

        var (second, repoTwo) = Open(host, A, "bob");
        Assert.Equal(1, await repoTwo.SoftDeleteWhereAsync(i => i.Number == "A-2", Ct));
        Assert.Equal(1, await repoTwo.RestoreWhereAsync(i => i.Number == "A-deleted", Ct));
        Assert.Equal(1, await repoTwo.ExecuteUpdateWhereAsync(i => i.Number == "A-deleted", s => s.SetProperty(i => i.Amount, 1m), cancellationToken: Ct));
        second.Dispose();

        var rows = host.All<Invoice>().ToDictionary(i => i.Number);
        Assert.Equal("alice", rows["A-1"].DeletedBy);
        Assert.Equal("bob", rows["A-2"].DeletedBy);
        Assert.Equal("bob", rows["A-deleted"].UpdatedBy);
        Assert.Equal(TestHost.Start.UtcDateTime, rows["A-1"].DeletedAt);
    }

    [Fact]
    public async Task Soft_delete_restore_purge_and_hard_delete_respect_the_tenant_filter()
    {
        using var host = Build();
        // B-1 is soft-deleted too, so a restore that ignored the tenant filter would pick it up
        host.Context(null).Invoices.IgnoreQueryFilters().Where(i => i.Number == "B-1").ExecuteUpdate(s => s.SetProperty(i => i.IsDeleted, true));

        var (scope, repo) = Open(host, A, "alice");
        using (scope)
        {
            Assert.Equal(1, await repo.RestoreWhereAsync(_ => true, Ct)); // A-deleted only, not B's deleted row
            Assert.Equal(2, await repo.SoftDeleteWhereAsync(i => i.Number == "A-1" || i.Number == "A-2" || i.Number == "B-1", Ct)); // B-1 is another tenant's
        }
        Assert.True(host.All<Invoice>().Single(i => i.Number == "B-1").IsDeleted);
        Assert.Equal(2, await Open(host, A, "alice").Repo.PurgeDeletedAsync(cancellationToken: Ct)); // A-1, A-2; B's deleted row stays
        Assert.Equal(["A-deleted", "B-1"], host.All<Invoice>().Select(i => i.Number).Order());
        Assert.Equal(1, await Open(host, A, "alice").Repo.HardDeleteWhereAsync(_ => true, Ct)); // A-deleted only (restored, live)
        Assert.Equal(["B-1"], host.All<Invoice>().Select(i => i.Number));
    }

    [Fact]
    public async Task Execute_update_where_changes_only_live_rows_of_the_current_tenant()
    {
        using var host = Build(audit: false);
        var (scope, repo) = Open(host, A, null);
        using (scope)
            Assert.Equal(2, await repo.ExecuteUpdateWhereAsync(_ => true, s => s.SetProperty(i => i.Amount, 0m), cancellationToken: Ct));
        var amounts = host.All<Invoice>().ToDictionary(i => i.Number, i => i.Amount);
        Assert.Equal(new Dictionary<string, decimal> { ["A-1"] = 0, ["A-2"] = 0, ["A-deleted"] = 30, ["B-1"] = 40 }, amounts);
    }

    [Fact]
    public async Task Soft_delete_where_leaves_live_rows_of_other_tenants_alone()
    {
        using var host = Build();
        var (scope, repo) = Open(host, A, "alice");
        using (scope)
            Assert.Equal(2, await repo.SoftDeleteWhereAsync(_ => true, Ct));
        Assert.False(host.All<Invoice>().Single(i => i.Number == "B-1").IsDeleted);
    }

    [Fact]
    public async Task Execute_delete_where_on_a_tenant_entity_without_soft_delete_keeps_other_tenants()
    {
        using var host = Build();
        using (var seed = host.Context(null))
        using (seed.BypassTenantChecks())
        {
            seed.Ledgers.AddRange(new Ledger { Name = "a", TenantId = A }, new Ledger { Name = "b", TenantId = B });
            await seed.SaveChangesAsync(Ct);
        }

        var scope = host.Scope(A);
        var repo = new BaseRepository<Ledger, Guid>(scope.ServiceProvider.GetRequiredService<TenantDbContext>());
        Assert.Equal(1, await repo.ExecuteDeleteWhereAsync(_ => true, Ct));
        Assert.Equal(["b"], host.All<Ledger>().Select(l => l.Name));
    }

    [Fact]
    public async Task Execute_update_where_cannot_change_the_tenant_id()
    {
        using var host = Build(audit: false);
        var (scope, repo) = Open(host, A, null);
        using (scope)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                repo.ExecuteUpdateWhereAsync(i => i.Number == "A-1", s => s.SetProperty(i => i.TenantId, B), cancellationToken: Ct));
            Assert.Contains("BypassTenantChecks", error.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TenantDbContext>().Invoices
                .ExecuteUpdateAsync(s => s.SetProperty(i => EF.Property<string>(i, "TenantId"), B), Ct)); // also outside the repository
            // reading TenantId in a value is fine
            Assert.Equal(2, await repo.ExecuteUpdateWhereAsync(_ => true, s => s.SetProperty(i => i.Number, i => i.TenantId), cancellationToken: Ct));
        }
        Assert.Equal(A, host.All<Invoice>().Single(i => i.Amount == 10).TenantId);
    }

    [Fact]
    public async Task Bypass_tenant_checks_does_not_open_set_based_tenant_id_writes_but_tracked_moves_work()
    {
        using var host = Build(audit: false);
        var (scope, repo) = Open(host, A, null);
        using (scope)
        {
            var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
            var number = "A-1"; // captured: the same query shape every time
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                repo.ExecuteUpdateWhereAsync(i => i.Number == number, s => s.SetProperty(i => i.TenantId, B), cancellationToken: Ct));
            using (db.BypassTenantChecks())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    repo.ExecuteUpdateWhereAsync(i => i.Number == number, s => s.SetProperty(i => i.TenantId, B), cancellationToken: Ct));
                (await db.Invoices.SingleAsync(i => i.Number == number, Ct)).TenantId = B; // tracked, checked by the save guard
                await db.SaveChangesAsync(Ct);
            }
        }

        Assert.Equal(B, host.All<Invoice>().Single(i => i.Number == "A-1").TenantId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_update_tenant_id_is_rejected_whatever_BlockCrossTenantWrites_and_whatever_compiled_first(bool falseFirst)
    {
        // EF Core's compiled query cache is shared by every container of the process, so the decision must not depend on
        // the options of the host that compiled the shape first
        async Task Reject(bool block)
        {
            using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy<TestTenant>(o => o.BlockCrossTenantWrites = block).WithSoftDelete(),
                Registration.Context, services => services.AddScoped<UserHolder>());
            SeedInvoices(host.Context(null));
            var (scope, repo) = Open(host, A, null);
            using (scope)
            {
                var number = "A-1"; // captured: one query shape for both hosts
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    repo.ExecuteUpdateWhereAsync(i => i.Number == number, s => s.SetProperty(i => i.TenantId, B), cancellationToken: Ct));
            }
        }

        await Reject(falseFirst ? false : true);
        await Reject(falseFirst ? true : false);
    }

    [Fact]
    public async Task Execute_update_of_a_non_tenant_entity_is_not_affected_by_the_tenant_rule()
    {
        using var host = Build(audit: false);
        var db = host.Context(A);
        db.Currencies.Add(new Currency { Code = "EUR" });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(1, await db.Currencies.ExecuteUpdateAsync(s => s.SetProperty(c => c.Code, "USD"), Ct));
    }

    [Fact]
    public async Task Execute_update_cannot_change_a_tenant_id_that_is_part_of_a_composite_key()
    {
        using var host = TenantHost.Build<CompositeTenantDbContext>();
        using (var seed = host.Context(null))
        using (seed.BypassTenantChecks())
        {
            seed.Lines.Add(new TenantLine { TenantId = A, Code = "x", Qty = 1 });
            await seed.SaveChangesAsync(Ct);
        }

        var db = host.Context(A);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Lines.ExecuteUpdateAsync(s => s.SetProperty(l => l.TenantId, B), Ct));
        Assert.Equal(1, await db.Lines.ExecuteUpdateAsync(s => s.SetProperty(l => l.Qty, 5), Ct));
    }

    [Fact]
    public async Task Soft_delete_where_guard_works_without_the_soft_delete_filter()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<NoSoftDeleteFilterContext>().UseSqlite(connection).Options;
        await using var db = new NoSoftDeleteFilterContext(options);
        await db.Database.EnsureCreatedAsync(Ct);
        var before = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        db.Notes.AddRange(new TenantNote { Id = 1, Text = "live" }, new TenantNote { Id = 2, Text = "gone", IsDeleted = true, DeletedAt = before, DeletedBy = "old" });
        await db.SaveChangesAsync(Ct);

        var repo = new BaseRepository<TenantNote, int>(db);
        Assert.Equal(1, await repo.SoftDeleteWhereAsync(_ => true, Ct));
        var gone = await db.Notes.AsNoTracking().SingleAsync(n => n.Id == 2, Ct);
        Assert.Equal((before, "old"), (gone.DeletedAt, gone.DeletedBy));
    }

    [Fact]
    public async Task Unmapped_soft_delete_properties_fail_with_a_clear_message()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<SkippedSoftDeleteContext>().UseSqlite(connection).Options;
        await using var db = new SkippedSoftDeleteContext(options);
        var repo = new BaseRepository<Draft, int>(db);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SoftDeleteWhereAsync(_ => true, Ct));
        Assert.Contains("IsDeleted", error.Message);
    }
}
