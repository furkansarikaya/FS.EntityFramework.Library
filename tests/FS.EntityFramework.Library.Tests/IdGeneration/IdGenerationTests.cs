using FS.EntityFramework.Library.Common;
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
        // Integer keys stay store-generated (identity), as the convention says, even with an IIdGenerator<long>
        Assert.Equal(1, customer.Id);
        Assert.Equal(1, warehouse.Id);
        Assert.IsType<SequenceLongGenerator>(host.Services.GetRequiredService<IIdGenerator<long>>());
        Assert.Equal(StartMillis, V7Millis(shipment.Id));
    }

    [Fact]
    public async Task Store_generated_integer_keys_are_not_overwritten_by_a_registered_generator()
    {
        // Regression: the save interceptor replaced the temporary value of an identity key with IIdGenerator<int>,
        // although the convention and the docs leave integer keys to the database
        using var host = TestHost.Build(b => b.WithIdGeneration().WithGenerator<int>(new FixedIntGenerator()).Complete());
        var category = new Category { Name = "c" };
        host.Db.Categories.Add(category);
        Assert.True(host.Db.Entry(category).Property(c => c.Id).IsTemporary);

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(1, category.Id);
    }

    [Fact]
    public async Task Integer_keys_configured_ValueGeneratedNever_are_filled_by_a_registered_generator()
    {
        using var host = TestHost.Build(b => b.WithIdGeneration().WithGenerator<int>(new FixedIntGenerator()).Complete());
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<ManualIntKeyContext>().UseSqlite(connection)
            .AddInterceptors(new IdGenerationInterceptor(host.Services.GetRequiredService<IIdGeneratorFactory>())).Options;
        await using var db = new ManualIntKeyContext(options);
        db.Database.EnsureCreated();
        var note = new ManualIntKeyNote { Text = "n" };

        db.Notes.Add(note);
        Assert.False(db.Entry(note).Property(n => n.Id).IsTemporary);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(42, note.Id);
    }

    public sealed class ManualIntKeyNote : BaseEntity<int>
    {
        public string Text { get; set; } = string.Empty;
    }

    private sealed class ManualIntKeyContext(DbContextOptions<ManualIntKeyContext> options) : DbContext(options)
    {
        public DbSet<ManualIntKeyNote> Notes => Set<ManualIntKeyNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<ManualIntKeyNote>().Property(n => n.Id).ValueGeneratedNever();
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

    [Fact]
    public void Monotonic_guid_v7_is_strictly_increasing_and_has_valid_bits()
    {
        var time = new FakeTimeProvider(TestHost.Start);
        var generator = new GuidV7Generator(time, monotonic: true);
        var previous = generator.Generate();
        Span<byte> bytes = stackalloc byte[16];

        for (var i = 0; i < 10_000; i++)
        {
            var current = generator.Generate();
            Assert.True(string.CompareOrdinal(previous.ToString("N"), current.ToString("N")) < 0);
            Assert.Equal(7, current.Version);
            current.TryWriteBytes(bytes, bigEndian: true, out _);
            Assert.Equal(0b10, bytes[8] >> 6);
            previous = current;
        }
    }

    [Fact]
    public void Monotonic_guid_v7_seeds_rand_a_below_0x800_and_advances_logical_timestamp_on_overflow()
    {
        var generator = new GuidV7Generator(new FakeTimeProvider(TestHost.Start), monotonic: true);
        var first = generator.Generate();
        Assert.InRange(RandA(first), 0, 0x7FF);
        Assert.Equal(StartMillis, V7Millis(first));

        // At least 2048 ids fit in the millisecond; the counter then hits 0xFFF and the logical timestamp advances.
        var previous = first;
        var current = first;
        for (var i = 0; i < 0x1000 && V7Millis(current) == StartMillis; i++)
        {
            previous = current;
            current = generator.Generate();
        }

        Assert.Equal(StartMillis + 1, V7Millis(current));
        Assert.Equal(0xFFF, RandA(previous));
        Assert.InRange(RandA(current), 0, 0x7FF);
        Assert.True(string.CompareOrdinal(previous.ToString("N"), current.ToString("N")) < 0);
    }

    [Fact]
    public void Monotonic_guid_v7_keeps_increasing_when_the_clock_moves_backwards()
    {
        var time = new SettableTimeProvider(TestHost.Start.AddMilliseconds(50));
        var generator = new GuidV7Generator(time, monotonic: true);
        var before = generator.Generate();

        time.Now = TestHost.Start;
        var after = generator.Generate();

        Assert.True(string.CompareOrdinal(before.ToString("N"), after.ToString("N")) < 0);
        Assert.Equal(StartMillis + 50, V7Millis(after));
        Assert.Equal(7, after.Version);
    }

    [Fact]
    public void Monotonic_guid_v7_follows_the_clock_when_it_advances()
    {
        var time = new FakeTimeProvider(TestHost.Start);
        var generator = new GuidV7Generator(time, monotonic: true);
        var first = generator.Generate();
        time.Advance(TimeSpan.FromMilliseconds(3));
        var second = generator.Generate();

        Assert.True(string.CompareOrdinal(first.ToString("N"), second.ToString("N")) < 0);
        Assert.Equal(StartMillis + 3, V7Millis(second));
    }

    [Fact]
    public void Monotonic_guid_v7_is_unique_and_valid_under_concurrency()
    {
        var generator = new GuidV7Generator(new FakeTimeProvider(TestHost.Start), monotonic: true);
        var ids = new Guid[8_000];

        Parallel.For(0, ids.Length, i => ids[i] = generator.Generate());

        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Equal(7, id.Version));
        Assert.All(ids, id =>
        {
            Span<byte> bytes = stackalloc byte[16];
            id.TryWriteBytes(bytes, bigEndian: true, out _);
            Assert.Equal(0b10, bytes[8] >> 6);
        });
    }

    [Fact]
    public void Guid_v7_default_path_uses_the_injected_time_provider()
    {
        var time = new FakeTimeProvider(TestHost.Start);
        var generator = new GuidV7Generator(time);

        Assert.Equal(StartMillis, V7Millis(generator.Generate()));
        time.Advance(TimeSpan.FromMilliseconds(17));
        Assert.Equal(StartMillis + 17, V7Millis(generator.Generate()));
    }

    [Fact]
    public void WithGuidV7_registers_a_singleton_generator()
    {
        using var host = TestHost.Build(b => b.WithGuidV7());
        using var scope = host.Services.CreateScope();

        Assert.Same(host.Services.GetRequiredService<IIdGenerator<Guid>>(),
            scope.ServiceProvider.GetRequiredService<IIdGenerator<Guid>>());
    }

    [Fact]
    public void WithGuidV7_options_object_carries_monotonic_into_the_container()
    {
        using var host = TestHost.Build(b => b.WithGuidV7(new GuidV7Options { Monotonic = true }));
        var generator = host.Services.GetRequiredService<IIdGenerator<Guid>>();

        // The clock does not advance: only the monotonic counter keeps these ordered.
        var ids = Enumerable.Range(0, 200).Select(_ => generator.Generate()).ToArray();

        for (var i = 1; i < ids.Length; i++)
            Assert.True(string.CompareOrdinal(ids[i - 1].ToString("N"), ids[i].ToString("N")) < 0);
    }

    [Fact]
    public void WithGuidV7_rejects_null_options()
    {
        var builder = new ServiceCollection().AddFSEntityFramework<TestDbContext>();

        Assert.Throws<ArgumentNullException>(() => builder.WithGuidV7((GuidV7Options)null!));
    }

    [Fact]
    public void WithUlid_registers_singleton_generator()
    {
        using var host = TestHost.Build(b => b.WithUlid());
        using var scope = host.Services.CreateScope();

        Assert.Same(host.Services.GetRequiredService<IIdGenerator<Ulid>>(),
            scope.ServiceProvider.GetRequiredService<IIdGenerator<Ulid>>());
    }

    private static async Task<Guid> AddShipment(TestHarness host)
    {
        var shipment = new Shipment();
        host.Db.Shipments.Add(shipment);
        await host.Db.SaveChangesAsync(Ct);
        return shipment.Id;
    }

    private static int RandA(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return ((bytes[6] & 0x0F) << 8) | bytes[7];
    }

    private sealed class SettableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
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
        Assert.Equal(1, category.Id); // integer keys remain store-generated even when a library generator is registered
    }

    [Fact]
    public async Task Interceptor_fills_Id_when_it_is_not_the_whole_primary_key_and_keeps_assigned_values()
    {
        await using var provider = new ServiceCollection()
            .AddScoped<IIdGenerator<Guid>>(_ => new SequenceGuidGenerator())
            .BuildServiceProvider();
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var interceptor = new IdGenerationInterceptor(new IdGeneratorFactory(provider));
        var options = new DbContextOptionsBuilder<KeyShapesContext>().UseSqlite(connection).AddInterceptors(interceptor).Options;
        await using var db = new KeyShapesContext(options);
        db.Database.EnsureCreated();
        var preset = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var byCode = new KeyedByCode { Code = "a" };
        var composite = new CompositeKeyed { Line = 1 };
        var compositePreset = new CompositeKeyed { Line = 2, Id = preset };
        var holder = new TagHolder { Id = preset, Tag = new OwnedTag() };

        db.AddRange(byCode, composite, compositePreset, holder);
        await db.SaveChangesAsync(Ct);

        // Non-key Id, Id inside a composite key and the Id of an owned type are filled; assigned ids are kept
        Guid[] generated = [byCode.Id, composite.Id, holder.Tag.Id];
        Assert.All(generated, id => Assert.NotEqual(Guid.Empty, id));
        Assert.Equal(3, generated.Distinct().Count());
        Assert.Equal(preset, compositePreset.Id);
        Assert.Equal(preset, holder.Id);
        var fresh = new KeyShapesContext(options);
        Assert.Equal(composite.Id, (await fresh.Set<CompositeKeyed>().SingleAsync(c => c.Line == 1, Ct)).Id);
        Assert.Equal(holder.Tag.Id, (await fresh.Set<TagHolder>().SingleAsync(Ct)).Tag!.Id);
    }

    [Fact]
    public async Task Interceptor_treats_a_configured_sentinel_as_unassigned_and_keeps_the_default_value()
    {
        await using var provider = new ServiceCollection()
            .AddScoped<IIdGenerator<Guid>>(_ => new SequenceGuidGenerator())
            .BuildServiceProvider();
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var interceptor = new IdGenerationInterceptor(new IdGeneratorFactory(provider));
        var options = new DbContextOptionsBuilder<KeyShapesContext>().UseSqlite(connection).AddInterceptors(interceptor).Options;
        await using var db = new KeyShapesContext(options);
        db.Database.EnsureCreated();
        var atSentinel = new SentinelKeyed { Id = KeyShapesContext.Sentinel, Label = "s" };
        var atDefault = new SentinelKeyed { Id = Guid.Empty, Label = "d" };

        db.AddRange(atSentinel, atDefault);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-000000000001"), atSentinel.Id);
        Assert.Equal(Guid.Empty, atDefault.Id); // a real value once a sentinel is configured
    }

    public sealed class SentinelKeyed : BaseEntity<Guid>
    {
        public string Label { get; set; } = "";
    }

    public sealed class KeyedByCode : BaseEntity<Guid>
    {
        public string Code { get; set; } = "";
    }

    public sealed class CompositeKeyed : BaseEntity<Guid>
    {
        public int Line { get; set; }
    }

    public sealed class TagHolder : BaseEntity<Guid>
    {
        public OwnedTag? Tag { get; set; }
    }

    public sealed class OwnedTag : BaseEntity<Guid>
    {
        public string Text { get; set; } = "t";
    }

    private sealed class KeyShapesContext(DbContextOptions<KeyShapesContext> options) : DbContext(options)
    {
        public static readonly Guid Sentinel = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<KeyedByCode>(b =>
            {
                b.HasKey(e => e.Code);
                b.Ignore(e => e.DomainEvents);
            });
            modelBuilder.Entity<CompositeKeyed>(b =>
            {
                b.HasKey(e => new { e.Line, e.Id });
                b.Ignore(e => e.DomainEvents);
            });
            modelBuilder.Entity<SentinelKeyed>(b =>
            {
                b.Property(e => e.Id).ValueGeneratedNever().HasSentinel(Sentinel);
                b.Ignore(e => e.DomainEvents);
            });
            modelBuilder.Entity<TagHolder>(b =>
            {
                b.Property(e => e.Id).ValueGeneratedNever();
                b.Ignore(e => e.DomainEvents);
                b.OwnsOne(e => e.Tag, t => t.Ignore(x => x.DomainEvents));
            });
        }
    }

    private sealed class SequenceGuidGenerator : IIdGenerator<Guid>
    {
        private int _next;
        public Type KeyType => typeof(Guid);
        public Guid Generate() => new($"00000000-0000-0000-0000-{++_next:D12}");
        object IIdGenerator.Generate() => Generate();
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
