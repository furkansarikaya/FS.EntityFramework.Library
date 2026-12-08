using System.Data.SqlTypes;
using System.Diagnostics;
using DotNet.Testcontainers.Configurations;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace FS.EntityFramework.Library.IntegrationTests.Infrastructure;

/// <summary>
/// One database server container per provider per test run, owned by the <see cref="DatabaseServers"/> assembly
/// fixture: started once before the first test and removed after the last. Each test class gets its own database on it,
/// created up front (<see cref="PrepareAsync"/>).
/// </summary>
public abstract class DatabaseServer
{
    /// <summary>Guards container startup against a hung Docker daemon; a healthy start takes seconds.</summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(5);

    public abstract string Name { get; }

    /// <summary>The pinned image: the same server version on every machine and in CI.</summary>
    public abstract string Image { get; }

    /// <summary>Why this provider's tests are skipped on this host, or <see langword="null"/> when they run.</summary>
    public string? SkipReason { get; private set; }

    /// <summary>Time the container took to start (reported once, as a diagnostic message).</summary>
    public TimeSpan StartupTime { get; private set; }

    // ===== Provider facts the scenarios assert (documented provider differences) =====

    /// <summary>Whether <c>LIKE</c>/<c>Contains</c> ignore case under the server's default collation.</summary>
    public abstract bool CaseInsensitiveStringComparison { get; }

    /// <summary>The <see cref="DateTimeKind"/> a <see cref="DateTime"/> column is read back with.</summary>
    public abstract DateTimeKind StoredDateTimeKind { get; }

    /// <summary>The value a <see cref="DateTime"/> column reads back for <paramref name="written"/> (precision).</summary>
    public abstract DateTime RoundTrip(DateTime written);

    /// <summary>Order of Guid keys under the server's ORDER BY (uniqueidentifier and uuid sort differently).</summary>
    public abstract IEnumerable<Guid> OrderAsServer(IEnumerable<Guid> ids);

    /// <summary>(data type, max length) of a column, as INFORMATION_SCHEMA reports it.</summary>
    public abstract (string Type, int? Length) ExpectedUlidColumn { get; }

    public abstract string ExpectedDateTimeColumnType { get; }

    // ===== Connection =====

    public abstract string ConnectionString(string database);

    public abstract void UseProvider(DbContextOptionsBuilder options, string connectionString);

    protected abstract Task StartContainerAsync(CancellationToken cancellationToken);

    protected abstract ValueTask DisposeContainerAsync();

    /// <summary>Returns a skip reason when this host cannot run the image, before any container is started.</summary>
    protected virtual Task<string?> CheckHostAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>
    /// Called when the container failed to start. Returns a skip reason only when the failure is explained by the
    /// host (an image built for another CPU architecture); otherwise the exception fails the run.
    /// </summary>
    protected virtual string? ExplainStartupFailure(Exception exception) => null;

    private readonly Dictionary<string, ClassDatabase> _databases = new(StringComparer.Ordinal);

    /// <summary>Time spent creating the class databases and warming up (reported once).</summary>
    public TimeSpan PrepareTime { get; private set; }

    /// <summary>The database of the test class <paramref name="testClassName"/> (created by <see cref="PrepareAsync"/>).</summary>
    public ClassDatabase DatabaseFor(string testClassName) =>
        _databases.TryGetValue(testClassName, out var database)
            ? database
            : throw new InvalidOperationException($"No database was prepared for test class '{testClassName}'.");

    /// <summary>Starts the container, or sets <see cref="SkipReason"/> when this host cannot run its image.</summary>
    public async Task StartAsync(ITestContext context)
    {
        using var timeout = new CancellationTokenSource(StartupTimeout);
        SkipReason = await CheckHostAsync(timeout.Token);
        if (SkipReason != null)
        {
            context.SendDiagnosticMessage($"[{Name}] skipped: {SkipReason}");
            return;
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            await StartContainerAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            SkipReason = ExplainStartupFailure(ex);
            if (SkipReason == null)
                throw;
            await DisposeContainerAsync(); // remove the container that could not start
            context.SendDiagnosticMessage($"[{Name}] skipped: {SkipReason}");
            return;
        }

        StartupTime = Stopwatch.GetElapsedTime(started);
        context.SendDiagnosticMessage($"[{Name}] container {Image} started in {StartupTime.TotalSeconds:F1} s");
    }

    /// <summary>
    /// Creates one database (schema included) per test class, in parallel, and runs <paramref name="warmUp"/> on an
    /// extra database, so no test pays for database creation or first-use compilation (stable test durations).
    /// </summary>
    public async Task PrepareAsync(ITestContext context, IReadOnlyList<string> testClassNames,
        Func<DatabaseServer, string, Task> warmUp, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var created = await Task.WhenAll(testClassNames.Select(async name =>
            (Name: name, Database: await ClassDatabase.CreateAsync(this, ClassDatabase.DatabaseName(name), cancellationToken))));
        foreach (var (name, database) in created)
            _databases.Add(name, database);

        var warmUpDatabase = await ClassDatabase.CreateAsync(this, "fsef_warmup", cancellationToken);
        await warmUp(this, warmUpDatabase.ConnectionString);

        PrepareTime = Stopwatch.GetElapsedTime(started);
        context.SendDiagnosticMessage(
            $"[{Name}] {testClassNames.Count} class databases created and warmed up in {PrepareTime.TotalSeconds:F1} s");
    }

    public async ValueTask DisposeAsync()
    {
        if (SkipReason == null)
            await DisposeContainerAsync();
    }

