using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static FS.EntityFramework.Library.Tests.MultiTenancy.TenantHost;

namespace FS.EntityFramework.Library.Tests.MultiTenancy;

/// <summary>
/// <c>WithMultiTenancy()</c> writes: stamping added entities, rejecting cross-tenant writes on save (sync and async),
/// the explicit bypass, and the interplay with audit, soft delete, domain events and optimistic concurrency.
/// </summary>
public sealed class TenantWriteGuardTests
{
    public enum Save { Sync, Async }

    private static Task SaveAsync(DbContext db, Save save)
    {
        if (save == Save.Async)
            return db.SaveChangesAsync(Ct);
        db.SaveChanges();
        return Task.CompletedTask;
    }

    private static async Task<InvalidOperationException> RejectedAsync(DbContext db, Save save)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(db, save));
        Assert.DoesNotContain(A, ex.Message); // no tenant values in messages
        Assert.DoesNotContain(B, ex.Message);
        return ex;
    }

    private static void AssertCrossTenant(InvalidOperationException ex, string entityType = nameof(Invoice))
    {
        Assert.Contains($"'{entityType}'", ex.Message);
        Assert.Contains("does not belong to the current tenant", ex.Message);
    }

    private static void AssertInvalidTenantId(InvalidOperationException ex)
    {
        Assert.Contains("'Invoice'", ex.Message);
        Assert.Contains("TenantId is not a valid tenant identifier", ex.Message);
    }

    private static TenantHarness<TenantDbContext> Seeded(Action<IFSEntityFrameworkBuilder>? configure = null)
    {
        var host = TenantHost.Build<TenantDbContext>(configure ?? (b => b.WithMultiTenancy<TestTenant>().WithSoftDelete()));
        SeedInvoices(host.Context(null));
        return host;
    }

    private static Invoice Stored(TenantHarness<TenantDbContext> host, string number) =>
        host.All<Invoice>().Single(i => i.Number == number);

    // ===== stamping =====

    [Theory, InlineData(Save.Sync), InlineData(Save.Async)]
    public async Task Added_entities_without_a_tenant_get_the_current_one(Save save)
    {
        using var host = TenantHost.Build<TenantDbContext>();
        var db = host.Context(A);
        var invoice = new Invoice { Number = "new" };
        var own = new Invoice { Number = "explicit", TenantId = A };
        db.AddRange(invoice, own);
        await SaveAsync(db, save);

        Assert.Equal(A, invoice.TenantId);
        Assert.Equal([A, A], host.All<Invoice>().Select(i => i.TenantId));
    }

    [Theory, InlineData(Save.Sync), InlineData(Save.Async)]
    public async Task Without_a_tenant_saving_a_tenant_entity_throws_and_writes_nothing(Save save)
    {
        using var host = TenantHost.Build<TenantDbContext>();
        var db = host.Context(null);
        db.Add(new Invoice { Number = "new" });

        var ex = await RejectedAsync(db, save);
        Assert.Contains("no current tenant", ex.Message);
        Assert.Empty(host.All<Invoice>());

        var other = host.Context(null); // not a tenant entity: no tenant needed
        other.Add(new Currency { Code = "EUR" });
        await SaveAsync(other, save);
        Assert.Single(host.All<Currency>());
    }

    [Fact]
    public async Task StampOnAdd_off_leaves_the_tenant_to_the_application()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy<TestTenant>(o => o.StampOnAdd = false));
        var db = host.Context(A);
        db.Add(new Invoice { Number = "unstamped" });

        AssertInvalidTenantId(await RejectedAsync(db, Save.Async)); // '' is not a tenant

        using var lax = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy<TestTenant>(o =>
        {
            o.StampOnAdd = false;
            o.BlockCrossTenantWrites = false;
        }));
        var laxDb = lax.Context(null);
        laxDb.Add(new Invoice { Number = "unstamped" });
        await laxDb.SaveChangesAsync(Ct);
        Assert.Equal("", lax.All<Invoice>().Single().TenantId);
    }

    [Fact]
    public async Task StampOnAdd_without_checks_still_requires_a_tenant_to_stamp()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy<TestTenant>(o => o.BlockCrossTenantWrites = false));
        var db = host.Context(null);
        db.Add(new Invoice { Number = "new" });
        Assert.Contains("no current tenant", (await RejectedAsync(db, Save.Async)).Message);

        var other = host.Context(A);
        other.Add(new Invoice { Number = "foreign", TenantId = B }); // checks off: allowed
        other.Add(new Invoice { Number = "stamped" });
        await other.SaveChangesAsync(Ct);
        Assert.Equal([B, A], host.All<Invoice>(q => q.OrderBy(i => i.Id)).Select(i => i.TenantId));
    }

    // ===== cross-tenant writes =====

    [Theory, InlineData(Save.Sync), InlineData(Save.Async)]
    public async Task Adding_an_entity_of_another_tenant_is_rejected(Save save)
    {
        using var host = TenantHost.Build<TenantDbContext>();
        var db = host.Context(A);
        db.AddRange(new Invoice { Number = "own" }, new Invoice { Number = "foreign", TenantId = B });

        AssertCrossTenant(await RejectedAsync(db, save));
        Assert.Empty(host.All<Invoice>());
    }

    [Theory, InlineData(Save.Sync), InlineData(Save.Async)]
    public async Task Modifying_an_entity_of_another_tenant_is_rejected(Save save)
    {
        using var host = Seeded();
        var db = host.Context(A);
        var foreign = await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct);
        foreign.Amount = 999;

        AssertCrossTenant(await RejectedAsync(db, save));
        Assert.Equal(40, Stored(host, "B-1").Amount);

        // a detached update of another tenant's row (Update(), no query) is rejected as well
        var detached = host.Context(A);
        detached.Update(new Invoice { Id = Stored(host, "B-1").Id, Number = "B-1", Amount = 1, TenantId = B });
        AssertCrossTenant(await RejectedAsync(detached, save));
        Assert.Equal(40, Stored(host, "B-1").Amount);
    }

    [Theory, InlineData(Save.Sync), InlineData(Save.Async)]
    public async Task Deleting_an_entity_of_another_tenant_is_rejected_soft_and_hard(Save save)
    {
        using var soft = Seeded();
        var db = soft.Context(A);
        db.Remove(await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct));
        AssertCrossTenant(await RejectedAsync(db, save));
        Assert.False(Stored(soft, "B-1").IsDeleted);

        using var hard = Seeded(b => b.WithMultiTenancy<TestTenant>());
        var hardDb = hard.Context(A);
        hardDb.Remove(await hardDb.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct));
        AssertCrossTenant(await RejectedAsync(hardDb, save));
        Assert.Contains(hard.All<Invoice>(), i => i.Number == "B-1");
    }

    [Theory, InlineData(Save.Sync), InlineData(Save.Async)]
    public async Task Own_entities_are_written_soft_deleted_and_deleted(Save save)
    {
        using var host = Seeded();
        var db = host.Context(A);
        var invoices = await db.Invoices.OrderBy(i => i.Number).ToListAsync(Ct);
        invoices[0].Amount = 11;
        db.Remove(invoices[1]);
        await SaveAsync(db, save);

        Assert.Equal(11, Stored(host, "A-1").Amount);
        Assert.True(Stored(host, "A-2").IsDeleted);
    }

    [Theory, InlineData(Save.Sync), InlineData(Save.Async)]
    public async Task Moving_an_entity_to_another_tenant_is_rejected_both_ways(Save save)
    {
        using var host = Seeded();

        // own row moved away
        var db = host.Context(A);
        (await db.Invoices.SingleAsync(i => i.Number == "A-1", Ct)).TenantId = B;
        AssertCrossTenant(await RejectedAsync(db, save));

        // another tenant's row moved in: the stored (original) tenant counts, not only the new value
        var other = host.Context(A);
        (await other.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct)).TenantId = A;
        AssertCrossTenant(await RejectedAsync(other, save));

        Assert.Equal(A, Stored(host, "A-1").TenantId);
        Assert.Equal(B, Stored(host, "B-1").TenantId);
    }

    [Fact]
    public async Task Modified_entities_are_rejected_without_a_tenant()
    {
        using var host = Seeded();
        var db = host.Context(null);
        var invoice = await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "A-1", Ct);
        invoice.Amount = 1;

        Assert.Contains("no current tenant", (await RejectedAsync(db, Save.Async)).Message);
    }

    [Fact]
    public async Task BlockCrossTenantWrites_off_allows_cross_tenant_writes()
    {
        using var host = Seeded(b => b.WithMultiTenancy<TestTenant>(o => o.BlockCrossTenantWrites = false));
        var db = host.Context(A);
        (await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct)).Amount = 41;
        db.Add(new Invoice { Number = "B-2", TenantId = B });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(41, Stored(host, "B-1").Amount);
        Assert.Equal(B, Stored(host, "B-2").TenantId);
    }

    // ===== bypass =====

    [Theory, InlineData(Save.Sync), InlineData(Save.Async)]
    public async Task BypassTenantChecks_allows_cross_tenant_writes_until_disposed(Save save)
    {
        using var host = Seeded();
        var db = host.Context(A);
        var foreign = await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct);

        using (db.BypassTenantChecks())
        {
            using (db.BypassTenantChecks()) // nested
                foreign.Amount = 41;
            foreign.TenantId = "tenant-gamma";
            db.Add(new Invoice { Number = "stamped" });     // still stamped with the current tenant
            db.Add(new Invoice { Number = "B-2", TenantId = B });
            await SaveAsync(db, save);
        }

        Assert.Equal(("tenant-gamma", 41m), (Stored(host, "B-1").TenantId, Stored(host, "B-1").Amount));
        Assert.Equal(A, Stored(host, "stamped").TenantId);
        Assert.Equal(B, Stored(host, "B-2").TenantId);

        var scope = db.BypassTenantChecks();
        scope.Dispose();
        scope.Dispose(); // idempotent: does not end another open bypass
        db.Add(new Invoice { Number = "B-3", TenantId = B });
        AssertCrossTenant(await RejectedAsync(db, save));
        Assert.Throws<ArgumentNullException>(() => ((DbContext)null!).BypassTenantChecks());
    }

    [Fact]
    public async Task A_second_scope_disposed_twice_does_not_end_an_open_bypass()
    {
        using var host = Seeded();
        var db = host.Context(A);
        using var open = db.BypassTenantChecks();
        var other = db.BypassTenantChecks();
        other.Dispose();
        other.Dispose();

        db.Add(new Invoice { Number = "B-2", TenantId = B });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(B, Stored(host, "B-2").TenantId);
    }

    [Fact]
    public async Task Without_a_tenant_the_bypass_writes_what_the_application_set()
    {
        using var host = TenantHost.Build<TenantDbContext>();
        var db = host.Context(null);
        using (db.BypassTenantChecks())
        {
            db.Add(new Invoice { Number = "B-1", TenantId = B });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(B, Stored(host, "B-1").TenantId);
    }

    public static TheoryData<Save, string?> InvalidWrittenTenantIds => new()
    {
        { Save.Sync, null }, { Save.Async, "" }, { Save.Sync, " " }, { Save.Async, B + " " }, { Save.Sync, " " + B },
        { Save.Async, "tenant-\u0007beta" }, { Save.Sync, "tenant-\u200Bbeta" }, { Save.Async, "tenant-\u2028beta" },
        { Save.Sync, DbContextTenantExtensions.NoTenantSentinel }, { Save.Async, "other-beta" }, // ValidateTenantId rejects
    };

    [Theory, MemberData(nameof(InvalidWrittenTenantIds))]
    public async Task The_bypass_still_rejects_an_invalid_TenantId(Save save, string? value)
    {
        using var host = Seeded(b => b.WithMultiTenancy<TestTenant>(o => o.ValidateTenantId = id => id.StartsWith("tenant-", StringComparison.Ordinal)));

        var added = host.Context(null); // nothing to stamp with
        using (added.BypassTenantChecks())
        {
            added.Add(new Invoice { Number = "bad", TenantId = value! });
            AssertInvalidTenantId(await RejectedAsync(added, save));
        }

        var moved = host.Context(A);
        var row = await moved.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct);
        using (moved.BypassTenantChecks())
        {
            row.TenantId = value!;
            AssertInvalidTenantId(await RejectedAsync(moved, save));
        }

        Assert.Equal(B, Stored(host, "B-1").TenantId);
        Assert.DoesNotContain(host.All<Invoice>(), i => i.Number == "bad");
    }

    [Fact]
    public async Task An_invalid_TenantId_is_rejected_without_the_bypass_too()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy<TestTenant>(o => o.BlockCrossTenantWrites = false));
        var db = host.Context(A);
        db.Add(new Invoice { Number = "padded", TenantId = A + " " }); // not normalized: compared and validated as given
        AssertInvalidTenantId(await RejectedAsync(db, Save.Async));
    }

    [Fact]
    public async Task A_stored_invalid_TenantId_does_not_block_other_changes_of_its_row_under_the_bypass()
    {
        using var host = Seeded();
        host.Context(A).Invoices.IgnoreQueryFilters().Where(i => i.Number == "B-1")
            .ExecuteUpdate(s => s.SetProperty(i => i.TenantId, " legacy")); // written before validation existed

        var db = host.Context(A);
        var row = await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct);
        using (db.BypassTenantChecks())
        {
            row.Amount = 7;
            await db.SaveChangesAsync(Ct);
            db.Remove(row);
            await db.SaveChangesAsync(Ct); // soft delete: an update that leaves TenantId as stored
        }

        Assert.Equal((" legacy", 7m, true), (Stored(host, "B-1").TenantId, Stored(host, "B-1").Amount, Stored(host, "B-1").IsDeleted));

        // a real delete writes no TenantId: a changed one is not validated
        using var plain = TenantHost.Build<TenantDbContext>();
        SeedInvoices(plain.Context(null));
        var other = plain.Context(A);
        var foreign = await other.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct);
        using (other.BypassTenantChecks())
        {
            foreign.TenantId = " ";
            other.Remove(foreign);
            await other.SaveChangesAsync(Ct);
        }

        Assert.DoesNotContain(plain.All<Invoice>(), i => i.Number == "B-1");
    }

    // ===== interplay =====

    [Fact]
    public async Task Audit_values_are_not_written_for_a_rejected_save_and_are_for_an_accepted_one()
    {
        using var host = Seeded(b => b.WithMultiTenancy<TestTenant>().WithAudit().UsingStaticUser("auditor"));
        var db = host.Context(A);
        var foreign = await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct);
        foreign.Amount = 1;
        AssertCrossTenant(await RejectedAsync(db, Save.Async));
        Assert.Null(Stored(host, "B-1").UpdatedBy);

        var own = host.Context(A);
        var invoice = new Invoice { Number = "new" };
        own.Add(invoice);
        await own.SaveChangesAsync(Ct);
        var stored = Stored(host, "new");
        Assert.Equal((A, "auditor"), (stored.TenantId, stored.CreatedBy));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Entities_added_by_domain_event_handlers_are_stamped_and_checked(bool foreign)
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b
            .WithMultiTenancy<TestTenant>()
            .WithDomainEvents().UsingDefaultDispatcher().WithHandler<LedgerOpened, LedgerOpenedHandler>().Complete());
        var db = host.Context(A);
        var ledger = new Ledger { Name = "main" };
        ledger.Open(foreign ? B : "");
        db.Add(ledger);

        if (foreign)
        {
            AssertCrossTenant(await RejectedAsync(db, Save.Async));
            Assert.Empty(host.All<Invoice>());
            Assert.Empty(host.All<Ledger>());
        }
        else
        {
            await db.SaveChangesAsync(Ct);
            Assert.Equal(("from-handler", A), host.All<Invoice>().Select(i => (i.Number, i.TenantId)).Single());
            Assert.Equal(A, host.All<Ledger>().Single().TenantId);
        }
    }

    [Fact]
    public async Task A_rejected_async_save_runs_no_domain_event_handler()
    {
        var log = new EventLog();
        using var host = TenantHost.Build<TenantDbContext>(b => b
                .WithMultiTenancy<TestTenant>()
                .WithDomainEvents().UsingDefaultDispatcher().WithHandler<LedgerOpened, LedgerOpenedHandler>().Complete(),
            services: s => s.AddSingleton(log));
        var db = host.Context(A);
        var ledger = new Ledger { Name = "foreign", TenantId = B };
        ledger.Open("");
        db.Add(ledger);

        AssertCrossTenant(await RejectedAsync(db, Save.Async), nameof(Ledger));
        Assert.Empty(log.Entries); // checked before the handlers run, so they have no side effects to undo
    }

    [Fact]
    public async Task Optimistic_concurrency_versions_own_writes_and_a_cross_tenant_write_changes_no_version()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy<TestTenant>().WithOptimisticConcurrency());
        var seed = host.Context(B);
        seed.Add(new Ledger { Name = "b" });
        await seed.SaveChangesAsync(Ct);
        var id = host.All<Ledger>().Single().Id;

        var foreign = host.Context(A);
        var ledger = await foreign.Ledgers.IgnoreTenantFilter().SingleAsync(l => l.Id == id, Ct);
        ledger.Name = "hijacked";
        AssertCrossTenant(await RejectedAsync(foreign, Save.Async), nameof(Ledger));
        Assert.Equal(("b", 1L), (host.All<Ledger>().Single().Name, host.All<Ledger>().Single().Version));

        // own writes: versioned, and a conflict between two contexts of the same tenant is still a conflict
        var first = host.Context(B);
        var second = host.Context(B);
        (await first.Ledgers.SingleAsync(Ct)).Name = "first";
        (await second.Ledgers.SingleAsync(Ct)).Name = "second";
        await first.SaveChangesAsync(Ct);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => second.SaveChangesAsync(Ct));
        Assert.Equal(("first", 2L), (host.All<Ledger>().Single().Name, host.All<Ledger>().Single().Version));
    }

    [Fact]
    public async Task The_tenant_source_can_be_a_resolver_over_the_scope_services()
    {
        using var host = TenantHost.Build<TenantDbContext>(
            b => b.WithMultiTenancy(sp => sp.GetRequiredService<TestTenant>().CurrentTenantId),
            services: s => s.AddScoped<TestTenant>());
        var scope = host.Scope(null);
        scope.ServiceProvider.GetRequiredService<TestTenant>().CurrentTenantId = A;
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        db.Add(new Invoice { Number = "new" });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(A, Stored(host, "new").TenantId);
        Assert.Single(await db.Invoices.ToListAsync(Ct));
    }
}
