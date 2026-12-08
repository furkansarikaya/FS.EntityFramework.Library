using System.Linq.Expressions;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Interfaces;
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static FS.EntityFramework.Library.Tests.MultiTenancy.TenantHost;

namespace FS.EntityFramework.Library.Tests.MultiTenancy;

/// <summary>
/// Hardening of <c>WithMultiTenancy()</c>: the tenant concurrency token (disconnected writes cannot reach another
/// tenant's row), the filter added by convention (no fail-open model), tenant identifier validation and normalization,
/// one tenant read per query, and the per-lease bypass state.
/// </summary>
public sealed class TenantHardeningTests
{
    private static TenantHarness<TenantDbContext> Seeded(Action<IFSEntityFrameworkBuilder>? configure = null, Registration registration = Registration.Context)
    {
        var host = TenantHost.Build<TenantDbContext>(configure ?? (b => b.WithMultiTenancy<TestTenant>().WithSoftDelete()), registration);
        SeedInvoices(host.Context(null));
        return host;
    }

    private static Invoice StoredB(TenantHarness<TenantDbContext> host) => host.All<Invoice>().Single(i => i.Number == "B-1");

    private static void AssertBUntouched(TenantHarness<TenantDbContext> host)
    {
        var row = StoredB(host);
        Assert.Equal((B, 40m, false), (row.TenantId, row.Amount, row.IsDeleted));
    }

    private static IRepository<Invoice, int> Repository(TenantHarness<TenantDbContext> host, string tenant) =>
        host.Scope(tenant).ServiceProvider.GetRequiredService<IUnitOfWork>().GetRepository<Invoice, int>();

    [Fact]
    public async Task GetByIdAsync_does_not_return_another_tenants_row_that_the_context_tracks()
    {
        // Regression: a DbSet.Find shortcut returned the tracked row without the "FS.Tenant" filter
        using var host = Seeded();
        var scope = host.Scope(A);
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        var foreign = await db.Invoices.IgnoreTenantFilter().SingleAsync(i => i.Number == "B-1", Ct); // tracked

        var repository = scope.ServiceProvider.GetRequiredService<IUnitOfWork>().GetRepository<Invoice, int>();
        Assert.Null(await repository.GetByIdAsync(foreign.Id, cancellationToken: Ct));
    }

    // ===== disconnected writes: the TenantId concurrency token =====

    [Fact]
    public void TenantId_is_a_concurrency_token_by_convention()
    {
        using var host = TenantHost.Build<TenantDbContext>();
        var model = host.Context(null).Model;

        Assert.True(model.FindEntityType(typeof(Invoice))!.FindProperty(nameof(ITenantEntity.TenantId))!.IsConcurrencyToken);
        Assert.True(model.FindEntityType(typeof(Ledger))!.FindProperty(nameof(ITenantEntity.TenantId))!.IsConcurrencyToken);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_disconnected_update_claiming_another_tenants_row_changes_nothing(bool async)
    {
        using var host = Seeded();
        var db = host.Context(A);
        db.Update(new Invoice { Id = StoredB(host).Id, Number = "pwned", Amount = 1, TenantId = A });

        if (async)
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(Ct));
        else
            Assert.Throws<DbUpdateConcurrencyException>(() => db.SaveChanges());
        AssertBUntouched(host);
    }

