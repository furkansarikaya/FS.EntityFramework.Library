using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.Paging;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Domain;

public sealed class DomainPrimitivesTests
{
    [Fact]
    public void DomainGuard_throws_only_for_broken_rules_and_invalid_values()
    {
        DomainGuard.Against(new QuantityMustBePositiveRule(1));
        DomainGuard.Against(new QuantityMustBePositiveRule(1), new QuantityMustBePositiveRule(2));
        IBusinessRule[] ruleArray = [new QuantityMustBePositiveRule(1), new QuantityMustBePositiveRule(2)];
        DomainGuard.Against(ruleArray);
        DomainGuard.Against(false, "never");
        DomainGuard.AgainstNull("x", "p");
        DomainGuard.AgainstNullOrEmpty("x", "p");
        DomainGuard.AgainstNullOrWhiteSpace("x", "p");
        DomainGuard.AgainstNegative(0m, "p");
        DomainGuard.AgainstNegativeOrZero(1m, "p");
        DomainGuard.AgainstOutOfRange(5, 1, 10, "p");
        DomainGuard.AgainstNullOrEmpty(new[] { 1 }, "p");

        var broken = Assert.Throws<BusinessRuleValidationException>(() =>
            DomainGuard.Against(new QuantityMustBePositiveRule(1), new QuantityMustBePositiveRule(0)));
        Assert.Equal(nameof(QuantityMustBePositiveRule), broken.ErrorCode);
        Assert.IsType<QuantityMustBePositiveRule>(broken.BrokenRule);
        Assert.Equal(true, broken.Data["ExposeMessage"]);
        Assert.Equal(nameof(QuantityMustBePositiveRule), broken.Data["ErrorCode"]);

        var generic = Assert.Throws<BusinessRuleValidationException>(() => DomainGuard.Against(true, "custom message"));
        Assert.Equal("custom message", generic.Message);
        Assert.Equal("DOMAIN_RULE_VIOLATION", generic.ErrorCode);
        Assert.True(generic.BrokenRule.IsBroken());
        Assert.Equal("E1", Assert.Throws<BusinessRuleValidationException>(() => DomainGuard.Against(true, "m", "E1")).ErrorCode);

        Assert.Equal("p", Assert.Throws<ArgumentNullException>(() => DomainGuard.AgainstNull<string>(null, "p")).ParamName);
        Assert.Throws<ArgumentException>(() => DomainGuard.AgainstNullOrEmpty((string?)null, "p"));
        Assert.Throws<ArgumentException>(() => DomainGuard.AgainstNullOrEmpty("", "p"));
        Assert.Throws<ArgumentException>(() => DomainGuard.AgainstNullOrWhiteSpace(" ", "p"));
        Assert.Throws<ArgumentException>(() => DomainGuard.AgainstNegative(-0.01m, "p"));
        Assert.Throws<ArgumentException>(() => DomainGuard.AgainstNegativeOrZero(0m, "p"));
        Assert.Contains("between 1 and 10", Assert.Throws<ArgumentOutOfRangeException>(() => DomainGuard.AgainstOutOfRange(11, 1, 10, "p")).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => DomainGuard.AgainstOutOfRange(0, 1, 10, "p"));
        Assert.Throws<ArgumentException>(() => DomainGuard.AgainstNullOrEmpty((int[]?)null, "p"));
        Assert.Throws<ArgumentException>(() => DomainGuard.AgainstNullOrEmpty(Array.Empty<int>(), "p"));
    }

    [Fact]
    public void Aggregates_check_rules_and_track_versions()
    {
        var order = new Order { Number = "R" };
        Assert.Equal(1, order.Version);
        Assert.Equal(7, order.Id.Version);

        var ex = Assert.Throws<BusinessRuleValidationException>(() => order.AddLine(1, 0));
        Assert.Equal("Quantity must be positive, was 0.", ex.Message);
        Assert.Equal(1, order.Version);
        Assert.Empty(order.DomainEvents);

        order.AddLine(1, 1);
        Assert.Equal(2, order.Version);
    }

    [Fact]
    public void Domain_exceptions_carry_codes_and_details()
    {
        var notFound = new AggregateNotFoundException(typeof(Order), 5);
        Assert.Equal("Order with ID '5' was not found", notFound.Message);
        Assert.Equal("AGGREGATE_NOT_FOUND", notFound.ErrorCode);
        Assert.Contains("AggregateType = Order", notFound.Details!.ToString());

        var invariant = new DomainInvariantViolationException("broken", new { Field = "x" });
        Assert.Equal("DOMAIN_INVARIANT_VIOLATION", invariant.ErrorCode);
        Assert.NotNull(invariant.Details);

        var custom = new CustomDomainException("m");
        Assert.Equal(nameof(CustomDomainException), custom.ErrorCode);
        Assert.Null(custom.Details);
        var inner = new InvalidOperationException("inner");
        var wrapped = new CustomDomainException("w", inner);
        Assert.Same(inner, wrapped.InnerException);
        Assert.Equal(nameof(CustomDomainException), wrapped.ErrorCode);
        Assert.Equal("C", new CustomDomainException("w", inner, "C", 1).ErrorCode);
    }

