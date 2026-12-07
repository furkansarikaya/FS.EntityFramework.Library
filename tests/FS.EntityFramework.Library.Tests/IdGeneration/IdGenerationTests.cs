using FS.EntityFramework.Library.Abstractions;
using FS.EntityFramework.Library.Factories;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using FS.EntityFramework.Library.GuidV7.Generators;
using FS.EntityFramework.Library.Interceptors;
using FS.EntityFramework.Library.UlidGenerator.Extensions;
using FS.EntityFramework.Library.UlidGenerator.Generators;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.IdGeneration;

public sealed class IdGenerationTests
{
    /// <summary>The Unix milliseconds stored in the first 48 bits of a version 7 Guid.</summary>
    internal static long V7Millis(Guid id) => Convert.ToInt64(id.ToString("N")[..12], 16);

    private static long StartMillis => TestHost.Start.ToUnixTimeMilliseconds();

    [Fact]
    public async Task GuidV7_keys_are_assigned_at_Add_with_the_TimeProvider_timestamp()
    {
        using var host = TestHost.Build(b => b.WithGuidV7());
        var db = host.Db;
        var shipment = new Shipment { Label = "a" };

        db.Shipments.Add(shipment);
        var atAdd = shipment.Id;
        host.Time.Advance(TimeSpan.FromSeconds(30));
        await db.SaveChangesAsync(Ct);

        Assert.Equal(7, atAdd.Version);
        Assert.Equal(StartMillis, V7Millis(atAdd));
        Assert.Equal(atAdd, shipment.Id); // not replaced at save
        Assert.Equal(atAdd, (await host.FreshContext().Shipments.SingleAsync(Ct)).Id);
    }

    [Fact]
    public void ValueGeneratedNever_keys_stay_default_at_Add_and_are_filled_at_save()
    {
        using var host = TestHost.Build(b => b.WithGuidV7());
        var db = host.Db;
        var parcel = new Parcel { Label = "p" };

        db.Parcels.Add(parcel);
        Assert.Equal(Guid.Empty, parcel.Id);
        host.Time.Advance(TimeSpan.FromSeconds(1));
        db.SaveChanges();

        Assert.Equal(7, parcel.Id.Version);
        Assert.Equal(StartMillis + 1000, V7Millis(parcel.Id));
    }

