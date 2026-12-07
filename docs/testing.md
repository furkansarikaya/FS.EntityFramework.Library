# Testing

## Testing your application

Every timestamp the library produces comes from the `TimeProvider` in your container: audit columns, GUID v7 and ULID
key timestamps, metric durations. Replace it with `FakeTimeProvider` (package
`Microsoft.Extensions.TimeProvider.Testing`; the library does not depend on it) and those values become exact and
repeatable (to the millisecond: keys generated while the fake clock stands still share their timestamp and are not in
creation order; advance it between inserts when order matters). Nothing in the library waits on a real clock, so
tests never need `Task.Delay`.

```csharp
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions; // namespace retained in core
using FS.EntityFramework.Library.UnitOfWorks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

public class Order : BaseAuditableEntity<Guid>
{
    public string Number { get; set; } = string.Empty;
}

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
}

public sealed class OrderAuditTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Start);
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ServiceProvider _root;

    public OrderAuditTests()
    {
        _connection.Open();                                   // the in-memory database lives as long as the connection

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);           // the only clock the library sees
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddFSEntityFramework<AppDbContext>()
            .WithAudit().UsingStaticUser("alice")
            .WithGuidV7()
            .Build();

        _root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = _root.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Update_sets_UpdatedAt_from_the_clock()
    {
        using var scope = _root.CreateScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var orders = uow.GetRepository<Order, Guid>();

        var order = await orders.AddAsync(new Order { Number = "A-1" });
        await uow.SaveChangesAsync();

        _time.Advance(TimeSpan.FromMinutes(5));               // no waiting: time moves only here
        order.Number = "A-2";
        await uow.SaveChangesAsync();

        Assert.Equal(Start.UtcDateTime, order.CreatedAt);
        Assert.Equal(Start.AddMinutes(5).UtcDateTime, order.UpdatedAt);
        Assert.Equal("alice", order.UpdatedBy);
        Assert.Equal(Start, DateTimeOffset.FromUnixTimeMilliseconds(GuidV7Milliseconds(order.Id)));
    }

    // The first 48 bits of a GUID v7 are the Unix time in milliseconds (big-endian)
    private static long GuidV7Milliseconds(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return ((long)bytes[0] << 40) | ((long)bytes[1] << 32) | ((long)bytes[2] << 24) |
               ((long)bytes[3] << 16) | ((long)bytes[4] << 8) | bytes[5];
    }

    public void Dispose()
    {
        _root.Dispose();
        _connection.Dispose();
    }
}
```

Tips:

- **One connection (and database) per test.** SQLite in-memory databases are private to their connection, so tests can
  run in parallel without sharing state.
- **Register the fake clock as `TimeProvider`**, before or after `AddFSEntityFramework` (the library registers
  `TimeProvider.System` with `TryAddSingleton`; a later `AddSingleton` also wins because the last registration is
  resolved).
- **Domain events and aggregates:** the protected `DomainEvent(DateTime occurredOn)` constructor
  (`class OrderShipped(...) : DomainEvent(shippedAt)`) and `AggregateRoot(DateTimeOffset createdAt)` take the time
  explicitly; the parameterless constructors use `TimeProvider.System`. Pass `time.GetUtcNow()` in code that
  must be deterministic.
- **Event handlers:** handlers run during `SaveChangesAsync`. When a test must observe a handler mid-flight, gate it
  with a `TaskCompletionSource` instead of sleeping.
- **Use `SaveChangesAsync`** in tests that raise domain events; synchronous `SaveChanges()` refuses pending events with
  handlers (see [Domain events](configuration/domain-events.md#synchronous-savechanges)).
- **Real databases:** behavior that depends on the provider (collation, precision, GUID order) can only be tested on
  that provider; see [Database providers](providers.md). Testcontainers works well for this.

## This repository's test suites

| Project | What | Database |
|---|---|---|
| `tests/FS.EntityFramework.Library.Tests` | main suite: every feature, deterministic, coverage-gated | SQLite in-memory |
| `tests/FS.EntityFramework.Library.IntegrationTests` | provider behavior, every scenario on both servers | PostgreSQL + SQL Server via Testcontainers (Docker) |

Both use xunit v3 on Microsoft.Testing.Platform (opted in by `global.json`).

```bash
# main suite
dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release

# one class / one method
dotnet test --project tests/FS.EntityFramework.Library.Tests -- --filter-class "FS.EntityFramework.Library.Tests.SoftDelete.SoftDeleteTests"
dotnet test --project tests/FS.EntityFramework.Library.Tests -- --filter-method "*Restore*"

# coverage and the CI gates
rm -rf TestResults && dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release \
  --results-directory $PWD/TestResults -- --coverage --coverage-output-format cobertura \
  --coverage-output coverage.cobertura.xml --coverage-settings $PWD/tests/coverage.runsettings
python3 tests/coverage_report.py TestResults/coverage.cobertura.xml --files --min-line 90 --min-branch 85 \
  --diff-base main --min-diff-line 90

# integration suite (needs Docker)
dotnet test --project tests/FS.EntityFramework.Library.IntegrationTests -c Release
```

CI runs the main suite with `TZ=Asia/Kathmandu` (UTC+05:45, no daylight saving time): on a UTC runner local time and
UTC cannot be told apart, so code that reads a value as local time would pass by accident. Run it the same way locally
when you touch date handling:

```bash
TZ=Asia/Kathmandu dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release
```

The SQL Server image is published for linux/amd64 only. On an Apple Silicon machine it runs under Docker Desktop's
Rosetta emulation; if it cannot start there, its tests are skipped with the reason. Set `FSEF_SQLSERVER=skip` to skip
them explicitly. CI (`CI` or `GITHUB_ACTIONS` set to `true`/`1`) ignores the switch, so SQL Server is never skipped in CI.

The rules the suites follow (no real waiting, fixed durations, flaky tests are bugs) are in
[CONTRIBUTING.md](../CONTRIBUTING.md#tests).
