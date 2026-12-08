using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// <c>WithMultiTenancy()</c> on real SQL: the named "FS.Tenant" filter is a parameter (one SQL text for every tenant,
/// no tenant value in it), combines with the soft delete filter, and writes are checked.
/// <para>
/// Provider difference (pinned, not papered over): the filter is a plain SQL equality, so it follows the column
/// collation. SQL Server's default collation ignores case, PostgreSQL's does not. The write checks compare ordinally on
/// both. TenantOptions.NormalizeTenantId closes the difference; padded identifiers are invalid.
/// </para>
/// Seed: alpha 1, 2 (live), 3 (deleted); beta 4.
/// </summary>
public abstract class TenantScenarios(DatabaseServer server) : ProviderTest(server)
{
    private const string Alpha = "tenant-alpha";
    private const string Beta = "tenant-beta";

    public sealed class CurrentTenant : ITenantProvider
    {
        public string? CurrentTenantId { get; set; }
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await SeedAsync(db => db.Accounts.AddRange(
            new Account { Id = 1, Name = "a1", TenantId = Alpha },
            new Account { Id = 2, Name = "a2", TenantId = Alpha },
            new Account { Id = 3, Name = "a3", TenantId = Alpha, IsDeleted = true },
            new Account { Id = 4, Name = "b4", TenantId = Beta }));
    }

    private IntegrationHost TenantHost(Action<TenantOptions>? configure = null) =>
        Host(b => b.WithMultiTenancy<CurrentTenant>(configure).WithSoftDelete());

    private static IntegrationDbContext Context(IntegrationHost host, string? tenant)
    {
        var scope = host.CreateScope();
        ((CurrentTenant)scope.ServiceProvider.GetRequiredService<ITenantProvider>()).CurrentTenantId = tenant;
        return scope.ServiceProvider.GetRequiredService<IntegrationDbContext>();
    }

    private static async Task<int[]> Ids(IQueryable<Account> query) =>
        await query.OrderBy(a => a.Id).Select(a => a.Id).ToArrayAsync(Ct);

    [Fact]
    public async Task Tenants_are_isolated_by_one_parameterized_query()
    {
        var host = TenantHost();

        AssertIds([1, 2], await Ids(Context(host, Alpha).Accounts));
        AssertIds([4], await Ids(Context(host, Beta).Accounts));

        var commands = host.Commands.Commands;
        Assert.Equal(2, commands.Count);
        Assert.Equal(commands[0], commands[1]);
        Assert.All(commands, sql => Assert.DoesNotContain("tenant-", sql));
        Assert.Contains(Alpha, host.Commands.ParameterValues);
        Assert.Contains(Beta, host.Commands.ParameterValues);
    }

