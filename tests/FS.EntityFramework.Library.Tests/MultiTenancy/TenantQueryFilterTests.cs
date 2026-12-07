using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static FS.EntityFramework.Library.Tests.MultiTenancy.TenantHost;

namespace FS.EntityFramework.Library.Tests.MultiTenancy;

/// <summary>
/// <c>WithMultiTenancy()</c> reads: the named <c>"FS.Tenant"</c> filter, parameterized by the executing context, with
/// a fail-closed behavior when there is no tenant.
/// </summary>
public sealed class TenantQueryFilterTests
{
    private static TenantHarness<TenantDbContext> Seeded(Action<IFSEntityFrameworkBuilder>? configure = null)
    {
        var host = TenantHost.Build<TenantDbContext>(configure ?? (b => b.WithMultiTenancy<TestTenant>().WithSoftDelete()));
        SeedInvoices(host.Context(null));
        host.Commands.Reset();
        return host;
    }

    [Fact]
    public async Task Each_tenant_sees_only_its_own_rows_sync_and_async()
    {
        using var host = Seeded();

        Assert.Equal(["A-1", "A-2"], await host.Context(A).Invoices.OrderBy(i => i.Number).Select(i => i.Number).ToListAsync(Ct));
        Assert.Equal(["B-1"], host.Context(B).Invoices.Select(i => i.Number).ToList());
        Assert.Equal(2, host.Context(A).Invoices.Count());
        Assert.Equal(0, await host.Context("tenant-gamma").Invoices.CountAsync(Ct));
        Assert.Null(await host.Context(B).Invoices.FirstOrDefaultAsync(i => i.Number == "A-1", Ct));
    }

    [Fact]
    public async Task The_tenant_is_a_parameter_one_query_plan_serves_every_tenant()
    {
        using var host = Seeded();

        var a = await host.Context(A).Invoices.Where(i => i.Amount > 0).Select(i => i.Number).ToListAsync(Ct);
        var b = await host.Context(B).Invoices.Where(i => i.Amount > 0).Select(i => i.Number).ToListAsync(Ct);

        Assert.Equal(["A-1", "A-2"], a.Order());
        Assert.Equal(["B-1"], b);
        var commands = host.Commands.Commands;
        Assert.Equal(2, commands.Count);
        Assert.Equal(commands[0], commands[1]); // same SQL text for both tenants: the cached plan
        Assert.All(commands, sql => Assert.DoesNotContain("tenant-", sql));
        Assert.Contains(A, host.Commands.ParameterValues);
        Assert.Contains(B, host.Commands.ParameterValues);
    }

    [Fact]
    public async Task The_tenant_is_read_again_for_every_query_of_one_context()
    {
        using var host = Seeded();
        var scope = host.Scope(A);
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        var tenant = (TestTenant)scope.ServiceProvider.GetRequiredService<ITenantProvider>();

        Assert.Equal(2, await db.Invoices.CountAsync(Ct));
        tenant.CurrentTenantId = B;
        Assert.Equal(1, await db.Invoices.CountAsync(Ct));
    }

