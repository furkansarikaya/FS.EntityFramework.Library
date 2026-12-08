using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using static FS.EntityFramework.Library.Tests.MultiTenancy.TenantHost;

namespace FS.EntityFramework.Library.Tests.MultiTenancy;

/// <summary>
/// Change history (<c>WithChangeHistory()</c>) with <c>WithMultiTenancy()</c>: trail rows carry the tenant, are
/// filtered by it, and a save rejected by the tenant checks records nothing.
/// </summary>
public sealed class TenantAuditTrailTests
{
    private static TenantHarness<TrailTenantDbContext> Host() =>
        TenantHost.Build<TrailTenantDbContext>(b => b
            .WithMultiTenancy<TestTenant>()
            .WithAudit().WithChangeHistory().UsingStaticUser("auditor"));

    [Fact]
    public async Task Trail_rows_carry_the_tenant_and_each_tenant_reads_only_its_own_history()
    {
        using var host = Host();
        foreach (var tenant in new[] { A, B })
        {
            var db = host.Context(tenant);
            db.Add(new Invoice { Number = $"{tenant}-1" });
            db.Add(new Currency { Code = tenant }); // not a tenant entity: recorded for the current tenant
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal([(A, "Currency"), (A, "Invoice"), (B, "Currency"), (B, "Invoice")],
            host.All<AuditTrailEntry>().Select(e => (e.TenantId, e.EntityType.Split('.')[^1])).Order().ToList());

        var trail = await host.Context(A).Set<AuditTrailEntry>().ToListAsync(Ct);
        Assert.Equal(2, trail.Count);
        Assert.All(trail, e => Assert.Equal(A, e.TenantId));
        Assert.Equal(4, await host.Context(A).Set<AuditTrailEntry>().IgnoreTenantFilter().CountAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Context(null).Set<AuditTrailEntry>().ToListAsync(Ct));
    }

    [Fact]
    public async Task A_bypassed_cross_tenant_write_is_recorded_for_the_tenant_of_the_entity()
    {
        using var host = Host();
        var db = host.Context(A);
        using (db.BypassTenantChecks())
        {
            db.Add(new Invoice { Number = "for-b", TenantId = B });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(B, host.All<AuditTrailEntry>().Single().TenantId);
        Assert.Single(await host.Context(B).Set<AuditTrailEntry>().ToListAsync(Ct));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_save_rejected_by_the_tenant_checks_records_no_history(bool async)
    {
        using var host = Host();
        var db = host.Context(A);
        db.Add(new Invoice { Number = "foreign", TenantId = B });

        if (async)
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        else
            Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        Assert.Empty(db.ChangeTracker.Entries<AuditTrailEntry>());
        Assert.Empty(host.All<AuditTrailEntry>());
    }

    [Fact]
    public async Task A_save_rejected_by_the_second_check_records_no_history_either()
    {
        // the handler adds another tenant's invoice after the first check: the second check runs before the history
        using var host = TenantHost.Build<TrailTenantDbContext>(b => b
            .WithMultiTenancy<TestTenant>()
            .WithAudit().WithChangeHistory().UsingStaticUser("auditor")
            .WithDomainEvents().UsingDefaultDispatcher().WithHandler<LedgerOpened, LedgerOpenedHandler>().Complete());
        var db = host.Context(A);
        var ledger = new Ledger { Name = "main" };
        ledger.Open(B);
        db.Add(ledger);

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        Assert.Empty(db.ChangeTracker.Entries<AuditTrailEntry>());
        Assert.Empty(host.All<AuditTrailEntry>());
    }

    [Fact]
    public void Trail_rows_get_the_tenant_filter_and_token()
    {
        using var host = Host();
        var entityType = host.Context(null).Model.FindEntityType(typeof(AuditTrailEntry))!;

        Assert.Contains(entityType.GetDeclaredQueryFilters(), f => f.Key == TenantQueryFilter.Name);
        Assert.True(entityType.FindProperty(nameof(AuditTrailEntry.TenantId))!.IsConcurrencyToken);
        Assert.Equal(256, entityType.FindProperty(nameof(AuditTrailEntry.TenantId))!.GetMaxLength());
    }

    [Fact]
    public async Task Without_multi_tenancy_trail_rows_have_an_empty_tenant()
    {
        using var host = TenantHost.Build<TrailTenantDbContext>(b => b.WithAudit().WithChangeHistory().UsingStaticUser("u"));
        var db = host.Context(null);
        db.Add(new Currency { Code = "EUR" });
        await db.SaveChangesAsync(Ct);

        Assert.Equal("", (await db.Set<AuditTrailEntry>().SingleAsync(Ct)).TenantId);
    }
}

/// <summary>Tenant entities plus the change history table.</summary>
public class TrailTenantDbContext(DbContextOptions<TrailTenantDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Invoice>();
        modelBuilder.Entity<Currency>();
        modelBuilder.Entity<Ledger>().Ignore(l => l.DomainEvents);
        modelBuilder.ApplyAuditTrail();
    }
}
