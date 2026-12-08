using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.MultiTenancy;

// ===== model =====

/// <summary>Tenant entity, soft-deletable and audited. Its TenantId column is nullable on purpose (fail-closed tests).</summary>
public class Invoice : BaseAuditableEntity<int>, ITenantEntity, ISoftDelete
{
    public string Number { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

/// <summary>Derived type: filtered through its root <see cref="Invoice"/>.</summary>
public class CreditNote : Invoice
{
    public string Reason { get; set; } = string.Empty;
}

/// <summary>Tenant aggregate root (optimistic concurrency, domain events).</summary>
public class Ledger : AggregateRoot, ITenantEntity
{
    public Ledger() : base(TestHost.Start)
    {
    }

    public Ledger(Guid id) : base(id)
    {
    }

    public string Name { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Raises an event whose handler adds an invoice for <paramref name="invoiceTenant"/> in the same save.</summary>
    public void Open(string invoiceTenant) => RaiseDomainEvent(new LedgerOpened(invoiceTenant));
}

public sealed class LedgerOpened(string invoiceTenant) : DomainEvent
{
    public string InvoiceTenant { get; } = invoiceTenant;
}

/// <summary>Writes through the context of the save (resolved from the same scope).</summary>
public sealed class LedgerOpenedHandler(DbContext db, EventLog? log = null) : IDomainEventHandler<LedgerOpened>
{
    public Task Handle(LedgerOpened domainEvent, CancellationToken cancellationToken = default)
    {
        log?.Add("ledger-opened");
        db.Add(new Invoice { Number = "from-handler", TenantId = domainEvent.InvoiceTenant });
        return Task.CompletedTask;
    }
}

/// <summary>Not a tenant entity: never filtered, writable without a tenant.</summary>
public class Currency : BaseEntity<int>
{
    public string Code { get; set; } = string.Empty;
}

/// <summary>A plain DbContext that applies the library's filters itself (the manual API).</summary>
public class TenantDbContext(DbContextOptions<TenantDbContext> options) : DbContext(options)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<CreditNote> CreditNotes => Set<CreditNote>();
    public DbSet<Ledger> Ledgers => Set<Ledger>();
    public DbSet<Currency> Currencies => Set<Currency>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Invoice>().Property(i => i.TenantId).IsRequired(false);
        modelBuilder.Entity<CreditNote>();
        modelBuilder.Entity<Ledger>().Ignore(l => l.DomainEvents);
        modelBuilder.Entity<Currency>();
        modelBuilder.ApplyTenantQueryFilters(this);
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}

/// <summary>An FSDbContext: applies the tenant (and soft delete) filter from the container's configuration.</summary>
public class FsTenantDbContext(DbContextOptions<FsTenantDbContext> options, IServiceProvider serviceProvider)
    : FSDbContext(options, serviceProvider)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
}

/// <summary>Tenant entity whose primary key contains TenantId.</summary>
public class TenantLine : ITenantEntity
{
    public string TenantId { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public int Qty { get; set; }
}

/// <summary>Composite key (TenantId, Code).</summary>
public class CompositeTenantDbContext(DbContextOptions<CompositeTenantDbContext> options) : DbContext(options)
{
    public DbSet<TenantLine> Lines => Set<TenantLine>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantLine>().HasKey(l => new { l.TenantId, l.Code });
        modelBuilder.ApplyTenantQueryFilters(this);
    }
}

// ===== tenant sources =====

/// <summary>Scoped tenant source that a test sets per scope (like a tenant resolved by middleware).</summary>
public sealed class TestTenant : ITenantProvider
{
    public string? CurrentTenantId { get; set; }
}

/// <summary>Ambient tenant for contexts without a scope (IDbContextFactory): flows with the async context only.</summary>
public static class AmbientTenant
{
    private static readonly AsyncLocal<string?> Value = new();

    public static string? Current
    {
        get => Value.Value;
        set => Value.Value = value;
    }
}

// ===== host =====

public enum Registration
{
    Context,
    Pool,
    PooledFactory
}

/// <summary>
/// A real container with <c>AddFSEntityFramework&lt;TContext&gt;()</c> over a private SQLite in-memory database,
/// <c>ValidateScopes</c>, a fake clock and a command recorder. Nothing is shared between tests.
/// </summary>
public sealed class TenantHarness<TContext> : IDisposable where TContext : DbContext
{
    private readonly List<IServiceScope> _scopes = [];

