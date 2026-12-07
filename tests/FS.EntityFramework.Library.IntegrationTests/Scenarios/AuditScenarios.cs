using FS.EntityFramework.Library.FluentConfiguration;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// Audit timestamps written by the library (TimeProvider.GetUtcNow().UtcDateTime, Kind = Utc) and read back from
/// real columns. Documented provider differences:
/// PostgreSQL maps DateTime to <c>timestamp with time zone</c>, accepts only UTC values (the library's UTC values are
/// accepted), keeps microseconds (the 100 ns digit is dropped) and reads values back as Kind = Utc.
/// SQL Server maps DateTime to <c>datetime2</c> (7 digits: every tick kept) and reads values back as Kind = Unspecified.
/// </summary>
public abstract class AuditScenarios(DatabaseServer server) : ProviderTest(server)
{
    [Fact]
    public async Task Created_and_updated_timestamps_round_trip_with_the_provider_precision()
    {
        var host = Host(b => b.WithAudit().UsingStaticUser("alice"));
        var items = host.UnitOfWork.GetRepository<Item, int>();

        var item = await items.AddAsync(new Item { Id = 1, Name = "Audited" }, saveChanges: true, Ct);
        var created = IntegrationHost.Start.UtcDateTime; // 2030-01-02T03:04:05.1234567Z
        Assert.Equal(DateTimeKind.Utc, item.CreatedAt.Kind); // what the library wrote

        host.Time.Advance(TimeSpan.FromMilliseconds(1500) + TimeSpan.FromTicks(1));
        item.Name = "Audited again";
        await items.UpdateAsync(item, saveChanges: true, Ct);
        var updated = created.AddMilliseconds(1500).AddTicks(1);

        var stored = await host.FreshContext().Items.SingleAsync(Ct);
        Assert.Equal(Server.RoundTrip(created), stored.CreatedAt);
        Assert.Equal(Server.RoundTrip(updated), stored.UpdatedAt);
        Assert.Equal(Server.StoredDateTimeKind, stored.CreatedAt.Kind);
        Assert.Equal(Server.StoredDateTimeKind, stored.UpdatedAt!.Value.Kind);
        Assert.Equal("alice", stored.CreatedBy);
        Assert.Equal("alice", stored.UpdatedBy);
    }

    [Fact]
    public async Task Audit_columns_use_the_provider_date_time_type()
    {
        await using var db = NewContext();

        Assert.Equal(Server.ExpectedDateTimeColumnType, (await Column(db, "Items", "CreatedAt")).Type);
        Assert.Equal(Server.ExpectedDateTimeColumnType, (await Column(db, "Items", "UpdatedAt")).Type);
        Assert.Equal(Server.ExpectedDateTimeColumnType, (await Column(db, "Items", "DeletedAt")).Type);
    }
}

public sealed class PostgresAuditTests(DatabaseServers servers) : AuditScenarios(servers.Postgres);

public sealed class SqlServerAuditTests(DatabaseServers servers) : AuditScenarios(servers.SqlServer);
