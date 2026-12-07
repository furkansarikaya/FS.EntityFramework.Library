using System.Reflection;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Domain;

public sealed class ComplexValueObjectConventionTests
{
    [Fact]
    public async Task Get_only_value_objects_round_trip_including_nested_and_null_optional()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        var options = new DbContextOptionsBuilder<ValueObjectContext>().UseSqlite(connection).Options;

        await using (var db = new ValueObjectContext(options))
        {
            await db.Database.EnsureCreatedAsync(Ct);
            var entityType = db.Model.FindEntityType(typeof(ValueObjectOwner))!;
            Assert.NotNull(entityType.FindComplexProperty(nameof(ValueObjectOwner.Address)));
            Assert.Null(entityType.FindProperty(nameof(ValueObjectOwner.Address)));

            var address = entityType.FindComplexProperty(nameof(ValueObjectOwner.Address))!.ComplexType;
            Assert.NotNull(address.FindProperty(nameof(Address.City)));
            Assert.NotNull(address.FindProperty(nameof(Address.PostalCode)));
            Assert.Null(address.FindProperty(nameof(Address.Display)));
            var location = entityType.FindComplexProperty(nameof(ValueObjectOwner.Location))!.ComplexType;
            Assert.NotNull(location.FindComplexProperty(nameof(Location.Address)));

            db.Owners.Add(new ValueObjectOwner
            {
                Id = 1,
                Address = new Address("Istanbul", "34000"),
                Optional = null,
                Location = new Location("Home", new Address("Ankara", "06000"))
            });
            db.Owners.Add(new ValueObjectOwner
            {
                Id = 2,
                Address = new Address("Izmir", "35000"),
                Optional = new Address("Bursa", "16000"),
                Location = new Location("Work", new Address("Adana", "01000"))
            });
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = new ValueObjectContext(options))
        {
            var first = await db.Owners.SingleAsync(o => o.Id == 1, Ct);
            var second = await db.Owners.SingleAsync(o => o.Id == 2, Ct);

            Assert.Equal(new Address("Istanbul", "34000"), first.Address);
            Assert.True(first.Address == new Address("Istanbul", "34000"));
            Assert.Null(first.Optional);
            Assert.Equal(new Location("Home", new Address("Ankara", "06000")), first.Location);
            Assert.Equal(new Address("Bursa", "16000"), second.Optional);
            Assert.Equal("Adana", second.Location.Address.City);
        }
    }

    [Fact]
    public void Explicit_OwnsOne_configuration_overrides_the_convention()
    {
        var options = new DbContextOptionsBuilder<OwnsOneContext>().UseSqlite("Data Source=:memory:").Options;
        using var db = new OwnsOneContext(options);

        var entityType = db.Model.FindEntityType(typeof(ValueObjectOwner))!;

        Assert.NotNull(entityType.FindNavigation(nameof(ValueObjectOwner.Address)));
        Assert.Null(entityType.FindComplexProperty(nameof(ValueObjectOwner.Address)));
    }

    [Fact]
    public void Get_only_mapping_does_not_apply_to_types_that_are_not_value_objects_and_is_added_once()
    {
        var options = new DbContextOptionsBuilder<PlainContext>().UseSqlite("Data Source=:memory:").Options;
        using var db = new PlainContext(options);

        var plain = db.Model.FindEntityType(typeof(PlainOwner))!
            .FindComplexProperty(nameof(PlainOwner.Plain))!.ComplexType;

        Assert.NotNull(plain.FindProperty(nameof(PlainType.Writable)));
        Assert.Null(plain.FindProperty(nameof(PlainType.ReadOnly)));
        Assert.Equal([true, false], db.EnsureResults);
    }

    [Fact]
    public void Selector_returns_only_concrete_non_generic_value_objects()
    {
#pragma warning disable IL2026 // The test explicitly scans its own assembly.
        var types = ComplexValueObjectExtensions.GetValueObjectTypes(Assembly.GetExecutingAssembly());
#pragma warning restore IL2026

        Assert.Contains(typeof(Address), types);
        Assert.Contains(typeof(Location), types);
        Assert.DoesNotContain(typeof(AbstractAddress), types);
        Assert.DoesNotContain(typeof(GenericAddress<>), types);
        Assert.DoesNotContain(typeof(ConcreteGenericAddress<>), types);
        Assert.DoesNotContain(typeof(ConcreteGenericAddress<int>), types);
        Assert.All(types, t => Assert.True(typeof(ValueObject).IsAssignableFrom(t)));
    }

    public sealed class ValueObjectContext(DbContextOptions<ValueObjectContext> options) : DbContext(options)
    {
        public DbSet<ValueObjectOwner> Owners => Set<ValueObjectOwner>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
#pragma warning disable IL2026 // The test explicitly scans its own assembly to verify the convention.
            configurationBuilder.ComplexValueObjectsFromAssembly(Assembly.GetExecutingAssembly());
#pragma warning restore IL2026
        }
    }

    public sealed class OwnsOneContext(DbContextOptions<OwnsOneContext> options) : DbContext(options)
    {
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
#pragma warning disable IL2026 // The test explicitly scans its own assembly to verify precedence.
            configurationBuilder.ComplexValueObjectsFromAssembly(Assembly.GetExecutingAssembly());
#pragma warning restore IL2026
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ValueObjectOwner>(b =>
            {
                b.Ignore(o => o.Optional);
                b.Ignore(o => o.Location);
                b.OwnsOne(o => o.Address, a =>
                {
                    a.Property(x => x.City);
                    a.Property(x => x.PostalCode);
                });
            });
        }
    }

    public sealed class PlainContext(DbContextOptions<PlainContext> options) : DbContext(options)
    {
        public List<bool> EnsureResults { get; } = [];

        public DbSet<PlainOwner> Owners => Set<PlainOwner>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder.ComplexProperties<PlainType>();
            EnsureResults.Add(ComplexValueObjectExtensions.EnsureConvention(configurationBuilder));
            EnsureResults.Add(ComplexValueObjectExtensions.EnsureConvention(configurationBuilder));
        }
    }

    public sealed class PlainOwner
    {
        public int Id { get; set; }
        public PlainType Plain { get; set; } = new();
    }

    public sealed class PlainType
    {
        public string Writable { get; set; } = "";
        public string ReadOnly { get; } = "x";
    }

    public sealed class ValueObjectOwner
    {
        public int Id { get; set; }
        public Address Address { get; set; } = new("", "");
        public Address? Optional { get; set; }
        public Location Location { get; set; } = new("", new Address("", ""));
    }

    public sealed class Address(string city, string postalCode) : ValueObject
    {
        public string City { get; } = city;
        public string PostalCode { get; } = postalCode;
        public string Display => $"{City} {PostalCode}";

        protected override IEnumerable<object> GetEqualityComponents()
        {
            yield return City;
            yield return PostalCode;
        }
    }

    public sealed class Location : ValueObject
    {
        // EF cannot bind a constructor parameter to a nested complex property, so nested value objects need this.
        private Location()
        {
            Label = "";
            Address = new Address("", "");
        }

        public Location(string label, Address address)
        {
            Label = label;
            Address = address;
        }

        public string Label { get; }
        public Address Address { get; }

        protected override IEnumerable<object> GetEqualityComponents()
        {
            yield return Label;
            yield return Address;
        }
    }

    public abstract class AbstractAddress : ValueObject
    {
    }

    public abstract class GenericAddress<T> : ValueObject
    {
        protected override IEnumerable<object> GetEqualityComponents()
        {
            yield return typeof(T);
        }
    }

    public class ConcreteGenericAddress<T> : ValueObject
    {
        public T? Value { get; set; }

        protected override IEnumerable<object> GetEqualityComponents()
        {
            yield return Value!;
        }
    }
}
