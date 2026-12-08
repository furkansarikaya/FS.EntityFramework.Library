using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Audit;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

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

    [Fact]
    public async Task Change_history_json_round_trips_and_participates_in_the_explicit_transaction()
    {
        var host = Host(b => b.WithAudit().WithChangeHistory().UsingStaticUser("trail-user"));
        await using (var transaction = await host.Db.Database.BeginTransactionAsync(Ct))
        {
            host.Db.Items.Add(new Item { Id = 9901, Name = "before", Price = 12.3456m });
            await host.Db.SaveChangesAsync(Ct);

            var trail = await host.Db.Set<AuditTrailEntry>().AsNoTracking().SingleAsync(Ct);
            Assert.Equal(AuditTrailActions.Added, trail.Action);
            Assert.Equal("trail-user", trail.UserId);
            Assert.Equal("""{"Id":9901}""", trail.EntityKey);
            Assert.Equal(Server.RoundTrip(IntegrationHost.Start.UtcDateTime), trail.At);
            using var changes = JsonDocument.Parse(trail.Changes!);
            Assert.Equal("before", changes.RootElement.GetProperty("Name").GetString());
            Assert.Equal(12.3456m, changes.RootElement.GetProperty("Price").GetDecimal());

            await transaction.RollbackAsync(Ct);
        }

        await using var fresh = NewContext();
        Assert.False(await fresh.Items.IgnoreQueryFilters().AnyAsync(x => x.Id == 9901, Ct));
        Assert.Empty(await fresh.Set<AuditTrailEntry>().ToListAsync(Ct));
    }

    [Fact]
    public async Task Change_history_of_an_update_stores_old_and_new_values()
    {
        await SeedAsync(db => db.Items.Add(new Item { Id = 9902, Name = "before" }));
        var host = Host(b => b.WithAudit().WithChangeHistory().UsingStaticUser("trail-user"));
        var item = await host.Db.Items.SingleAsync(x => x.Id == 9902, Ct);
        item.Name = "after \"quoted\" ü";
        await host.Db.SaveChangesAsync(Ct);

        await using var fresh = NewContext();
        var trail = await fresh.Set<AuditTrailEntry>().SingleAsync(Ct);
        Assert.Equal(AuditTrailActions.Modified, trail.Action);
        using var changes = JsonDocument.Parse(trail.Changes!);
        Assert.Equal(["Name"], changes.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("before", changes.RootElement.GetProperty("Name").GetProperty("old").GetString());
        Assert.Equal("after \"quoted\" ü", changes.RootElement.GetProperty("Name").GetProperty("new").GetString());
    }

    [Fact]
    public async Task Store_generated_keys_are_fixed_up_inside_the_explicit_transaction()
    {
        var host = Host(b => b.WithAudit().WithChangeHistory().UsingStaticUser("trail-user"));
        var order = new Order { Number = "T-1" };
        var note = new OrderNote { Text = "identity" };
        order.Notes.Add(note);
        await using (var transaction = await host.Db.Database.BeginTransactionAsync(Ct))
        {
            host.Db.Orders.Add(order);
            await host.Db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        await using var fresh = NewContext();
        var noteTrail = await fresh.Set<AuditTrailEntry>().SingleAsync(x => x.EntityType == typeof(OrderNote).FullName, Ct);
        Assert.Equal($$"""{"Id":{{note.Id}}}""", noteTrail.EntityKey);
        using var noteChanges = JsonDocument.Parse(noteTrail.Changes!);
        Assert.Equal(note.Id, noteChanges.RootElement.GetProperty("Id").GetInt32());
        Assert.Equal(order.Id, noteChanges.RootElement.GetProperty("OrderId").GetGuid());
        Assert.Equal(2, await fresh.Set<AuditTrailEntry>().CountAsync(Ct));
    }

    [Fact]
    public async Task ApplyAuditTrail_maps_the_table_and_column_lengths()
    {
        await using var db = NewContext();

        Assert.Equal(2048, (await Column(db, "AuditTrail", "EntityKey")).Length);
        Assert.Equal(512, (await Column(db, "AuditTrail", "EntityType")).Length);
        Assert.Equal(32, (await Column(db, "AuditTrail", "Action")).Length);
        Assert.Equal(256, (await Column(db, "AuditTrail", "UserId")).Length);
        Assert.Equal(Server.ExpectedDateTimeColumnType, (await Column(db, "AuditTrail", "At")).Type);
    }
}

public sealed class PostgresAuditTests(DatabaseServers servers) : AuditScenarios(servers.Postgres);

public sealed class SqlServerAuditTests(DatabaseServers servers) : AuditScenarios(servers.SqlServer);