    [Fact]
    public async Task Without_a_tenant_a_query_on_tenant_entities_throws_by_default()
    {
        using var host = Seeded();

        foreach (var missing in new[] { null, "", "   " })
        {
            var db = host.Context(missing);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Invoices.ToListAsync(Ct));
            Assert.Contains("no current tenant", ex.Message);
            Assert.Throws<InvalidOperationException>(() => db.Invoices.Count());
            Assert.Empty(await db.Currencies.ToListAsync(Ct)); // not a tenant entity: no tenant needed
        }
    }

    [Fact]
    public async Task Without_a_tenant_and_RequireTenant_off_nothing_matches_not_even_rows_without_a_tenant()
    {
        using var host = Seeded(b => b.WithMultiTenancy<TestTenant>(o => o.RequireTenant = false).WithSoftDelete());
        await using (var command = host.Connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Invoices (Number, Amount, TenantId, IsDeleted, Discriminator, CreatedAt) VALUES ('orphan', 1, NULL, 0, 'Invoice', '2030-01-01')";
            await command.ExecuteNonQueryAsync(Ct);
        }

        Assert.Equal(5, host.All<Invoice>().Count);
        Assert.Empty(await host.Context(null).Invoices.ToListAsync(Ct));
        Assert.Empty(host.Context("").Invoices.ToList());
        Assert.Equal(2, await host.Context(A).Invoices.CountAsync(Ct));
    }

    [Fact]
    public async Task IgnoreTenantFilter_bypasses_only_the_tenant_filter()
    {
        using var host = Seeded();

        var all = await host.Context(A).Invoices.IgnoreTenantFilter().OrderBy(i => i.Number).Select(i => i.Number).ToListAsync(Ct);
        Assert.Equal(["A-1", "A-2", "B-1"], all); // the soft-deleted row stays hidden

        // works without a current tenant too (administrative reads)
        Assert.Equal(3, await host.Context(null).Invoices.IgnoreTenantFilter().CountAsync(Ct));
        Assert.Throws<ArgumentNullException>(() => ((IQueryable<Invoice>)null!).IgnoreTenantFilter());
    }

    [Fact]
    public async Task Soft_delete_bypasses_keep_the_tenant_filter()
    {
        using var host = Seeded();
        var db = host.Context(B);

        Assert.Equal(["B-1"], await db.Invoices.IncludeDeleted().Select(i => i.Number).ToListAsync(Ct));
        Assert.Empty(await db.Invoices.OnlyDeleted().ToListAsync(Ct));
        Assert.Equal(["A-deleted"], await host.Context(A).Invoices.OnlyDeleted().Select(i => i.Number).ToListAsync(Ct));
        Assert.Equal(3, await host.Context(A).Invoices.IncludeDeleted().CountAsync(Ct));
    }

    [Fact]
    public async Task Derived_types_are_filtered_through_their_root()
    {
        using var host = TenantHost.Build<TenantDbContext>();
        using (var db = host.Context(A))
        {
            db.Add(new CreditNote { Number = "CN-A", Reason = "r" });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(["CN-A"], await host.Context(A).CreditNotes.Select(c => c.Number).ToListAsync(Ct));
        Assert.Empty(await host.Context(B).CreditNotes.ToListAsync(Ct));
    }

    [Fact]
    public async Task FSDbContext_applies_the_tenant_filter_with_the_soft_delete_filter()
    {
        using var host = TenantHost.Build<FsTenantDbContext>(b => b.WithMultiTenancy<TestTenant>().WithSoftDelete());
        SeedInvoices(host.Context(null));

        var filters = host.Context(A).Model.FindEntityType(typeof(Invoice))!.GetDeclaredQueryFilters().Select(f => f.Key).Order();
        Assert.Equal([SoftDeleteQueryFilter.Name, TenantQueryFilter.Name], filters);
        Assert.Equal(["A-1", "A-2"], await host.Context(A).Invoices.OrderBy(i => i.Number).Select(i => i.Number).ToListAsync(Ct));
        Assert.Equal(["B-1"], await host.Context(B).Invoices.Select(i => i.Number).ToListAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Context(null).Invoices.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_model_with_the_tenant_filter_but_no_multi_tenancy_configuration_fails_clearly()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithSoftDelete());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Context(null).Invoices.ToListAsync(Ct));
        Assert.Contains("WithMultiTenancy", ex.Message);
    }

    [Fact]
    public async Task A_context_with_options_but_without_the_container_reads_no_tenant()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        await using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(Ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Invoices.ToListAsync(Ct));
        Assert.Contains("WithMultiTenancy", ex.Message);
        Assert.Throws<ArgumentNullException>(() => ((DbContext)null!).GetCurrentTenantId());
    }
}
