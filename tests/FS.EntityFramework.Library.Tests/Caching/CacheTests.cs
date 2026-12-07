using System.Reflection;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.Repositories;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Caching;

/// <summary>
/// The library keeps per-type reflection results and per-context state in ConditionalWeakTable caches. These tests
/// check, through the private tables, that repeated calls reuse one entry per key instead of recomputing it.
/// </summary>
public sealed class CacheTests
{
    private static object? Cached(Type owner, string field, object key)
    {
        var table = owner.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        object?[] arguments = [key, null];
        var found = (bool)table.GetType().GetMethod("TryGetValue")!.Invoke(table, arguments)!;
        return found ? arguments[1] : null;
    }

    [Fact]
    public async Task Audit_and_id_metadata_are_computed_once_per_entity_type()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("c").WithGuidV7());

        async Task SaveOne(int i)
        {
            var db = host.FreshContext();
            db.Products.Add(new Product { Id = i, Name = $"p{i}" });
            db.Parcels.Add(new Parcel());
            await db.SaveChangesAsync(Ct);
        }

        await SaveOne(1);
        var auditEntry = Cached(typeof(AuditInterceptor), "PropertyCache", typeof(Product));
        var parcelType = host.Db.Model.FindEntityType(typeof(Parcel))!;
        var idEntry = Cached(typeof(IdGenerationInterceptor), "IdMetadataCache", parcelType);
        await SaveOne(2);
        await SaveOne(3);

        Assert.NotNull(auditEntry);
        Assert.Same(auditEntry, Cached(typeof(AuditInterceptor), "PropertyCache", typeof(Product)));
        Assert.NotNull(idEntry);
        Assert.Same(idEntry, Cached(typeof(IdGenerationInterceptor), "IdMetadataCache", parcelType));
        // The tables are process-wide (other tests add entries concurrently), so only identity is asserted, not content
        Assert.Contains("CreatedAt", ((IEnumerable<KeyValuePair<string, PropertyInfo?>>)auditEntry).Select(p => p.Key));
        Assert.Equal(3, await host.FreshContext().Parcels.CountAsync(Ct));
    }

    [Fact]
    public async Task Soft_delete_bypass_state_is_kept_per_context_instance()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("c"));
        Seed.Products(host.Db);
        var store = typeof(BaseRepository<,>).Assembly.GetType("FS.EntityFramework.Library.Extensions.DbContextSoftDeleteExtensions")!;
        var first = host.FreshContext();
        var second = host.FreshContext();

        await new BaseRepository<Product, int>(first).HardDeleteAsync(1, saveChanges: true, Ct);
        var firstState = Cached(store, "Store", first);
        await new BaseRepository<Product, int>(first).HardDeleteAsync(2, saveChanges: true, Ct);

        Assert.NotNull(firstState);
        Assert.Same(firstState, Cached(store, "Store", first));
        Assert.Null(Cached(store, "Store", second));
        // consumed by the save
        Assert.Empty((HashSet<object>)firstState.GetType().GetProperty("HardDeleteEntities")!.GetValue(firstState)!);
    }
}