    /// <summary>The Docker daemon's CPU architecture (for example x86_64 or aarch64).</summary>
    protected static async Task<string> GetDockerArchitectureAsync(CancellationToken cancellationToken)
    {
        using var client = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty).Build();
        var info = await client.System.GetSystemInfoAsync(cancellationToken);
        return info.Architecture;
    }
}

/// <summary>PostgreSQL (multi-architecture image: runs natively on amd64 and arm64).</summary>
public sealed class PostgresServer : DatabaseServer
{
    private PostgreSqlContainer? _container;

    public override string Name => "PostgreSQL";
    public override string Image => "postgres:17.6";

    // Default collation is deterministic: LIKE and = are case-sensitive
    public override bool CaseInsensitiveStringComparison => false;

    // timestamptz is read back as UTC
    public override DateTimeKind StoredDateTimeKind => DateTimeKind.Utc;

    // timestamptz has microsecond precision; Npgsql drops the 100 ns digit
    public override DateTime RoundTrip(DateTime written) =>
        new(written.Ticks - written.Ticks % 10, DateTimeKind.Utc);

    // uuid compares its 16 bytes in RFC 4122 (string) order
    public override IEnumerable<Guid> OrderAsServer(IEnumerable<Guid> ids) =>
        ids.OrderBy(id => id.ToString(), StringComparer.Ordinal);

    public override (string Type, int? Length) ExpectedUlidColumn => ("character varying", 26);
    public override string ExpectedDateTimeColumnType => "timestamp with time zone";

    public override string ConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(_container!.GetConnectionString()) { Database = database }.ConnectionString;

    public override void UseProvider(DbContextOptionsBuilder options, string connectionString) =>
        options.UseNpgsql(connectionString);

    protected override async Task StartContainerAsync(CancellationToken cancellationToken)
    {
        _container = new PostgreSqlBuilder(Image)
            // Durability is irrelevant for a throw-away server; without fsync CREATE DATABASE and commits are faster
            .WithCommand("-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off")
            .Build();
        await _container.StartAsync(cancellationToken);
    }

    protected override async ValueTask DisposeContainerAsync()
    {
        if (_container != null)
            await _container.DisposeAsync();
    }
}

/// <summary>
/// SQL Server. Its image is published for linux/amd64 only. On an amd64 Docker host (CI: ubuntu-latest) it always
/// runs and any startup failure fails the run. On another architecture (Apple Silicon: aarch64) it runs under
/// emulation when Docker provides it (Docker Desktop with Rosetta); only when it then cannot start are the SQL Server
/// tests skipped, with the reason. <c>FSEF_SQLSERVER=skip</c> skips them explicitly (never honored on CI).
/// </summary>
public sealed class SqlServerServer : DatabaseServer
{
    public const string SkipVariable = "FSEF_SQLSERVER";

    private MsSqlContainer? _container;
    private string? _architecture;

    public override string Name => "SQL Server";
    public override string Image => "mcr.microsoft.com/mssql/server:2022-CU21-ubuntu-22.04";

    // Default collation SQL_Latin1_General_CP1_CI_AS: case-insensitive
    public override bool CaseInsensitiveStringComparison => true;

    // datetime2 carries no kind: read back as Unspecified
    public override DateTimeKind StoredDateTimeKind => DateTimeKind.Unspecified;

    // datetime2(7) keeps every tick
    public override DateTime RoundTrip(DateTime written) => DateTime.SpecifyKind(written, DateTimeKind.Unspecified);

    // uniqueidentifier compares bytes 10-15 first, then 8-9, 6-7, 4-5, 0-3 (SqlGuid implements the same order)
    public override IEnumerable<Guid> OrderAsServer(IEnumerable<Guid> ids) => ids.OrderBy(id => new SqlGuid(id));

    public override (string Type, int? Length) ExpectedUlidColumn => ("nvarchar", 26);
    public override string ExpectedDateTimeColumnType => "datetime2";

    // GitHub Actions, or any CI that follows the common CI=true / CI=1 convention: the skip switch is ignored there
    private static bool OnCi =>
        IsSet("GITHUB_ACTIONS") || IsSet("CI");

    private static bool IsSet(string variable) =>
        Environment.GetEnvironmentVariable(variable)?.Trim() is { } value
        && (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1");

    public override string ConnectionString(string database) =>
        new SqlConnectionStringBuilder(_container!.GetConnectionString()) { InitialCatalog = database }.ConnectionString;

    public override void UseProvider(DbContextOptionsBuilder options, string connectionString) =>
        options.UseSqlServer(connectionString);

    protected override async Task<string?> CheckHostAsync(CancellationToken cancellationToken)
    {
        if (!OnCi && string.Equals(Environment.GetEnvironmentVariable(SkipVariable), "skip", StringComparison.OrdinalIgnoreCase))
            return $"{SkipVariable}=skip is set.";

        _architecture = await GetDockerArchitectureAsync(cancellationToken);
        return null;
    }

    protected override async Task StartContainerAsync(CancellationToken cancellationToken)
    {
        _container = new MsSqlBuilder(Image).Build();
        await _container.StartAsync(cancellationToken);
    }

    protected override string? ExplainStartupFailure(Exception exception)
    {
        var amd64Host = _architecture is "x86_64" or "amd64";
        if (amd64Host || OnCi)
            return null; // the image is native here: a failure is a real failure

        return $"{Image} is published for linux/amd64 only and did not start on this {_architecture} Docker host " +
               $"({exception.GetType().Name}: {exception.Message.Split('\n')[0]}). Enable amd64 emulation " +
               $"(Docker Desktop: \"Use Rosetta for x86_64/amd64 emulation\") or set {SkipVariable}=skip.";
    }

    protected override async ValueTask DisposeContainerAsync()
    {
        if (_container != null)
            await _container.DisposeAsync();
    }
}