    [Fact]
    public async Task Repository_writes_of_a_detached_entity_cannot_reach_another_tenants_row()
    {
        using var host = Seeded();
        var bId = StoredB(host).Id;

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Repository(host, A).UpdateAsync(new Invoice { Id = bId, Number = "pwned", TenantId = A }, saveChanges: true, Ct));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Repository(host, A).BulkUpdateAsync([new Invoice { Id = bId, Number = "pwned", TenantId = A }], saveChanges: true, Ct));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Repository(host, A).DeleteAsync(new Invoice { Id = bId, TenantId = A }, saveChanges: true, Ct)); // soft delete
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Repository(host, A).HardDeleteAsync(new Invoice { Id = bId, TenantId = A }, saveChanges: true, Ct));
        AssertBUntouched(host);

        // a soft-deleted row of another tenant cannot be restored either
        var deletedId = host.All<Invoice>().Single(i => i.Number == "A-deleted").Id;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Repository(host, B).RestoreAsync(new Invoice { Id = deletedId, TenantId = B, IsDeleted = true }, saveChanges: true, Ct));
        Assert.True(host.All<Invoice>().Single(i => i.Id == deletedId).IsDeleted);
    }

    [Fact]
    public async Task HardDeleteAsync_by_id_bypasses_only_the_soft_delete_filter_not_the_tenant_filter()
    {
        // HardDeleteAsync(id) finds soft-deleted rows (regression), but never another tenant's row
        using var host = Seeded();
        var deletedId = host.All<Invoice>().Single(i => i.Number == "A-deleted").Id;

        await Repository(host, B).HardDeleteAsync(deletedId, saveChanges: true, Ct);
        Assert.Contains(host.All<Invoice>(), i => i.Id == deletedId); // tenant B cannot see A's row

        await Repository(host, A).HardDeleteAsync(deletedId, saveChanges: true, Ct);
        Assert.DoesNotContain(host.All<Invoice>(), i => i.Id == deletedId); // soft deleted, still purged
    }

    [Fact]
    public async Task With_optimistic_concurrency_a_disconnected_aggregate_write_is_a_ConcurrencyConflictException()
    {
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy<TestTenant>().WithOptimisticConcurrency());
        var seed = host.Context(B);
        seed.Add(new Ledger { Name = "b" });
        await seed.SaveChangesAsync(Ct);
        var stored = host.All<Ledger>().Single();

        var db = host.Context(A);
        var forged = new Ledger(stored.Id) { Name = "pwned", TenantId = A };
        db.Update(forged);
        db.Entry(forged).Property(l => l.Version).OriginalValue = stored.Version;

        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => db.SaveChangesAsync(Ct));
        Assert.Equal(("b", B), (host.All<Ledger>().Single().Name, host.All<Ledger>().Single().TenantId));
    }

    [Fact]
    public async Task The_write_check_is_ordinal_a_case_variant_of_the_tenant_is_another_tenant()
    {
        using var host = TenantHost.Build<TenantDbContext>();
        var db = host.Context(A);
        db.Add(new Invoice { Number = "upper", TenantId = A.ToUpperInvariant() });

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        Assert.Empty(host.All<Invoice>());
    }

    // ===== no fail-open model =====

    /// <summary>Declares its own filter under the reserved name.</summary>
    public sealed class SquattingDbContext(DbContextOptions<SquattingDbContext> options) : DbContext(options)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Invoice>().HasQueryFilter(TenantQueryFilter.Name, i => i.TenantId != null);
    }

    /// <summary>Applies the library filter, then replaces it with its own under the same name (the marker stays).</summary>
    public sealed class OverridingDbContext(DbContextOptions<OverridingDbContext> options) : DbContext(options)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Invoice>();
            modelBuilder.ApplyTenantQueryFilters(this);
            modelBuilder.Entity<Invoice>().HasQueryFilter(TenantQueryFilter.Name, i => i.TenantId != null);
        }
    }

    [Fact]
    public void An_application_filter_named_FS_Tenant_is_refused()
    {
        foreach (var build in new Func<IDisposable>[]
                 {
                     () => TenantHost.Build<SquattingDbContext>(),
                     () => TenantHost.Build<OverridingDbContext>(),
                 })
        {
            var ex = Assert.Throws<InvalidOperationException>(build);
            Assert.Contains("did not create", ex.Message);
        }

        // ApplyTenantQueryFilters itself refuses an existing application filter under the name
        var builder = new ModelBuilder();
        builder.Entity<Invoice>().Property(i => i.TenantId); // a bare ModelBuilder maps nothing by convention
        builder.Entity<Invoice>().HasQueryFilter(TenantQueryFilter.Name, i => i.TenantId != null);
        using var context = new DbContext(new DbContextOptionsBuilder().Options);
        Assert.Contains("did not create", Assert.Throws<InvalidOperationException>(() => builder.ApplyTenantQueryFilters(context)).Message);
    }

    [Fact]
    public void The_reserved_filter_needs_both_the_marker_and_the_library_expression()
    {
        using var context = new DbContext(new DbContextOptionsBuilder().Options);

        // the library's expression without the marker (set by hand)
        var unmarked = new ModelBuilder();
        var invoice = unmarked.Entity<Invoice>().Metadata;
        invoice.SetQueryFilter(TenantQueryFilter.Name, TenantQueryFilterExtensions.CreateFilter(typeof(Invoice), context));
        Assert.Throws<InvalidOperationException>(() => TenantQueryFilterExtensions.HasLibraryFilter(invoice));
        invoice.SetAnnotation(TenantQueryFilterExtensions.FilterMarker, true);
        Assert.True(TenantQueryFilterExtensions.HasLibraryFilter(invoice));

        // the marker with look-alike expressions, each one detail away from the library's
        var value = typeof(DbContextTenantExtensions).GetMethod(nameof(DbContextTenantExtensions.TenantFilterValue),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var current = typeof(DbContextTenantExtensions).GetMethod(nameof(DbContextTenantExtensions.GetCurrentTenantId))!;
        var e = Expression.Parameter(typeof(Invoice), "e");
        var other = Expression.Parameter(typeof(Invoice), "other");
        var tenantId = Expression.Property(e, nameof(Invoice.TenantId));
        var contextValue = Expression.Call(value, Expression.Constant(context, typeof(DbContext)));
        LambdaExpression[] lookAlikes =
        [
            Expression.Lambda(Expression.Equal(tenantId, Expression.Constant("tenant-alpha")), e),
            Expression.Lambda(Expression.Equal(Expression.Property(e, nameof(Invoice.Number)), contextValue), e),
            Expression.Lambda(Expression.NotEqual(tenantId, contextValue), e),
            Expression.Lambda(Expression.Equal(Expression.Property(other, nameof(Invoice.TenantId)), contextValue), e),
            Expression.Lambda(Expression.Equal(tenantId, Expression.Call(current, Expression.Constant(context, typeof(DbContext)))), e),
            Expression.Lambda(Expression.Equal(tenantId, Expression.Call(value, Expression.Constant(null, typeof(DbContext)))), e),
        ];
        foreach (var lookAlike in lookAlikes)
        {
            invoice.SetQueryFilter(TenantQueryFilter.Name, lookAlike);
            Assert.Throws<InvalidOperationException>(() => TenantQueryFilterExtensions.HasLibraryFilter(invoice));
        }

        invoice.SetQueryFilter(TenantQueryFilter.Name, TenantQueryFilterExtensions.CreateFilter(typeof(Invoice), context));
        invoice.SetAnnotation(TenantQueryFilterExtensions.FilterMarker, "yes");
        Assert.Throws<InvalidOperationException>(() => TenantQueryFilterExtensions.HasLibraryFilter(invoice));
    }

    [Fact]
    public async Task A_supplied_model_with_an_application_filter_under_the_name_is_refused()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        await using var plain = new SquattingDbContext(new DbContextOptionsBuilder<SquattingDbContext>().UseSqlite(connection).Options);

        // built without WithMultiTenancy(): the application's own "FS.Tenant" filter, as UseModel() would supply it
        var ex = Assert.Throws<InvalidOperationException>(() => FS.EntityFramework.Library.Infrastructure.TenantModelValidation.Validate(plain.Model));
        Assert.Contains("did not create", ex.Message);
    }

    [Fact]
    public async Task A_context_that_never_applies_the_filter_gets_it_by_convention()
    {
        using var host = TenantHost.Build<ForgetfulDbContext>(b => b.WithMultiTenancy<TestTenant>().WithSoftDelete());
        SeedInvoices(host.Context(null));

        Assert.Equal(["A-1", "A-2"], await host.Context(A).Invoices.OrderBy(i => i.Number).Select(i => i.Number).ToListAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Context(null).Invoices.ToListAsync(Ct));
    }

    [Fact]
    public async Task An_FSDbContext_without_the_service_provider_constructor_is_filtered_too()
    {
        using var host = TenantHost.Build<ForgetfulFsDbContext>();
        SeedInvoices(host.Context(null));

        Assert.Equal(3, await host.Context(A).Invoices.CountAsync(Ct)); // no soft delete filter here: A-deleted counts
        Assert.Equal(1, await host.Context(B).Invoices.CountAsync(Ct));
    }

    [Fact]
    public async Task A_model_without_the_tenant_filter_is_refused_before_any_query_or_save()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        await using var plain = new ForgetfulDbContext(new DbContextOptionsBuilder<ForgetfulDbContext>().UseSqlite(connection).Options);
        var model = plain.Model; // built without WithMultiTenancy(): no tenant filter

        using var host = TenantHost.Build<ForgetfulDbContext>(options: o => o.UseModel(model));
        var query = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Context(A).Invoices.ToListAsync(Ct));
        Assert.Contains("has no 'FS.Tenant' query filter", query.Message);

        var db = host.Context(A);
        db.Add(new Invoice { Number = "x" });
        var save = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        Assert.Contains("has no 'FS.Tenant' query filter", save.Message);
    }

    // ===== queries =====

    private static readonly Func<TenantDbContext, int> CountInvoices =
        EF.CompileQuery((TenantDbContext c) => c.Invoices.Count());

    private static readonly Func<TenantDbContext, int, Invoice?> InvoiceById =
        EF.CompileQuery((TenantDbContext c, int id) => c.Invoices.FirstOrDefault(i => i.Id == id));

    [Fact]
    public void Compiled_queries_use_the_tenant_of_the_executing_context()
    {
        using var host = Seeded();
        var bId = StoredB(host).Id;

        Assert.Equal(2, CountInvoices(host.Context(A)));
        Assert.Equal(1, CountInvoices(host.Context(B)));
        Assert.Null(InvoiceById(host.Context(A), bId));
        Assert.NotNull(InvoiceById(host.Context(B), bId));
        Assert.Throws<InvalidOperationException>(() => CountInvoices(host.Context(null)));
    }

    [Fact]
    public async Task FromSql_queries_are_tenant_filtered()
    {
        using var host = Seeded();

        Assert.Equal(2, await host.Context(A).Invoices.FromSqlRaw("SELECT * FROM Invoices").CountAsync(Ct));
    }

    [Fact]
    public async Task The_tenant_is_read_once_per_query()
    {
        var reads = 0;
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy(_ =>
        {
            Interlocked.Increment(ref reads);
            return A;
        }));
        var db = host.Context(null);
        await db.Invoices.ToListAsync(Ct); // compiles and runs
        reads = 0;

        await db.Invoices.ToListAsync(Ct);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ExecuteUpdate_honors_the_filter_and_rejects_tenant_id_writes_without_bypass()
    {
        using var host = Seeded();

        Assert.Equal(2, await host.Context(A).Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.Number, "upd"), Ct));
        Assert.Equal("B-1", StoredB(host).Number);
        // a set-based update that writes TenantId is always rejected, BypassTenantChecks() does not open it
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.Context(A).Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.TenantId, B), Ct));
        var mover = host.Context(A);
        using (mover.BypassTenantChecks())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                mover.Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.TenantId, B), Ct));
            // a deliberate move goes through tracked entities
            foreach (var invoice in await mover.Invoices.ToListAsync(Ct))
                invoice.TenantId = B;
            await mover.SaveChangesAsync(Ct);
        }

        Assert.Equal(3, host.All<Invoice>().Count(i => i.TenantId == B));
    }

    // ===== tenant identifier validation and normalization =====

    [Theory]
    [InlineData("tenant-alpha ")]
    [InlineData(" tenant-alpha")]
    [InlineData("tenant\u0001alpha")]
    [InlineData("tenant\nalpha")]
    [InlineData("tenant-alpha\u00A0")]     // no-break space (Zs) at the end
    [InlineData("tenant\u200Balpha")]      // zero-width space (Cf)
    [InlineData("tenant\u202Ealpha")]      // right-to-left override (Cf)
    [InlineData("tenant\u2028alpha")]      // line separator (Zl)
    [InlineData("tenant\u2029alpha")]      // paragraph separator (Zp)
    [InlineData("tenant\uDB40\uDC01alpha")] // language tag U+E0001 (Cf, a surrogate pair)
    [InlineData("tenant\u0085alpha")]      // next line (Cc)
    public async Task Padded_identifiers_and_control_characters_are_invalid(string tenant)
    {
        using var host = Seeded();

        var query = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Context(tenant).Invoices.ToListAsync(Ct));
        Assert.Contains("not valid", query.Message);
        Assert.DoesNotContain("alpha", query.Message);

        var db = host.Context(tenant);
        db.Add(new Invoice { Number = "x" });
        Assert.Contains("not valid", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct))).Message);

        using var lax = Seeded(b => b.WithMultiTenancy<TestTenant>(o => o.RequireTenant = false));
        Assert.Empty(await lax.Context(tenant).Invoices.ToListAsync(Ct)); // no tenant: matches nothing
        var laxDb = lax.Context(tenant);
        laxDb.Add(new Invoice { Number = "x" });
        Assert.Contains("no current tenant", (await Assert.ThrowsAsync<InvalidOperationException>(() => laxDb.SaveChangesAsync(Ct))).Message);
    }

    [Fact]
    public void Tenant_identifier_rules()
    {
        var options = new TenantOptions();
        foreach (var valid in new[] { "tenant-alpha", "tenant-ä", "テナント", "tenant-\uD83D\uDE00", "a b" })
            Assert.True(DbContextTenantExtensions.IsValidTenantId(valid, options), valid);
        foreach (var invalid in new[] { null, "", " ", "\u3000x", "x\u3000", "a\uD800b", "a\uDC00", "\uD83D", "a\u0000b",
                     "a\u00ADb", "a\uFEFFb", DbContextTenantExtensions.NoTenantSentinel })
            Assert.False(DbContextTenantExtensions.IsValidTenantId(invalid, options), invalid);

        options.ValidateTenantId = id => id != "tenant-alpha";
        Assert.False(DbContextTenantExtensions.IsValidTenantId("tenant-alpha", options));
        Assert.True(DbContextTenantExtensions.IsValidTenantId("tenant-beta", options));
    }

    [Fact]
    public async Task NormalizeTenantId_applies_to_reads_and_stamps()
    {
        using var host = Seeded(b => b.WithMultiTenancy<TestTenant>(o => o.NormalizeTenantId = id => id.Trim().ToLowerInvariant()));

        Assert.Equal(2, await host.Context(" TENANT-ALPHA ").Invoices.CountAsync(Ct)); // normalized before validation
        var db = host.Context("Tenant-Alpha");
        db.Add(new Invoice { Number = "stamped" });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(A, host.All<Invoice>().Single(i => i.Number == "stamped").TenantId);

        using var blank = Seeded(b => b.WithMultiTenancy<TestTenant>(o => o.NormalizeTenantId = _ => " "));
        Assert.Contains("no current tenant", (await Assert.ThrowsAsync<InvalidOperationException>(() => blank.Context(A).Invoices.ToListAsync(Ct))).Message);
    }

    [Fact]
    public async Task ValidateTenantId_rejects_identifiers()
    {
        using var host = Seeded(b => b.WithMultiTenancy<TestTenant>(o => o.ValidateTenantId = id => id.StartsWith("tenant-", StringComparison.Ordinal)));

        Assert.Equal(2, await host.Context(A).Invoices.CountAsync(Ct));
        Assert.Contains("not valid", (await Assert.ThrowsAsync<InvalidOperationException>(() => host.Context("other").Invoices.ToListAsync(Ct))).Message);
    }

    // ===== bypass state per lease =====

    [Fact]
    public async Task A_pooled_factory_context_returned_to_the_pool_drops_its_bypass()
    {
        // only the pool reset runs here: factory leases do not go through the context registration
        using var host = TenantHost.Build<TenantDbContext>(b => b.WithMultiTenancy(_ => AmbientTenant.Current), Registration.PooledFactory);
        var factory = host.Root.GetRequiredService<IDbContextFactory<TenantDbContext>>();
        AmbientTenant.Current = A;

        TenantDbContext first;
        await using (first = await factory.CreateDbContextAsync(Ct))
            _ = first.BypassTenantChecks(); // never disposed

        await using var second = await factory.CreateDbContextAsync(Ct);
        Assert.Same(first, second);
        second.Add(new Invoice { Number = "B-1", TenantId = B });
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.SaveChangesAsync(Ct));
        AmbientTenant.Current = null;
    }

    [Fact]
    public async Task A_context_instance_handed_out_again_by_a_registration_factory_drops_its_bypass()
    {
        // only the context registration wrapper runs here: the instance never goes back to a pool
        TenantDbContext? shared = null;
        var sharing = false; // Build() creates the schema with a context of its own, disposed right away
        using var host = TenantHost.Build<TenantDbContext>(services: s => s.AddScoped(sp =>
        {
            var options = sp.GetRequiredService<DbContextOptions<TenantDbContext>>();
            return sharing ? shared ??= new TenantDbContext(options) : new TenantDbContext(options);
        }));
        sharing = true;

        var first = host.Context(A);
        _ = first.BypassTenantChecks(); // never disposed
        var second = host.Context(A);
        Assert.Same(first, second);
        second.Add(new Invoice { Number = "B-1", TenantId = B });
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task A_late_dispose_of_an_old_lease_bypass_does_not_end_the_new_lease_bypass()
    {
        using var host = TenantHost.Build<TenantDbContext>(registration: Registration.Pool);
        IDisposable old;
        TenantDbContext first;
        using (var scope = host.Scope(A))
        {
            first = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
            old = first.BypassTenantChecks();
        }

        var next = host.Context(A);
        Assert.Same(first, next);
        using var current = next.BypassTenantChecks();
        old.Dispose(); // belongs to the earlier lease

        next.Add(new Invoice { Number = "B-1", TenantId = B });
        await next.SaveChangesAsync(Ct); // the new lease's bypass is still open
        Assert.Equal(B, host.All<Invoice>().Single().TenantId);
    }
}

/// <summary>Never calls ApplyTenantQueryFilters: the convention adds the filter.</summary>
public class ForgetfulDbContext(DbContextOptions<ForgetfulDbContext> options) : DbContext(options)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Invoice>().Property(i => i.TenantId).IsRequired(false);
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}

/// <summary>An FSDbContext created without the service provider (no library model configuration of its own).</summary>
public class ForgetfulFsDbContext(DbContextOptions<ForgetfulFsDbContext> options) : FSDbContext(options)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
}