    [Fact]
    public async Task Explicit_and_constructor_assigned_keys_are_kept()
    {
        using var host = TestHost.Build(b => b.WithGuidV7());
        var db = host.Db;
        var explicitId = Guid.Parse("11111111-2222-4333-8444-555555555555");
        var aggregateId = Guid.CreateVersion7(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var parcel = new Parcel { Id = explicitId };
        var shipment = new Shipment { Id = explicitId };
        var order = new Order(aggregateId) { Number = "X" };

        db.AddRange(parcel, shipment, order);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(explicitId, parcel.Id);
        Assert.Equal(explicitId, shipment.Id);
        Assert.Equal(aggregateId, order.Id);
    }

    [Fact]
    public async Task Ulid_keys_are_assigned_at_Add_and_plain_Ulid_properties_round_trip()
    {
        using var host = TestHost.Build(b => b.WithUlid());
        var db = host.Db;
        var explicitUlid = Ulid.NewUlid(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Gadget a = new() { Name = "a" }, b = new() { Name = "b" }, c = new() { Id = explicitUlid, Name = "c" };
        var widget = new Widget();

        db.AddRange(a, b, c, widget);
        Assert.NotEqual(default, a.Id);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(TestHost.Start, a.Id.Time);
        Assert.Equal(TestHost.Start, widget.Id.Time);
        Assert.Equal(explicitUlid, c.Id);

        var part = new GadgetPart { GadgetRef = a.Id, Code = Ulid.NewUlid(TestHost.Start) };
        db.Add(part);
        await db.SaveChangesAsync(Ct);

        var fresh = host.FreshContext();
        Assert.Equal(3, await fresh.Gadgets.CountAsync(Ct));
        var back = await fresh.Set<GadgetPart>().SingleAsync(Ct);
        Assert.Equal(a.Id, back.GadgetRef);
        Assert.Equal(part.Code, back.Code);
        Assert.Equal(1, back.Id); // int key: store generated, untouched by the library
        Assert.Equal(a.Id, (await fresh.Gadgets.SingleAsync(g => g.Name == "a", Ct)).Id);
        Assert.Equal(26, fresh.Model.FindEntityType(typeof(Gadget))!.FindPrimaryKey()!.Properties[0].GetMaxLength());
    }

    [Fact]
    public async Task Without_a_generator_Guid_keys_keep_EF_Core_default_generation()
    {
        using var host = TestHost.Build();
        var shipment = new Shipment();

        host.Db.Shipments.Add(shipment);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(4, shipment.Id.Version);
    }

    [Fact]
    public async Task Custom_generators_by_type_instance_and_factory()
    {
        using var host = TestHost.Build(b => b.WithIdGeneration()
            .WithGenerator<string, DocumentIdGenerator>()
            .WithGenerator<long>(new SequenceLongGenerator(100))
            .WithGenerator<Guid>(sp => new GuidV7Generator(sp.GetRequiredService<TimeProvider>()))
            .Complete());
        var db = host.Db;
        var document = new Document { Title = "t" };
        var customer = new Customer { Name = "c", Email = "e" };
        var warehouse = new Warehouse { Code = "W" };
        var shipment = new Shipment();

        db.AddRange(document, customer, warehouse, shipment);
        await db.SaveChangesAsync(Ct);

        Assert.Equal("doc-1", document.Id);
        Assert.Equal(100, customer.Id);
        Assert.Equal(101, warehouse.Id);
        Assert.Equal(StartMillis, V7Millis(shipment.Id));
    }

    [Fact]
    public void Generator_factory_resolves_registered_generators_only()
    {
        using var host = TestHost.Build(b => b.WithGuidV7());
        var factory = host.Services.GetRequiredService<IIdGeneratorFactory>();

        Assert.IsType<GuidV7Generator>(factory.GetGenerator<Guid>());
        Assert.IsType<GuidV7Generator>(factory.GetGeneratorForType(typeof(Guid)));
        Assert.Null(factory.GetGenerator<int>());
        Assert.Null(factory.GetGeneratorForType(typeof(int)));
        Assert.Null(factory.GetGeneratorForType(typeof(object))); // not IEquatable<object>
    }

    [Fact]
    public void Complete_registers_the_factory_and_interceptor_when_they_were_removed()
    {
        var services = new ServiceCollection();
        var builder = services.AddFSEntityFramework<TestDbContext>();
        var idBuilder = builder.WithIdGeneration();
        services.RemoveAll<IIdGeneratorFactory>();
        services.RemoveAll<IdGenerationInterceptor>();

        Assert.Same(builder, idBuilder.Complete());
        Assert.Same(builder, idBuilder.Builder);
        Assert.Contains(services, d => d.ServiceType == typeof(IIdGeneratorFactory));
        Assert.Contains(services, d => d.ServiceType == typeof(IdGenerationInterceptor));
    }

    [Fact]
    public void Generators_use_the_given_clock_and_expose_their_key_type()
    {
        var time = new FakeTimeProvider(TestHost.Start);
        IIdGenerator guid = new GuidV7Generator(time);
        IIdGenerator ulid = new UlidGenerator.Generators.UlidGenerator(time);

        Assert.Equal(typeof(Guid), guid.KeyType);
        Assert.Equal(typeof(Ulid), ulid.KeyType);
        Assert.Equal(StartMillis, V7Millis((Guid)guid.Generate()));
        Assert.Equal(TestHost.Start, ((Ulid)ulid.Generate()).Time);
        Assert.Equal(7, new GuidV7Generator().Generate().Version);
        Assert.NotEqual(default, new UlidGenerator.Generators.UlidGenerator().Generate());
        Assert.Throws<ArgumentNullException>(() => new GuidV7Generator(null!));
        Assert.Throws<ArgumentNullException>(() => new UlidGenerator.Generators.UlidGenerator(null!));
    }

#pragma warning disable CS0618 // the obsolete generators and overloads are under test
    [Fact]
    public void Obsolete_timestamped_generators_use_the_timestamp_function()
    {
        var at = new DateTimeOffset(2033, 3, 3, 3, 3, 3, TimeSpan.Zero);
        IIdGenerator guid = new TimestampedGuidV7Generator(() => at);
        IIdGenerator ulid = new TimestampedUlidGenerator(() => at);

        Assert.Equal(typeof(Guid), guid.KeyType);
        Assert.Equal(typeof(Ulid), ulid.KeyType);
        Assert.Equal(at.ToUnixTimeMilliseconds(), V7Millis((Guid)guid.Generate()));
        Assert.Equal(at, ((Ulid)ulid.Generate()).Time);
        Assert.Throws<ArgumentNullException>(() => new TimestampedGuidV7Generator(null!));
        Assert.Throws<ArgumentNullException>(() => new TimestampedUlidGenerator(null!));
    }

    [Fact]
    public async Task Obsolete_timestamp_overloads_register_working_generators()
    {
        var at = new DateTimeOffset(2033, 3, 3, 3, 3, 3, TimeSpan.Zero);

        using (var host = TestHost.Build(b => b.WithGuidV7(() => at)))
            Assert.Equal(at.ToUnixTimeMilliseconds(), V7Millis(await AddShipment(host)));
        using (var host = TestHost.Build(b => b.WithGuidV7(sp => sp.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(1))))
            Assert.Equal(TestHost.Start.AddDays(1).ToUnixTimeMilliseconds(), V7Millis(await AddShipment(host)));
        using (var host = TestHost.Build(b => b.WithUlid(() => at)))
            Assert.Equal(at, await AddGadget(host));
        using (var host = TestHost.Build(b => b.WithUlid(sp => sp.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(1))))
            Assert.Equal(TestHost.Start.AddDays(1), await AddGadget(host));

        var builder = new ServiceCollection().AddFSEntityFramework<TestDbContext>();
        Assert.Throws<ArgumentNullException>(() => builder.WithGuidV7((Func<DateTimeOffset>)null!));
        Assert.Throws<ArgumentNullException>(() => builder.WithGuidV7((Func<IServiceProvider, DateTimeOffset>)null!));
        Assert.Throws<ArgumentNullException>(() => builder.WithUlid((Func<DateTimeOffset>)null!));
        Assert.Throws<ArgumentNullException>(() => builder.WithUlid((Func<IServiceProvider, DateTimeOffset>)null!));
    }
#pragma warning restore CS0618

    private static async Task<Guid> AddShipment(TestHarness host)
    {
        var shipment = new Shipment();
        host.Db.Shipments.Add(shipment);
        await host.Db.SaveChangesAsync(Ct);
        return shipment.Id;
    }

    private static async Task<DateTimeOffset> AddGadget(TestHarness host)
    {
        var gadget = new Gadget { Name = "g" };
        host.Db.Gadgets.Add(gadget);
        await host.Db.SaveChangesAsync(Ct);
        return gadget.Id.Time;
    }

    [Fact]
    public async Task Interceptor_fills_default_keys_on_a_manually_built_context()
    {
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start))
            .AddScoped<IIdGenerator<Guid>>(sp => new GuidV7Generator(sp.GetRequiredService<TimeProvider>()))
            .AddScoped<IIdGenerator<int>>(_ => new FixedIntGenerator());
        await using var provider = services.BuildServiceProvider();
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var interceptor = new IdGenerationInterceptor(new IdGeneratorFactory(provider));
        var options = new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connection).AddInterceptors(interceptor).Options;
        await using var db = new TestDbContext(options);
        db.Database.EnsureCreated();
        var parcel = new Parcel();
        var category = new Category { Name = "c" };

        db.AddRange(parcel, category);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(StartMillis, V7Millis(parcel.Id));
        Assert.Equal(42, category.Id); // an int generator is used when the application registers one
    }

    private sealed class DocumentIdGenerator : IIdGenerator<string>
    {
        private int _next;
        public Type KeyType => typeof(string);
        public string Generate() => $"doc-{++_next}";
        object IIdGenerator.Generate() => Generate();
    }

    private sealed class SequenceLongGenerator(long start) : IIdGenerator<long>
    {
        private long _next = start;
        public Type KeyType => typeof(long);
        public long Generate() => _next++;
        object IIdGenerator.Generate() => Generate();
    }

    private sealed class FixedIntGenerator : IIdGenerator<int>
    {
        public Type KeyType => typeof(int);
        public int Generate() => 42;
        object IIdGenerator.Generate() => Generate();
    }
}
