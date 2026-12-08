using System.Diagnostics;
using System.Text.Json;
using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Audit;

public sealed class AuditTrailTests
{
    private static IFSEntityFrameworkBuilder Trail(IFSEntityFrameworkBuilder b, Action<AuditTrailOptions>? configure = null) =>
        b.WithAudit().WithChangeHistory(configure).UsingStaticUser("alice");

    private static List<AuditTrailEntry> Rows(TestHarness host)
    {
        using var scope = host.Root.CreateScope();
        return scope.ServiceProvider.GetRequiredService<TestDbContext>().Set<AuditTrailEntry>().AsNoTracking()
            .OrderBy(x => x.Id).ToList();
    }

    private static JsonElement Json(AuditTrailEntry row) => JsonDocument.Parse(row.Changes!).RootElement;

    // ===== actions =====

    [Fact]
    public async Task Added_entity_records_its_values_key_user_time_and_a_v7_id()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Id = 4101, Name = "first", Price = 1.5m, Status = ProductStatus.Active });
        await host.Db.SaveChangesAsync(Ct);

        var row = Assert.Single(Rows(host));
        Assert.Equal(AuditTrailActions.Added, row.Action);
        Assert.Equal(typeof(Product).FullName, row.EntityType);
        Assert.Equal("""{"Id":4101}""", row.EntityKey);
        Assert.Equal("alice", row.UserId);
        Assert.Equal(TestHost.Start.UtcDateTime, row.At);
        Assert.Equal(7, row.Id.Version);
        Assert.Null(row.CorrelationId);
        var json = Json(row);
        Assert.Equal("first", json.GetProperty("Name").GetString());
        Assert.Equal(1.5m, json.GetProperty("Price").GetDecimal());
        Assert.Equal((int)ProductStatus.Active, json.GetProperty("Status").GetInt32());
        Assert.False(json.TryGetProperty("CreatedAt", out _));
        Assert.False(json.TryGetProperty("CreatedBy", out _));
    }

    [Fact]
    public async Task Modified_entity_records_only_changed_properties_with_old_and_new_values()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Id = 4102, Name = "first", Stock = 3 });
        await host.Db.SaveChangesAsync(Ct);

        host.Time.Advance(TimeSpan.FromMinutes(1));
        host.Db.Products.Single(p => p.Id == 4102).Name = "second";
        await host.Db.SaveChangesAsync(Ct);

        var row = Rows(host)[1];
        Assert.Equal(AuditTrailActions.Modified, row.Action);
        Assert.Equal(TestHost.Start.UtcDateTime.AddMinutes(1), row.At);
        var json = Json(row);
        Assert.Equal(["Name"], json.EnumerateObject().Select(p => p.Name));
        Assert.Equal("first", json.GetProperty("Name").GetProperty("old").GetString());
        Assert.Equal("second", json.GetProperty("Name").GetProperty("new").GetString());
    }

    [Fact]
    public async Task Audit_stamp_fields_are_listed_only_when_requested()
    {
        using var host = TestHost.Build(b => Trail(b, o => o.IncludeAuditFieldsInChanges = true));
        host.Db.Products.Add(new Product { Id = 4103, Name = "first" });
        await host.Db.SaveChangesAsync(Ct);
        host.Db.Products.Single(p => p.Id == 4103).Name = "second";
        await host.Db.SaveChangesAsync(Ct);

        var rows = Rows(host);
        Assert.Equal("alice", Json(rows[0]).GetProperty("CreatedBy").GetString());
        Assert.Equal("alice", Json(rows[1]).GetProperty("UpdatedBy").GetProperty("new").GetString());
    }

    [Fact]
    public async Task Remove_of_a_soft_delete_entity_is_recorded_as_SoftDeleted_and_restore_as_Restored()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Id = 4104, Name = "soft" });
        await host.Db.SaveChangesAsync(Ct);

        host.Db.Products.Remove(host.Db.Products.Single(p => p.Id == 4104));
        await host.Db.SaveChangesAsync(Ct);
        await new BaseRepository<Product, int>(host.Db).RestoreAsync(4104, saveChanges: true, Ct);

        var rows = Rows(host);
        Assert.Equal([AuditTrailActions.Added, AuditTrailActions.SoftDeleted, AuditTrailActions.Restored], rows.Select(r => r.Action));
        Assert.True(Json(rows[1]).GetProperty("IsDeleted").GetProperty("new").GetBoolean());
        Assert.False(Json(rows[1]).TryGetProperty("DeletedBy", out _));
        Assert.False(Json(rows[2]).GetProperty("IsDeleted").GetProperty("new").GetBoolean());
        Assert.Equal("alice", host.Db.Products.IgnoreQueryFilters().Single(p => p.Id == 4104).UpdatedBy);
    }

    [Fact]
    public async Task Hard_delete_records_Deleted_with_the_old_values()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Id = 4105, Name = "hard" });
        host.Db.Categories.Add(new Category { Id = 4105, Name = "plain" });
        await host.Db.SaveChangesAsync(Ct);

        await new BaseRepository<Product, int>(host.Db).HardDeleteAsync(4105, saveChanges: true, Ct);
        host.Db.Categories.Remove(host.Db.Categories.Single(c => c.Id == 4105));
        await host.Db.SaveChangesAsync(Ct);

        var deleted = Rows(host).Where(r => r.Action == AuditTrailActions.Deleted).ToList();
        Assert.Equal(2, deleted.Count);
        Assert.Equal("hard", Json(deleted.Single(r => r.EntityType == typeof(Product).FullName)).GetProperty("Name").GetString());
        Assert.Equal("plain", Json(deleted.Single(r => r.EntityType == typeof(Category).FullName)).GetProperty("Name").GetString());
        Assert.All(deleted, r => Assert.Equal("""{"Id":4105}""", r.EntityKey));
    }

    // ===== keys, masking, ignored properties, value conversion, complex properties =====

    [Fact]
    public async Task Composite_key_is_serialized_deterministically()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.TrailRecords.Add(new TrailRecord { Region = "EU", Number = 7, Title = "t" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal("""{"Number":7,"Region":"EU"}""", Assert.Single(Rows(host)).EntityKey);
    }

    [Fact]
    public async Task Masked_ignored_and_excluded_properties_never_reach_the_json()
    {
        using var host = TestHost.Build(b => Trail(b, o => o.Mask(p => p.Name == nameof(TrailRecord.Password))));
        var record = new TrailRecord { Region = "EU", Number = 8, Title = "t", Secret = "s3cret", Hidden = "h1dden", Password = "p4ss", Code = new TrailCode("C-1") };
        host.Db.TrailRecords.Add(record);
        await host.Db.SaveChangesAsync(Ct);

        record.Password = "n3w";
        record.Code = new TrailCode("C-2");
        await host.Db.SaveChangesAsync(Ct);

        var rows = Rows(host);
        var added = Json(rows[0]);
        Assert.Equal("***", added.GetProperty("Password").GetString());
        Assert.Equal("C-1", added.GetProperty("Code").GetString());
        Assert.False(added.TryGetProperty("Secret", out _));
        Assert.False(added.TryGetProperty("Hidden", out _));
        var modified = Json(rows[1]);
        Assert.Equal("***", modified.GetProperty("Password").GetProperty("old").GetString());
        Assert.Equal("***", modified.GetProperty("Password").GetProperty("new").GetString());
        Assert.Equal("C-2", modified.GetProperty("Code").GetProperty("new").GetString());
        foreach (var raw in rows.Select(r => r.Changes!))
        {
            Assert.DoesNotContain("s3cret", raw);
            Assert.DoesNotContain("h1dden", raw);
            Assert.DoesNotContain("p4ss", raw);
            Assert.DoesNotContain("n3w", raw);
            Assert.DoesNotContain(nameof(TrailCode), raw);
        }
    }

    [Fact]
    public async Task An_update_of_only_ignored_properties_writes_no_row()
    {
        using var host = TestHost.Build(b => Trail(b));
        var record = new TrailRecord { Region = "EU", Number = 9, Title = "t" };
        host.Db.TrailRecords.Add(record);
        await host.Db.SaveChangesAsync(Ct);

        record.Secret = "x";
        record.Hidden = "y";
        await host.Db.SaveChangesAsync(Ct);

        Assert.Single(Rows(host));
        Assert.Equal("x", host.Db.TrailRecords.AsNoTracking().Single().Secret);
    }

    [Fact]
    public async Task Complex_property_members_are_recorded_with_dotted_names()
    {
        using var host = TestHost.Build(b => Trail(b));
        var order = new Order { Number = "O-1", BillingAddress = new Address("Main 1", "Kathmandu") };
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        order.BillingAddress = new Address("Main 1", "Pokhara");
        await host.Db.SaveChangesAsync(Ct);

        var rows = Rows(host).Where(r => r.EntityType == typeof(Order).FullName).ToList();
        Assert.Equal("Kathmandu", Json(rows[0]).GetProperty("BillingAddress.City").GetString());
        var modified = Json(rows[1]);
        Assert.Equal(["BillingAddress.City"], modified.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Pokhara", modified.GetProperty("BillingAddress.City").GetProperty("new").GetString());
    }

    // ===== entity type filters =====

    [Fact]
    public async Task Excluded_and_not_included_entity_types_write_no_rows()
    {
        using var host = TestHost.Build(b => Trail(b, o => o.Exclude = t => t.ClrType == typeof(Category)));
        host.Db.Categories.Add(new Category { Id = 4110, Name = "excluded" });
        host.Db.Products.Add(new Product { Id = 4110, Name = "kept" });
        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal([typeof(Product).FullName], Rows(host).Select(r => r.EntityType));

        using var included = TestHost.Build(b => Trail(b, o => o.Include = t => t.ClrType == typeof(Category)));
        included.Db.Categories.Add(new Category { Id = 4111, Name = "included" });
        included.Db.Products.Add(new Product { Id = 4111, Name = "skipped" });
        await included.Db.SaveChangesAsync(Ct);
        Assert.Equal([typeof(Category).FullName], Rows(included).Select(r => r.EntityType));
    }

    [Fact]
    public async Task Audit_trail_entries_are_never_audited_themselves()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Set<AuditTrailEntry>().Add(new AuditTrailEntry { Id = Guid.CreateVersion7(TestHost.Start), EntityType = "manual", EntityKey = "{}", Action = "Manual" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal("manual", Assert.Single(Rows(host)).EntityType);
    }

    // ===== user =====

    [Fact]
    public async Task A_custom_IAuditUserAccessor_wins_over_the_Using_method_and_feeds_audit_soft_delete_and_trail()
    {
        foreach (var registerFirst in new[] { true, false })
        {
            using var host = registerFirst
                ? TestHost.Build(b => Trail(b), services => services.AddScoped<IAuditUserAccessor, CustomAuditUserAccessor>())
                : TestHost.Build(b =>
                {
                    Trail(b);
                    b.Services.AddScoped<IAuditUserAccessor, CustomAuditUserAccessor>();
                });
            var product = new Product { Id = 4120, Name = "custom user" };
            host.Db.Products.Add(product);
            await host.Db.SaveChangesAsync(Ct);
            host.Db.Products.Remove(product);
            await host.Db.SaveChangesAsync(Ct);

            Assert.All(Rows(host), r => Assert.Equal("custom", r.UserId));
            var stored = host.Db.Products.IgnoreQueryFilters().AsNoTracking().Single(p => p.Id == 4120);
            Assert.Equal("custom", stored.CreatedBy);
            Assert.Equal("custom", stored.DeletedBy);
        }
    }

    [Fact]
    public async Task Soft_delete_without_audit_takes_DeletedBy_from_a_registered_accessor()
    {
        using var host = TestHost.Build(b => b.WithSoftDelete(), services => services.AddScoped<IAuditUserAccessor, CustomAuditUserAccessor>());
        var product = new Product { Id = 4121, Name = "soft" };
        host.Db.Products.Add(product);
        await host.Db.SaveChangesAsync(Ct);
        host.Db.Products.Remove(product);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal("custom", host.Db.Products.IgnoreQueryFilters().AsNoTracking().Single(p => p.Id == 4121).DeletedBy);
    }

    [Fact]
    public async Task CorrelationId_is_the_current_activity_trace_id()
    {
        using var host = TestHost.Build(b => Trail(b));
        using var activity = new Activity("trail").SetIdFormat(ActivityIdFormat.W3C).Start();
        host.Db.Products.Add(new Product { Id = 4122, Name = "traced" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(Guid.ParseExact(activity.TraceId.ToHexString(), "N"), Assert.Single(Rows(host)).CorrelationId);
    }

    // ===== store-generated keys =====

    [Fact]
    public async Task Store_generated_key_is_fixed_up_after_an_async_save()
    {
        using var host = TestHost.Build(b => Trail(b));
        var product = new Product { Name = "generated" };
        host.Db.Products.Add(product);
        await host.Db.SaveChangesAsync(Ct);

        var row = Assert.Single(Rows(host));
        Assert.Equal($$"""{"Id":{{product.Id}}}""", row.EntityKey);
        Assert.All(host.Db.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Unchanged, e.State));
    }

    [Fact]
    public void Store_generated_key_is_fixed_up_after_a_sync_save()
    {
        using var host = TestHost.Build(b => Trail(b));
        var product = new Product { Name = "generated" };
        host.Db.Products.Add(product);
        host.Db.SaveChanges();

        Assert.Equal($$"""{"Id":{{product.Id}}}""", Assert.Single(Rows(host)).EntityKey);
        Assert.Equal(AuditTrailActions.Added, Rows(host)[0].Action);
    }

    [Fact]
    public async Task Without_accepting_changes_the_placeholder_stays_and_nothing_is_written_twice()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Name = "not accepted" });
        await host.Db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);

        Assert.Equal("""{"Id":"<generated>"}""", Assert.Single(Rows(host)).EntityKey);
        Assert.Single(host.Db.Products.AsNoTracking());
    }

    [Fact]
    public async Task A_custom_sink_receives_the_rows_and_their_fixed_up_keys()
    {
        var sink = new ListSink();
        using var host = TestHost.Build(b => Trail(b), services => services.AddSingleton<IAuditTrailSink>(sink));
        var product = new Product { Name = "sink" };
        host.Db.Products.Add(product);
        await host.Db.SaveChangesAsync(Ct);
        host.Db.Products.Add(new Product { Name = "sync sink" });
        host.Db.SaveChanges();

        Assert.Empty(Rows(host));
        Assert.Equal(2, sink.Rows.Count);
        Assert.Equal($$"""{"Id":{{product.Id}}}""", sink.Rows[0].EntityKey);
        Assert.NotEqual("<generated>", sink.Rows[1].EntityKey);
    }


    // ===== owned entities =====

    [Fact]
    public async Task Owned_reference_values_are_written_into_the_root_row()
    {
        using var host = TestHost.Build(b => Trail(b));
        var order = new Order { Number = "N1", ShippingAddress = new Address("s1", "c1") };
        host.Db.Add(order);
        await host.Db.SaveChangesAsync(Ct);
        order.ShippingAddress = new Address("s1", "c2"); // replaced instance: Deleted + Added owned entries
        await host.Db.SaveChangesAsync(Ct);
        order.ShippingAddress = new Address("s1", "c2"); // replaced by an equal value: nothing changed
        await host.Db.SaveChangesAsync(Ct);

        var rows = Rows(host);
        Assert.Equal([typeof(Order).FullName, typeof(Order).FullName], rows.Select(r => r.EntityType));
        Assert.Equal("c1", Json(rows[0]).GetProperty("ShippingAddress.City").GetString());
        var modified = Json(rows[1]);
        Assert.Equal(AuditTrailActions.Modified, rows[1].Action);
        Assert.Equal(["ShippingAddress.City"], modified.EnumerateObject().Select(p => p.Name));
        Assert.Equal("c1", modified.GetProperty("ShippingAddress.City").GetProperty("old").GetString());
        Assert.Equal("c2", modified.GetProperty("ShippingAddress.City").GetProperty("new").GetString());
    }

    [Fact]
    public async Task Owned_values_follow_the_root_filter_and_an_ignored_owned_navigation()
    {
        using var host = TestHost.Build(b => Trail(b, o => o.Exclude = t => t.ClrType == typeof(Order)));
        host.Db.Add(new Order { Number = "N1", ShippingAddress = new Address("Secret street 1", "City") });
        var route = new Route { Id = 1, Name = "r", Secret = new RouteSecret { Code = "TOPSECRET" } };
        host.Db.Add(route);
        await host.Db.SaveChangesAsync(Ct);
        route.Secret = new RouteSecret { Code = "OTHERSECRET" };
        await host.Db.SaveChangesAsync(Ct);

        var row = Assert.Single(Rows(host));
        Assert.Equal(typeof(Route).FullName, row.EntityType);
        Assert.DoesNotContain("SECRET", row.Changes);
        Assert.DoesNotContain("Secret", row.Changes);
    }

    [Fact]
    public async Task Owned_collection_elements_are_written_with_their_key()
    {
        using var host = TestHost.Build(b => Trail(b));
        var route = new Route { Id = 2, Name = "r", Stops = [new RouteStop { No = 1, City = "A", Minutes = 1 }, new RouteStop { No = 2, City = "B", Minutes = 2 }] };
        host.Db.Add(route);
        await host.Db.SaveChangesAsync(Ct);
        route.Stops[0].Minutes = 5;
        route.Stops.RemoveAt(1);
        await host.Db.SaveChangesAsync(Ct);

        var rows = Rows(host);
        var added = Json(rows[0]);
        Assert.Equal("A", added.GetProperty("Stops[1].City").GetString());
        Assert.Equal("B", added.GetProperty("Stops[2].City").GetString());
        var modified = Json(rows[1]);
        Assert.Equal(["Stops[1].Minutes", "Stops[2].City", "Stops[2].Minutes"], modified.EnumerateObject().Select(p => p.Name));
        Assert.Equal(5, modified.GetProperty("Stops[1].Minutes").GetProperty("new").GetInt32());
        Assert.Equal("B", modified.GetProperty("Stops[2].City").GetProperty("old").GetString());
        Assert.Equal(JsonValueKind.Null, modified.GetProperty("Stops[2].City").GetProperty("new").ValueKind);
    }

    [Fact]
    public async Task An_owned_change_of_a_versioned_aggregate_is_one_root_row_without_the_version()
    {
        foreach (var includeStamps in new[] { false, true })
        {
            using var host = TestHost.Build(b => Trail(b, o => o.IncludeAuditFieldsInChanges = includeStamps).WithOptimisticConcurrency());
            var order = new Order { Number = "N1", ShippingAddress = new Address("s1", "c1") };
            host.Db.Add(order);
            await host.Db.SaveChangesAsync(Ct);
            order.ShippingAddress = new Address("s2", "c1");
            await host.Db.SaveChangesAsync(Ct);

            var row = Rows(host)[1];
            Assert.Equal(AuditTrailActions.Modified, row.Action);
            var names = Json(row).EnumerateObject().Select(p => p.Name).ToList();
            Assert.Equal(includeStamps ? ["ShippingAddress.Street", "Version"] : ["ShippingAddress.Street"], names);
        }
    }

    // ===== ignore, mask and comparer details =====

    [Fact]
    public async Task AuditIgnore_on_an_overridden_base_property_is_honored()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Add(new SecretDerived { Id = 1, Name = "n", Token = "TOPSECRET" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.DoesNotContain("TOPSECRET", Assert.Single(Rows(host)).Changes);
    }

    [Fact]
    public async Task AuditIgnore_on_a_complex_property_leaves_out_its_members()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Add(new Route { Id = 3, Name = "r", Hq = new Address("Hidden street", "Hidden city") });
        await host.Db.SaveChangesAsync(Ct);

        Assert.DoesNotContain("Hidden", Assert.Single(Rows(host)).Changes);
    }

    [Fact]
    public async Task Masked_key_and_deleted_values_are_masked()
    {
        using var host = TestHost.Build(b => Trail(b, o => o.Mask(p => p.Name is nameof(TrailRecord.Region) or nameof(TrailRecord.Password))));
        var record = new TrailRecord { Region = "SECRET", Number = 1, Title = "t", Password = "p4ss" };
        host.Db.TrailRecords.Add(record);
        await host.Db.SaveChangesAsync(Ct);
        host.Db.TrailRecords.Remove(record);
        await host.Db.SaveChangesAsync(Ct);

        var rows = Rows(host);
        Assert.All(rows, r => Assert.Equal("""{"Number":1,"Region":"***"}""", r.EntityKey));
        Assert.Equal(AuditTrailActions.Deleted, rows[1].Action);
        Assert.Equal("***", Json(rows[1]).GetProperty("Password").GetString());
        Assert.All(rows, r => Assert.DoesNotContain("SECRET", r.Changes));
        Assert.All(rows, r => Assert.DoesNotContain("p4ss", r.Changes));
    }

    [Fact]
    public async Task A_property_marked_modified_with_an_equal_value_is_not_listed()
    {
        using var host = TestHost.Build(b => Trail(b));
        var product = new Product { Id = 4150, Name = "same", Stock = 1 };
        host.Db.Products.Add(product);
        await host.Db.SaveChangesAsync(Ct);
        host.Db.Entry(product).Property(p => p.Name).IsModified = true;
        product.Stock = 2;
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["Stock"], Json(Rows(host)[1]).EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task User_time_and_correlation_are_read_once_per_save()
    {
        var user = new CountingUserAccessor();
        using var host = TestHost.Build(b => Trail(b), services => services.AddSingleton<IAuditUserAccessor>(user));
        host.Db.Products.AddRange(new Product { Id = 4151, Name = "a" }, new Product { Id = 4152, Name = "b" }, new Product { Id = 4153, Name = "c" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(2, user.Reads); // audit stamps + change history, not once per entity
        Assert.Single(Rows(host).Select(r => (r.UserId, r.At, r.CorrelationId)).Distinct());
    }

    // ===== temporary values, result, fix-up save =====

    [Fact]
    public async Task Temporary_keys_and_foreign_keys_are_replaced_in_the_changes()
    {
        using var host = TestHost.Build(b => Trail(b));
        var category = new Category { Name = "c" };
        var product = new Product { Name = "p", Category = category };
        host.Db.Products.Add(product);
        await host.Db.SaveChangesAsync(Ct);

        var rows = Rows(host);
        var productRow = rows.Single(r => r.EntityType == typeof(Product).FullName);
        Assert.Equal(product.Id, Json(productRow).GetProperty("Id").GetInt32());
        Assert.Equal(category.Id, Json(productRow).GetProperty("CategoryId").GetInt32());
        Assert.Equal($$"""{"Id":{{category.Id}}}""", rows.Single(r => r.EntityType == typeof(Category).FullName).EntityKey);
        Assert.All(rows, r => Assert.DoesNotContain("<generated>", r.Changes + r.EntityKey));
    }

    [Fact]
    public async Task SaveChanges_returns_the_application_entities_only()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Id = 4154, Name = "client key" });
        Assert.Equal(1, await host.Db.SaveChangesAsync(Ct));
        host.Db.Products.Add(new Product { Name = "identity" });
        Assert.Equal(1, host.Db.SaveChanges());
        Assert.Equal(2, Rows(host).Count);
    }

    [Fact]
    public async Task The_fix_up_save_does_not_run_application_interceptors_events_or_versions_again()
    {
        var counter = new SaveCounter();
        using var host = TestHost.Build(
            b => Trail(b).WithInterceptor<CountingSaveInterceptor>(ServiceLifetime.Scoped).WithOptimisticConcurrency(),
            services => services.AddSingleton(counter));
        var savedEvents = 0;
        host.Db.SavedChanges += (_, _) => savedEvents++;
        var order = new Order { Number = "N1" };
        order.Notes.Add(new OrderNote { Text = "identity" });
        host.Db.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal((1, 1), (counter.Saving, counter.Saved));
        Assert.Equal(2, savedEvents); // DbContext.SavedChanges is raised by EF Core for the fix-up save too (documented)
        Assert.Equal(1L, host.Db.Orders.AsNoTracking().Single().Version); // as without change history
        Assert.DoesNotContain(Rows(host), r => r.EntityKey.Contains("<generated>"));
    }

    [Fact]
    public async Task A_retrying_execution_strategy_with_accept_false_writes_each_row_once()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(connection, s => s.ExecutionStrategy(d => new RetryOnceStrategy(d))));
        Trail(services.AddFSEntityFramework<TestDbContext>()).Build();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await db.Database.EnsureCreatedAsync(Ct);

        db.Products.Add(new Product { Id = 4160, Name = "retried" });
        var attempts = 0;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
            if (++attempts == 1) throw new TransientTestException(); // e.g. the commit failed: rolled back, retried
            await transaction.CommitAsync(Ct);
        });
        db.ChangeTracker.AcceptAllChanges();

        Assert.Equal(2, attempts);
        Assert.Single(await db.Set<AuditTrailEntry>().AsNoTracking().ToListAsync(Ct));
        Assert.Single(db.ChangeTracker.Entries<AuditTrailEntry>());
    }


    [Fact]
    public async Task The_ownership_foreign_key_of_an_owned_collection_element_is_not_written()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Add(new Trip { Id = 1, Legs = [new TripLeg { Id = 1, From = "A" }] });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["Id", "Legs[1].From"], Json(Assert.Single(Rows(host))).EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task A_custom_sink_works_without_ApplyAuditTrail()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var sink = new ListSink();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddSingleton<IAuditTrailSink>(sink);
        services.AddDbContext<NoTrailContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<NoTrailContext>().WithAudit().WithChangeHistory().UsingStaticUser("u").Build();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NoTrailContext>();
        await db.Database.EnsureCreatedAsync(Ct);

        var identity = new Category { Name = "identity" };
        db.Categories.Add(identity);
        Assert.Equal(1, await db.SaveChangesAsync(Ct));
        db.Categories.Add(new Category { Id = 100, Name = "sync" });
        Assert.Equal(1, db.SaveChanges());

        // A failed save (duplicate key) and its retry: no library exception, each attempt hands its rows to the sink
        db.ChangeTracker.Clear();
        var duplicate = new Category { Id = 100, Name = "duplicate" };
        db.Categories.Add(duplicate);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.Throws<DbUpdateException>(() => db.SaveChanges());
        duplicate.Id = 101;
        Assert.Equal(1, await db.SaveChangesAsync(Ct));

        Assert.Equal($$"""{"Id":{{identity.Id}}}""", sink.Rows[0].EntityKey);
        Assert.Equal(["""{"Id":100}""", """{"Id":100}""", """{"Id":100}""", """{"Id":101}"""], sink.Rows.Skip(1).Select(r => r.EntityKey));
        Assert.Equal(3, await db.Categories.CountAsync(Ct));
    }

    // ===== configuration =====

    [Fact]
    public async Task The_last_Using_call_wins_and_a_custom_accessor_beats_both()
    {
        using (var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("first").WithAudit().WithChangeHistory().UsingStaticUser("second")))
        {
            var product = new Product { Id = 4170, Name = "x" };
            host.Db.Products.Add(product);
            await host.Db.SaveChangesAsync(Ct);
            Assert.Equal("second", product.CreatedBy);
            Assert.Equal("second", Assert.Single(Rows(host)).UserId);
        }

        using (var host = TestHost.Build(
                   b => b.WithAudit().UsingStaticUser("first").WithAudit().UsingStaticUser("second"),
                   services => services.AddScoped<IAuditUserAccessor, CustomAuditUserAccessor>()))
        {
            var product = new Product { Id = 4171, Name = "x" };
            host.Db.Products.Add(product);
            await host.Db.SaveChangesAsync(Ct);
            Assert.Equal("custom", product.CreatedBy);
        }
    }

    [Fact]
    public async Task WithChangeHistory_without_a_user_source_sets_up_audit_and_soft_delete()
    {
        using var host = TestHost.Build(b => b.WithAudit().WithChangeHistory());
        var product = new Product { Id = 4172, Name = "anonymous" };
        host.Db.Products.Add(product);
        await host.Db.SaveChangesAsync(Ct);
        host.Db.Products.Remove(product);
        await host.Db.SaveChangesAsync(Ct);

        var rows = Rows(host);
        Assert.Equal([AuditTrailActions.Added, AuditTrailActions.SoftDeleted], rows.Select(r => r.Action));
        Assert.All(rows, r => Assert.Null(r.UserId));
        Assert.Equal(TestHost.Start.UtcDateTime, host.Db.Products.IgnoreQueryFilters().AsNoTracking().Single().CreatedAt);
    }

    // ===== failures, cancellation, defaults, configuration =====

    [Fact]
    public async Task A_failed_save_leaves_no_trail_and_a_retry_writes_one_row()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Id = 4130, Name = "existing" });
        await host.Db.SaveChangesAsync(Ct);
        host.Db.ChangeTracker.Clear();

        var duplicate = new Product { Id = 4130, Name = "duplicate" };
        host.Db.Products.Add(duplicate);
        await Assert.ThrowsAsync<DbUpdateException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.Throws<DbUpdateException>(() => host.Db.SaveChanges());
        Assert.Empty(host.Db.ChangeTracker.Entries<AuditTrailEntry>());
        Assert.Single(Rows(host));

        duplicate.Id = 4131;
        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["""{"Id":4130}""", """{"Id":4131}"""], Rows(host).Select(r => r.EntityKey));
    }

    [Fact]
    public async Task A_canceled_save_leaves_no_trail_rows_tracked()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Id = 4132, Name = "canceled" });
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Db.SaveChangesAsync(cancel.Token));

        Assert.Empty(host.Db.ChangeTracker.Entries<AuditTrailEntry>());
        await host.Db.SaveChangesAsync(Ct);
        Assert.Single(Rows(host));
    }

    [Fact]
    public async Task Change_history_is_disabled_by_default()
    {
        using var host = TestHost.Build(b => b.WithAudit().UsingStaticUser("alice"));
        host.Db.Products.Add(new Product { Id = 4133, Name = "no trail" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Empty(Rows(host));
    }

    [Fact]
    public async Task A_model_without_ApplyAuditTrail_fails_with_guidance()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContext<NoTrailContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<NoTrailContext>().WithAudit().WithChangeHistory().UsingStaticUser("u").Build();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NoTrailContext>();
        await db.Database.EnsureCreatedAsync(Ct);
        db.Categories.Add(new Category { Id = 1, Name = "c" });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        Assert.Contains("ApplyAuditTrail", error.Message);
        Assert.Contains("ApplyAuditTrail", Assert.Throws<InvalidOperationException>(() => db.SaveChanges()).Message);
    }

    [Fact]
    public async Task Pooled_context_does_not_carry_trail_state_into_the_next_lease()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(connection), poolSize: 1);
        Trail(services.AddFSEntityFramework<TestDbContext>()).Build();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        TestDbContext first;
        await using (var scope = provider.CreateAsyncScope())
        {
            first = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await first.Database.EnsureCreatedAsync(Ct);
            first.Products.Add(new Product { Id = 4140, Name = "existing" });
            await first.SaveChangesAsync(Ct);
            first.ChangeTracker.Clear();
            first.Products.Add(new Product { Id = 4140, Name = "duplicate" });
            await Assert.ThrowsAsync<DbUpdateException>(() => first.SaveChangesAsync(Ct));
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Same(first, db);
            Assert.Empty(db.ChangeTracker.Entries());
            db.Products.Add(new Product { Id = 4141, Name = "second lease" });
            await db.SaveChangesAsync(Ct);
            Assert.Equal(["""{"Id":4140}""", """{"Id":4141}"""],
                db.Set<AuditTrailEntry>().AsNoTracking().OrderBy(r => r.Id).Select(r => r.EntityKey).ToList());
        }
    }

    [Fact]
    public void Pool_reset_clears_pending_trail_state()
    {
        using var host = TestHost.Build(b => Trail(b));
        host.Db.Products.Add(new Product { Id = 4142, Name = "pending" });
        // Simulate a capture that never reached SavedChanges/Failed, then the pool reset
        var interceptor = host.Scope.ServiceProvider.GetRequiredService<FS.EntityFramework.Library.Interceptors.AuditTrailInterceptor>();
        interceptor.SavingChanges(new Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData(null!, null!, host.Db), default);
        Assert.Single(host.Db.ChangeTracker.Entries<AuditTrailEntry>());

        FS.EntityFramework.Library.Interceptors.AuditTrailInterceptor.Reset(host.Db);
        Assert.Empty(host.Db.ChangeTracker.Entries<AuditTrailEntry>());

        // The synchronous cancellation callback clears the same state
        interceptor.SavingChanges(new Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData(null!, null!, host.Db), default);
        interceptor.SaveChangesCanceled(new Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData(null!, null!, host.Db));
        Assert.Empty(host.Db.ChangeTracker.Entries<AuditTrailEntry>());
    }

    [Fact]
    public void ApplyAuditTrail_sets_the_relational_table_schema_and_indexes()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        using var custom = new MappedTrailContext(new DbContextOptionsBuilder<MappedTrailContext>().UseSqlite(connection).Options);
        var entity = custom.Model.FindEntityType(typeof(AuditTrailEntry))!;
        Assert.Equal("History", entity.GetTableName());
        Assert.Equal("audit", entity.GetSchema());
        Assert.Equal(ValueGenerated.Never, entity.FindProperty(nameof(AuditTrailEntry.Id))!.ValueGenerated);
        Assert.Equal(
            [[nameof(AuditTrailEntry.EntityType), nameof(AuditTrailEntry.EntityKey)], [nameof(AuditTrailEntry.At)]],
            entity.GetIndexes().Select(i => i.Properties.Select(p => p.Name).ToArray()).OrderByDescending(n => n.Length));

        using var host = TestHost.Build();
        var defaults = host.Db.Model.FindEntityType(typeof(AuditTrailEntry))!;
        Assert.Equal("AuditTrail", defaults.GetTableName());
        Assert.Null(defaults.GetSchema());
        Assert.Equal(true, custom.Model.FindEntityType(typeof(TrailRecord))!.FindProperty(nameof(TrailRecord.Title))!
            .FindAnnotation(AuditTrailPropertyExtensions.IgnoreAnnotation)?.Value);

        Assert.Throws<ArgumentException>(() => new ModelBuilder().ApplyAuditTrail(" "));
        Assert.Throws<ArgumentNullException>(() => FS.EntityFramework.Library.Extensions.AuditTrailModelBuilderExtensions.ApplyAuditTrail(null!));
    }

    private sealed class MappedTrailContext(DbContextOptions<MappedTrailContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyAuditTrail("History", "audit");
            modelBuilder.Entity<TrailRecord>(b =>
            {
                b.HasKey(r => new { r.Region, r.Number });
                b.Property(r => r.Title).ExcludeFromAuditTrail(); // generic builder
                b.Ignore(r => r.Code);
            });
        }
    }

    private sealed class CustomAuditUserAccessor : IAuditUserAccessor
    {
        public string? CurrentUser => "custom";
    }

    private sealed class CountingUserAccessor : IAuditUserAccessor
    {
        private int _reads;
        public int Reads => _reads;
        public string? CurrentUser { get { Interlocked.Increment(ref _reads); return "counted"; } }
    }

    public sealed class SaveCounter
    {
        public int Saving;
        public int Saved;
    }

    public sealed class CountingSaveInterceptor(SaveCounter counter) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counter.Saving);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counter.Saved);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class TransientTestException : Exception;

    private sealed class RetryOnceStrategy(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, 1, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientTestException;
        protected override TimeSpan? GetNextDelay(Exception lastException) => TimeSpan.Zero;
    }

    private sealed class ListSink : IAuditTrailSink
    {
        public List<AuditTrailEntry> Rows { get; } = [];

        public ValueTask WriteAsync(IReadOnlyList<AuditTrailEntry> entries, DbContext context, CancellationToken cancellationToken)
        {
            Rows.AddRange(entries);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoTrailContext(DbContextOptions<NoTrailContext> options) : DbContext(options)
    {
        public DbSet<Category> Categories => Set<Category>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Category>().Ignore(c => c.Products);
    }
}