    [Fact]
    public void Value_objects_compare_by_components()
    {
        var a = new Address("Main St", "Izmir");
        var b = new Address("Main St", "Izmir");
        var c = new Address("Main St", "Ankara");
        ValueObject? none = null;

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.False(a != b);
        Assert.NotEqual(a, c);
        Assert.True(a != c);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.False(a.Equals(null));
        Assert.False(a.Equals(new Money(1)));
        Assert.False(a == none);
        Assert.False(none == a);
        Assert.True(none == null);
        Assert.Equal(new Money(null).GetHashCode(), new Money(null).GetHashCode());
        Assert.True(Money.Same(new Money(1), new Money(1)));
        Assert.False(Money.Same(new Money(1), null!));
        Assert.True(Money.Same(null!, null!));
        Assert.True(Money.Different(new Money(1), new Money(2)));
    }

    [Fact]
    public void Base_entities_compare_by_type_and_key_and_manage_events()
    {
        var sameKey1 = new Category { Id = 1 };
        var sameKey2 = new Category { Id = 1 };
        Assert.Equal(sameKey1, sameKey2);
        Assert.Equal(sameKey1.GetHashCode(), sameKey2.GetHashCode());
        Assert.NotEqual(new Category { Id = 1 }, new Category { Id = 2 });
        Assert.False(new Category { Id = 1 }.Equals(new OrderLine { Id = 1 }));
        Assert.False(new Category { Id = 1 }.Equals(null));

        // DomainEvents is one cached read-only view of the live list: taken before the changes, it still sees them
        var shipment = new Shipment();
        var events = shipment.DomainEvents;
        Assert.Same(events, shipment.DomainEvents);
        Assert.False(events is ICollection<IDomainEvent> { IsReadOnly: false });
        var pinged = new ShipmentPinged();
        shipment.Ping();
        Assert.Single(events);
        shipment.AddDomainEvent(pinged);
        Assert.Equal(2, events.Count);
        shipment.RemoveDomainEvent(pinged);
        Assert.Single(events);
        shipment.ClearDomainEvents();
        Assert.Empty(events);
        Assert.NotEqual(Guid.Empty, pinged.EventId);
    }

