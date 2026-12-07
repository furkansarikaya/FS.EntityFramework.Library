using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static FS.EntityFramework.Library.Tests.MultiTenancy.TenantHost;

namespace FS.EntityFramework.Library.Tests.MultiTenancy;

/// <summary>
/// The SQL Server collation warning of <c>WithMultiTenancy()</c>: logged once per model when the provider is SQL Server,
/// <see cref="TenantOptions.NormalizeTenantId"/> is not set and a tenant root's TenantId has no explicit collation.
/// </summary>
public sealed class TenantCollationWarningTests
{
    private const string SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";

    private static IReadOnlyList<LogRecord> Warnings(LogCapture logs) =>
        logs.Entries.Where(e => e.Category == TenantCollationWarning.Category && e.Level == LogLevel.Warning).ToList();

    private static IReadOnlyList<LogRecord> Check(Action<ModelBuilder>? configure, string? provider, TenantOptions? options)
    {
        var builder = new ModelBuilder();
        builder.Entity<Invoice>().Property(i => i.TenantId);
        builder.Entity<Ledger>().Property(l => l.TenantId);
        builder.Entity<Currency>(); // not a tenant entity
        configure?.Invoke(builder);

        var logs = new LogCapture();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        TenantCollationWarning.Check(builder.Model, provider, options, factory.CreateLogger(TenantCollationWarning.Category));
        return Warnings(logs);
    }

    [Fact]
    public void Warns_on_SQL_Server_without_normalization_or_a_TenantId_collation()
    {
        var warning = Assert.Single(Check(null, SqlServer, new TenantOptions()));
        Assert.Contains("Invoice, Ledger", warning.Message);
        Assert.Contains("NormalizeTenantId", warning.Message);
        Assert.DoesNotContain("Currency", warning.Message);

        Assert.Single(Check(null, SqlServer, null)); // options unknown: no normalization known either

        // only the roots without an explicit collation are named
        var partial = Assert.Single(Check(b => b.Entity<Ledger>().Property(l => l.TenantId).UseCollation("Latin1_General_100_BIN2"),
            SqlServer, new TenantOptions()));
        Assert.Contains("Invoice", partial.Message);
        Assert.DoesNotContain("Ledger", partial.Message);
    }

    [Fact]
    public void Does_not_warn_with_normalization_a_collation_or_another_provider()
    {
        Assert.Empty(Check(null, SqlServer, new TenantOptions { NormalizeTenantId = id => id.ToLowerInvariant() }));
        Assert.Empty(Check(b =>
        {
            b.Entity<Invoice>().Property(i => i.TenantId).UseCollation("Latin1_General_100_BIN2");
            b.Entity<Ledger>().Property(l => l.TenantId).UseCollation("Latin1_General_100_BIN2");
        }, SqlServer, new TenantOptions()));
        Assert.Empty(Check(null, "Npgsql.EntityFrameworkCore.PostgreSQL", new TenantOptions()));
        Assert.Empty(Check(null, "Microsoft.EntityFrameworkCore.Sqlite", new TenantOptions()));
        Assert.Empty(Check(null, null, new TenantOptions()));
    }

    /// <summary>SQLite under SQL Server's provider name: the convention passes the provider and the options through.</summary>
    private sealed class SqlServerNamedProvider : IDatabaseProvider
    {
        public string Name => SqlServer;

        public bool IsConfigured(IDbContextOptions options) => true;
    }

    // one context type per test: the model, and with it the warning, is built once per context type
    public sealed class WarnedDbContext(DbContextOptions<WarnedDbContext> options) : DbContext(options)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();
    }

    public sealed class NormalizedDbContext(DbContextOptions<NormalizedDbContext> options) : DbContext(options)
    {
        public DbSet<Invoice> Invoices => Set<Invoice>();
    }

    [Fact]
    public void The_model_convention_warns_once_per_model()
    {
        var logs = new LogCapture();
        using (var host = TenantHost.Build<WarnedDbContext>(services: s => s.AddSingleton<ILoggerProvider>(logs),
                   options: o => o.ReplaceService<IDatabaseProvider, SqlServerNamedProvider>()))
        {
            _ = host.Context(A).Model;
            _ = host.Context(B).Model;
        }

        Assert.Contains("Invoice", Assert.Single(Warnings(logs)).Message);

        var normalizedLogs = new LogCapture();
        using var normalized = TenantHost.Build<NormalizedDbContext>(
            b => b.WithMultiTenancy<TestTenant>(o => o.NormalizeTenantId = id => id.ToLowerInvariant()),
            services: s => s.AddSingleton<ILoggerProvider>(normalizedLogs),
            options: o => o.ReplaceService<IDatabaseProvider, SqlServerNamedProvider>());
        _ = normalized.Context(A).Model;
        Assert.Empty(Warnings(normalizedLogs));
    }
}
