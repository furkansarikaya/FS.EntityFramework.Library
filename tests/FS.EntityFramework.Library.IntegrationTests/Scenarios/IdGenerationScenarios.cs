using System.Globalization;
using FS.EntityFramework.Library.GuidV7.Extensions;
using FS.EntityFramework.Library.UlidGenerator.Extensions;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.IntegrationTests.Scenarios;

/// <summary>
/// Guid v7 keys (GuidV7 package) and Ulid keys stored as strings (UlidGenerator package) on real columns.
/// <para>
/// Ordering (documented provider difference): PostgreSQL <c>uuid</c> compares bytes in RFC 4122 order, so ORDER BY a
/// Guid v7 key follows creation time. SQL Server <c>uniqueidentifier</c> compares bytes 10-15 first, which in a v7 Guid
/// are random, so ORDER BY a Guid v7 key does NOT follow creation time there (it follows <see cref="System.Data.SqlTypes.SqlGuid"/>
/// order). Ulid keys are 26-character Crockford base32 strings whose order follows creation time on both servers.
/// </para>
/// Each id is generated one fake second after the previous one, so creation order is strict and known.
/// </summary>
public abstract class IdGenerationScenarios(DatabaseServer server) : ProviderTest(server)
{
    /// <summary>Whether ORDER BY a Guid v7 key returns rows in creation order.</summary>
    protected abstract bool GuidV7OrderFollowsCreationTime { get; }

    [Fact]
    public async Task GuidV7_keys_are_generated_from_the_injected_clock_and_sort_as_the_server_sorts_guids()
    {
        var host = Host(b => b.WithGuidV7());
        var created = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var parcel = new Parcel { Label = $"P{i}" };
            host.Db.Parcels.Add(parcel);
            await host.Db.SaveChangesAsync(Ct);
            created.Add(parcel.Id);
            host.Time.Advance(TimeSpan.FromSeconds(1));
        }

        for (var i = 0; i < created.Count; i++)
        {
            Assert.Equal(7, created[i].Version);
            var unixMs = long.Parse(created[i].ToString("N")[..12], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Assert.Equal(IntegrationHost.Start.AddSeconds(i).ToUnixTimeMilliseconds(), unixMs);
        }

        var fresh = host.FreshContext();
        var serverOrder = await fresh.Parcels.OrderBy(p => p.Id).Select(p => p.Id).ToListAsync(Ct);
        Assert.Equal(Server.OrderAsServer(created), serverOrder);
        if (GuidV7OrderFollowsCreationTime)
            Assert.Equal(created, serverOrder);

        var repository = host.UnitOfWork.GetRepository<Parcel, Guid>();
        Assert.Equal("P3", (await repository.GetByIdAsync(created[3], cancellationToken: Ct))!.Label);
    }

    [Fact]
    public async Task Ulid_keys_are_stored_as_26_character_strings_and_sort_by_creation_time()
    {
        var host = Host(b => b.WithUlid());
        var created = new List<Ulid>();
        for (var i = 0; i < 6; i++)
        {
            var gadget = new Gadget { Name = $"G{i}" };
            host.Db.Gadgets.Add(gadget);
            await host.Db.SaveChangesAsync(Ct);
            created.Add(gadget.Id);
            host.Time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.All(created, (id, i) => Assert.Equal(IntegrationHost.Start.AddSeconds(i).ToUnixTimeMilliseconds(), id.Time.ToUnixTimeMilliseconds()));

        var fresh = host.FreshContext();
        Assert.Equal(created, await fresh.Gadgets.OrderBy(g => g.Id).Select(g => g.Id).ToListAsync(Ct));
        Assert.Equal("G4", (await fresh.Gadgets.SingleAsync(g => g.Id == created[4], Ct)).Name);
        Assert.Equal("G2", (await host.UnitOfWork.GetRepository<Gadget, Ulid>().GetByIdAsync(created[2], cancellationToken: Ct))!.Name);

        await using var db = NewContext();
        var column = await Column(db, "Gadgets", "Id");
        Assert.Equal(Server.ExpectedUlidColumn, (column.Type, column.Length));
        var stored = await db.Database.SqlQuery<string>($"""SELECT "Id" AS "Value" FROM "Gadgets" WHERE "Name" = {"G0"}""").SingleAsync(Ct);
        Assert.Equal(created[0].ToString(), stored);
    }
}

public sealed class PostgresIdGenerationTests(DatabaseServers servers) : IdGenerationScenarios(servers.Postgres)
{
    protected override bool GuidV7OrderFollowsCreationTime => true;
}

public sealed class SqlServerIdGenerationTests(DatabaseServers servers) : IdGenerationScenarios(servers.SqlServer)
{
    protected override bool GuidV7OrderFollowsCreationTime => false;
}