    [Fact]
    public void Value_objects_without_components_hash_to_a_stable_value()
    {
        var first = new NoComponents();
        var second = new NoComponents();
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void Transient_entities_are_equal_only_by_reference()
    {
        // Regression: two new entities (default key) were Equal, so a HashSet or Distinct() kept only one of them
        var first = new Category();
        var second = new Category();
        Assert.NotEqual(first, second);
        Assert.False(first == second);
        Assert.Equal(first, first);
        Assert.Equal(2, new HashSet<Category> { first, second }.Count);
        Assert.NotEqual(new Category { Id = 1 }, first);
        Assert.NotEqual(first, new Category { Id = 1 });

        // Null keys of reference-type keys are transient too (this threw NullReferenceException)
        Assert.NotEqual(new Document(), new Document());
        Assert.NotEqual(new Parcel(), new Parcel());
        Assert.Equal(new Document { Id = "a" }, new Document { Id = "a" });
    }

    [Fact]
    public async Task ToPaginate_pages_queries_with_an_offset_index()
    {
        using var host = TestHost.Build();
        Seed.NumberedProducts(host.Db, 5);
        var query = host.Db.Products.OrderBy(p => p.Id).Select(p => p.Id);

        // ToPaginate is zero-based: index 0 is the first page (QueryableExtensions.ApplyPaging is one-based)
        var first = query.ToPaginate(0, 2);
        var last = await query.ToPaginateAsync(2, 2, cancellationToken: Ct);
        var offset = query.ToPaginate(1, 2, from: 1);

        Assert.Equal([1, 2], first.Items);
        Assert.Equal((0, 2, 0, 5, 3, false, true), (first.Index, first.Size, first.From, first.Count, first.Pages, first.HasPrevious, first.HasNext));
        Assert.Equal([5], last.Items);
        Assert.Equal((true, false), (last.HasPrevious, last.HasNext));
        Assert.Equal([1, 2], offset.Items);
        Assert.Throws<ArgumentException>(() => query.ToPaginate(0, 2, from: 1));
        await Assert.ThrowsAsync<ArgumentException>(() => query.ToPaginateAsync(0, 2, from: 1, cancellationToken: Ct));
    }

    [Fact]
    public async Task ToPaginate_and_ApplyPaging_validate_their_arguments_before_querying()
    {
        // Regression: a zero size gave Pages = int.MaxValue (count / 0.0), negative values reached the database, and a
        // large index overflowed into a negative offset
        using var host = TestHost.Build();
        Seed.NumberedProducts(host.Db, 5);
        var query = host.Db.Products.OrderBy(p => p.Id).Select(p => p.Id);
        host.Commands.Reset();

        foreach (var (index, size, from) in new[] { (0, 0, 0), (0, -1, 0), (-1, 2, 0), (1, 2, -1), (int.MaxValue, 2, 0) })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => query.ToPaginate(index, size, from));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => query.ToPaginateAsync(index, size, from, Ct));
        }
        Assert.Equal("pageIndex", Assert.Throws<ArgumentOutOfRangeException>(() => query.ApplyPaging(0, 2)).ParamName);
        Assert.Equal("pageSize", Assert.Throws<ArgumentOutOfRangeException>(() => query.ApplyPaging(1, 0)).ParamName);
        Assert.Equal("pageIndex", Assert.Throws<ArgumentOutOfRangeException>(() => query.ApplyPaging(int.MaxValue, 2)).ParamName);
        Assert.Equal("size", Assert.Throws<ArgumentOutOfRangeException>(() => query.ToPaginate(0, 0)).ParamName);
        Assert.Equal("index", Assert.Throws<ArgumentOutOfRangeException>(() => query.ToPaginate(int.MaxValue, 2)).ParamName);
        Assert.Empty(host.Commands.Commands);

        // The largest offset that fits is accepted
        Assert.Empty(query.ToPaginate(int.MaxValue, 1).Items);
    }

    [Theory]
    [InlineData(0, 3, 0)]
    [InlineData(1, 3, 1)]
    [InlineData(3, 3, 1)]
    [InlineData(4, 3, 2)]
    [InlineData(9, 3, 3)]
    [InlineData(10, 3, 4)]
    [InlineData(10, 1, 10)]
    [InlineData(10, 10, 1)]
    [InlineData(10, 11, 1)]
    public void Pages_counts_the_last_partial_page(int count, int size, int pages)
    {
        var page = Enumerable.Range(1, count).AsQueryable().ToPaginate(0, size);

        Assert.Equal((count, pages), (page.Count, page.Pages));
        Assert.Equal(pages > 1, page.HasNext);
        Assert.Equal(Math.Min(count, size), page.Items.Count);
    }

    [Fact]
    public void Paginate_has_no_enumerable_constructors_left()
    {
        // The internal IEnumerable constructors were never called (ToPaginate builds pages itself) and were removed
        static bool TakesEnumerable(Type type) => type
            .GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .Any(c => c.GetParameters().Any(p => p.ParameterType.IsGenericType &&
                                                 p.ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)));

        var converted = typeof(Paginate<>).Assembly.GetType("FS.EntityFramework.Library.Paging.Paginate`2", throwOnError: true)!;
        Assert.False(TakesEnumerable(typeof(Paginate<int>)));
        Assert.False(TakesEnumerable(converted.MakeGenericType(typeof(int), typeof(string))));
    }

    [Fact]
    public void Paginate_helpers_create_empty_and_converted_pages()
    {
        var empty = Paginate.Empty<int>();
        Assert.Empty(empty.Items);
        Assert.Equal((0, 0, false, false), (empty.Count, empty.Pages, empty.HasPrevious, empty.HasNext));

        var source = new[] { 1, 2, 3, 4, 5 }.AsQueryable().ToPaginate(1, 2);
        var converted = Paginate.From(source, items => items.Select(i => $"#{i}"));

        Assert.Equal(["#3", "#4"], converted.Items);
        Assert.Equal((1, 2, 0, 5, 3, true, true), (converted.Index, converted.Size, converted.From, converted.Count, converted.Pages, converted.HasPrevious, converted.HasNext));
    }

    private sealed class CustomDomainException : DomainException
    {
        public CustomDomainException(string message) : base(message)
        {
        }

        public CustomDomainException(string message, Exception inner, string? code = null, object? details = null)
            : base(message, inner, code, details)
        {
        }
    }

    private sealed class NoComponents : ValueObject
    {
        protected override IEnumerable<object> GetEqualityComponents() => [];
    }

    private sealed class Money(decimal? amount) : ValueObject
    {
        public static bool Same(Money left, Money right) => EqualOperator(left, right);

        public static bool Different(Money left, Money right) => NotEqualOperator(left, right);

        protected override IEnumerable<object> GetEqualityComponents()
        {
            yield return amount!;
        }
    }
}
