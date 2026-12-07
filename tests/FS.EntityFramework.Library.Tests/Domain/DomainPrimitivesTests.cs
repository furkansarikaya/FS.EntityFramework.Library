using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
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
        Assert.Equal(0, new Money(null).GetHashCode());
        Assert.True(Money.Same(new Money(1), new Money(1)));
        Assert.False(Money.Same(new Money(1), null!));
        Assert.True(Money.Same(null!, null!));
        Assert.True(Money.Different(new Money(1), new Money(2)));
    }

    [Fact]
    public void Base_entities_compare_by_type_and_key_and_manage_events()
    {
        Assert.Equal(new Category { Id = 1 }, new Category { Id = 1 });
        Assert.NotEqual(new Category { Id = 1 }, new Category { Id = 2 });
        Assert.False(new Category { Id = 1 }.Equals(new OrderLine { Id = 1 }));
        Assert.False(new Category { Id = 1 }.Equals(null));

        var shipment = new Shipment();
        var pinged = new ShipmentPinged();
        shipment.Ping();
        Assert.Single(shipment.DomainEvents);
        shipment.ClearDomainEvents();
        Assert.Empty(shipment.DomainEvents);
        Assert.NotEqual(Guid.Empty, pinged.EventId);
    }

    [Fact]
    public async Task ToPaginate_pages_queries_with_an_offset_index()
    {
        using var host = TestHost.Build();
        Seed.NumberedProducts(host.Db, 5);
        var query = host.Db.Products.OrderBy(p => p.Id).Select(p => p.Id);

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