    [Fact]
    public async Task Set_based_update_never_changes_the_tenant_id_and_set_based_writes_stay_in_the_tenant()
    {
        var host = TenantHost();
        var db = Context(host, Alpha);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.TenantId, Beta), Ct));
        Assert.Equal(2, await db.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.Name, "renamed"), Ct)); // live alpha rows only

        using (db.BypassTenantChecks())
        {
            // the bypass does not open set-based TenantId writes; a tracked move does
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                db.Accounts.Where(a => a.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(a => a.TenantId, Beta), Ct));
            (await db.Accounts.SingleAsync(a => a.Id == 1, Ct)).TenantId = Beta;
            await db.SaveChangesAsync(Ct);
        }

        var rows = await host.FreshContext().Accounts.IgnoreQueryFilters().OrderBy(a => a.Id).Select(a => a.Name + ":" + a.TenantId).ToArrayAsync(Ct);
        Assert.Equal(["renamed:" + Beta, "renamed:" + Alpha, "a3:" + Alpha, "b4:" + Beta], rows);
    }

    [Fact]
    public async Task Keyset_pages_and_GetById_stay_inside_the_tenant()
    {
        var host = TenantHost();
        var scope = host.CreateScope();
        ((CurrentTenant)scope.ServiceProvider.GetRequiredService<ITenantProvider>()).CurrentTenantId = Alpha;
        var accounts = scope.ServiceProvider.GetRequiredService<FS.EntityFramework.Library.UnitOfWorks.IUnitOfWork>()
            .GetRepository<Account, int>();

        var walked = new List<int>();
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < 5; pageNumber++)
        {
            var page = await accounts.GetKeysetPagedAsync(1, cursor, null, keys => keys.Descending(a => a.Name), cancellationToken: Ct);
            walked.AddRange(page.Items.Select(a => a.Id));
            if (!page.HasNext) break;
            cursor = page.LastCursor;
        }
        AssertIds([2, 1], walked); // a3 is soft deleted, b4 belongs to beta

        // a row of another tenant that this context tracks (loaded around the filter) is not returned by id
        var db = scope.ServiceProvider.GetRequiredService<IntegrationDbContext>();
        await db.Accounts.IgnoreTenantFilter().SingleAsync(a => a.Id == 4, Ct);
        Assert.Null(await accounts.GetByIdAsync(4, cancellationToken: Ct));
        Assert.NotNull(await accounts.GetByIdAsync(1, cancellationToken: Ct));
    }

    [Fact]
    public async Task Soft_delete_bypasses_keep_the_tenant_and_IgnoreTenantFilter_keeps_soft_delete()
    {
        var host = TenantHost();

        AssertIds([1, 2, 3], await Ids(Context(host, Alpha).Accounts.IncludeDeleted()));
        AssertIds([3], await Ids(Context(host, Alpha).Accounts.OnlyDeleted()));
        AssertIds([], await Ids(Context(host, Beta).Accounts.OnlyDeleted()));
        AssertIds([1, 2, 4], await Ids(Context(host, Beta).Accounts.IgnoreTenantFilter()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Ids(Context(host, null).Accounts));
    }

    [Fact]
    public async Task Writes_are_stamped_and_cross_tenant_writes_rejected()
    {
        var host = TenantHost();
        var db = Context(host, Beta);
        db.Accounts.Add(new Account { Id = 5, Name = "b5" });
        await db.SaveChangesAsync(Ct);

        var foreign = Context(host, Beta);
        (await foreign.Accounts.IgnoreTenantFilter().SingleAsync(a => a.Id == 1, Ct)).Name = "hijacked";
        await Assert.ThrowsAsync<InvalidOperationException>(() => foreign.SaveChangesAsync(Ct));

        var stored = await NewContext().Accounts.IgnoreQueryFilters().OrderBy(a => a.Id).Select(a => a.Id + ":" + a.TenantId + ":" + a.Name).ToListAsync(Ct);
        Assert.Equal(["1:tenant-alpha:a1", "2:tenant-alpha:a2", "3:tenant-alpha:a3", "4:tenant-beta:b4", "5:tenant-beta:b5"], stored);
    }

    [Fact]
    public async Task The_filter_follows_the_column_collation_and_the_write_checks_are_ordinal()
    {
        var host = TenantHost();
        var upper = Context(host, Alpha.ToUpperInvariant());

        int[] expected = Server.CaseInsensitiveStringComparison ? [1, 2] : [];
        AssertIds(expected, await Ids(upper.Accounts));

        var row = await upper.Accounts.IgnoreTenantFilter().SingleAsync(a => a.Id == 1, Ct);
        row.Name = "changed";
        await Assert.ThrowsAsync<InvalidOperationException>(() => upper.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task NormalizeTenantId_closes_the_collation_difference()
    {
        var host = TenantHost(o => o.NormalizeTenantId = id => id.ToLowerInvariant());

        AssertIds([1, 2], await Ids(Context(host, Alpha.ToUpperInvariant()).Accounts)); // both providers
        var db = Context(host, "Tenant-Beta");
        (await db.Accounts.SingleAsync(a => a.Id == 4, Ct)).Name = "b4-changed";
        await db.SaveChangesAsync(Ct);
        Assert.Equal("b4-changed", await NewContext().Accounts.IgnoreQueryFilters().Where(a => a.Id == 4).Select(a => a.Name).SingleAsync(Ct));
    }

    [Fact]
    public async Task Padded_tenant_identifiers_are_invalid_instead_of_matching_by_padding_rules()
    {
        // SQL Server compares 'tenant-alpha ' = 'tenant-alpha' as equal (trailing blanks are ignored)
        var host = TenantHost();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Ids(Context(host, Alpha + " ").Accounts));
        Assert.Contains("not valid", ex.Message);
    }

    [Fact]
    public async Task A_disconnected_update_of_another_tenants_row_affects_no_row()
    {
        var host = TenantHost();
        var db = Context(host, Beta);
        db.Accounts.Update(new Account { Id = 1, Name = "pwned", TenantId = Beta });

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(Ct));
        Assert.Equal("a1:tenant-alpha", await NewContext().Accounts.IgnoreQueryFilters().Where(a => a.Id == 1).Select(a => a.Name + ":" + a.TenantId).SingleAsync(Ct));
    }

    [Fact]
    public async Task A_case_variant_tenant_writes_through_a_case_insensitive_collation_unless_normalized()
    {
        static Account Forged() => new() { Id = 1, Name = "pwned", TenantId = "TENANT-ALPHA" };
        async Task<string> Stored() =>
            await NewContext().Accounts.IgnoreQueryFilters().Where(a => a.Id == 1).Select(a => a.Name + ":" + a.TenantId).SingleAsync(Ct);

        // normalized: "TENANT-ALPHA" is tenant-alpha, and an explicitly given TenantId is not normalized but compared
        // ordinally, so the forged spelling is rejected before any SQL on both providers
        var normalized = Context(TenantHost(o => o.NormalizeTenantId = id => id.ToLowerInvariant()), "TENANT-ALPHA");
        normalized.Accounts.Update(Forged());
        await Assert.ThrowsAsync<InvalidOperationException>(() => normalized.SaveChangesAsync(Ct));
        Assert.Equal("a1:tenant-alpha", await Stored());

        // not normalized: "TENANT-ALPHA" is a tenant of its own; the write check passes (its own spelling), and the
        // TenantId concurrency token follows the column collation
        var variant = Context(TenantHost(), "TENANT-ALPHA");
        variant.Accounts.Update(Forged());
        if (Server.CaseInsensitiveStringComparison)
        {
            // pinned risk (SQL Server default collation): WHERE TenantId = 'TENANT-ALPHA' matches tenant-alpha's row
            await variant.SaveChangesAsync(Ct);
            Assert.Equal("pwned:TENANT-ALPHA", await Stored());
        }
        else
        {
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => variant.SaveChangesAsync(Ct));
            Assert.Equal("a1:tenant-alpha", await Stored());
        }
    }

    /// <summary>Its own context type: the model, and with it the warning, is built once per context type.</summary>
    public sealed class WarningContext(DbContextOptions<WarningContext> options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
    }

    private sealed class Logs : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Logs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries)
                    owner.Entries.Add((category, logLevel, formatter(state, exception)));
            }
        }
    }

    [Fact]
    public async Task The_collation_warning_is_logged_on_SQL_Server_only()
    {
        var logs = new Logs();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs));
        services.AddDbContext<WarningContext>(o => Server.UseProvider(o, ConnectionString));
        services.AddFSEntityFramework<WarningContext>().WithMultiTenancy<CurrentTenant>().Build();
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = root.CreateAsyncScope();
        _ = scope.ServiceProvider.GetRequiredService<WarningContext>().Model;

        var warnings = logs.Entries.Where(e => e.Category == "FS.EntityFramework.Library.MultiTenancy" && e.Level == LogLevel.Warning).ToList();
        if (Server.CaseInsensitiveStringComparison)
            Assert.Contains("Account", Assert.Single(warnings).Message);
        else
            Assert.Empty(warnings);
    }
}

public sealed class PostgresTenantTests(DatabaseServers servers) : TenantScenarios(servers.Postgres);

public sealed class SqlServerTenantTests(DatabaseServers servers) : TenantScenarios(servers.SqlServer);