    internal TenantHarness(SqliteConnection connection, ServiceProvider root, CommandCounter commands, FakeTimeProvider time)
    {
        Connection = connection;
        Root = root;
        Commands = commands;
        Time = time;
    }

    public SqliteConnection Connection { get; }
    public ServiceProvider Root { get; }
    public CommandCounter Commands { get; }
    public FakeTimeProvider Time { get; }

    /// <summary>A new scope whose <see cref="TestTenant"/> (when registered) is <paramref name="tenant"/>.</summary>
    public IServiceScope Scope(string? tenant)
    {
        var scope = Root.CreateScope();
        _scopes.Add(scope);
        if (scope.ServiceProvider.GetService<ITenantProvider>() is TestTenant testTenant)
            testTenant.CurrentTenantId = tenant;
        return scope;
    }

    /// <summary>The context of a new scope for <paramref name="tenant"/>.</summary>
    public TContext Context(string? tenant) => Scope(tenant).ServiceProvider.GetRequiredService<TContext>();

    /// <summary>Stored rows of every tenant, soft-deleted included, read past the library's filters.</summary>
    public List<T> All<T>(Func<IQueryable<T>, IQueryable<T>>? shape = null) where T : class
    {
        var db = Context(null);
        var query = db.Set<T>().IgnoreQueryFilters().AsNoTracking();
        return (shape?.Invoke(query) ?? query).ToList();
    }

    public void Dispose()
    {
        foreach (var scope in _scopes)
            scope.Dispose();
        Root.Dispose();
        Connection.Dispose();
    }
}

internal static class TenantHost
{
    public const string A = "tenant-alpha";
    public const string B = "tenant-beta";

    /// <summary>
    /// Builds a harness; <paramref name="configure"/> receives the builder (defaults to
    /// <c>WithMultiTenancy&lt;TestTenant&gt;()</c>), and the schema is created.
    /// </summary>
    public static TenantHarness<TContext> Build<TContext>(
        Action<IFSEntityFrameworkBuilder>? configure = null,
        Registration registration = Registration.Context,
        Action<IServiceCollection>? services = null,
        Action<DbContextOptionsBuilder>? options = null) where TContext : DbContext
    {
        var time = new FakeTimeProvider(TestHost.Start);
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var commands = new CommandCounter();

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<TimeProvider>(time);
        void Options(DbContextOptionsBuilder o)
        {
            o.UseSqlite(connection).AddInterceptors(commands);
            options?.Invoke(o);
        }
        switch (registration)
        {
            case Registration.Context: collection.AddDbContext<TContext>(Options); break;
            case Registration.Pool: collection.AddDbContextPool<TContext>(Options, poolSize: 1); break;
            case Registration.PooledFactory: collection.AddPooledDbContextFactory<TContext>(Options, poolSize: 1); break;
        }

        if (registration != Registration.PooledFactory)
            collection.AddScoped<DbContext>(sp => sp.GetRequiredService<TContext>());
        services?.Invoke(collection);

        var builder = collection.AddFSEntityFramework<TContext>();
        (configure ?? (b => b.WithMultiTenancy<TestTenant>()))(builder);
        builder.Build();

        var root = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var harness = new TenantHarness<TContext>(connection, root, commands, time);
        using (var scope = root.CreateScope())
        {
            var db = registration == Registration.PooledFactory
                ? scope.ServiceProvider.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContext()
                : scope.ServiceProvider.GetRequiredService<TContext>();
            db.Database.EnsureCreated();
            if (registration == Registration.PooledFactory)
                db.Dispose();
        }

        commands.Reset();
        return harness;
    }

    /// <summary>Stores two invoices of tenant A (one soft-deleted) and one of tenant B, past the write checks.</summary>
    public static void SeedInvoices(DbContext db)
    {
        using (db.BypassTenantChecks())
        {
            db.AddRange(
                new Invoice { Number = "A-1", Amount = 10, TenantId = A },
                new Invoice { Number = "A-2", Amount = 20, TenantId = A },
                new Invoice { Number = "A-deleted", Amount = 30, TenantId = A, IsDeleted = true },
                new Invoice { Number = "B-1", Amount = 40, TenantId = B });
            db.SaveChanges();
        }

        db.ChangeTracker.Clear();
    }
}
