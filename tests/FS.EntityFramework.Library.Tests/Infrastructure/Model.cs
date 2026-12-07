using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

// Test model shared by every test. One DbContext type (TestDbContext) maps all of it, so EF Core builds the model once
// per configuration; tests that need a different model use their own small DbContext type (see BadModels.cs).

public enum ProductStatus
{
    Draft,
    Active,
    Discontinued
}

/// <summary>int key, auditable, soft-deletable, tenant-filtered; carries one property of every filterable type.</summary>
public class Product : BaseAuditableEntity<int>, ISoftDelete
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int Stock { get; set; }
    public long Views { get; set; }
    public double Rating { get; set; }
    public float Weight { get; set; }
    public short Rank { get; set; }
    public bool IsActive { get; set; }
    public ProductStatus Status { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public DateOnly? AvailableFrom { get; set; }
    public Guid? ExternalId { get; set; }
    public int? ParentStock { get; set; }
    public int Tenant { get; set; } = 1;
    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class Category : BaseEntity<int>
{
    public string Name { get; set; } = string.Empty;
    public List<Product> Products { get; set; } = [];
}

/// <summary>long key.</summary>
/// <summary>Reads the excluded hash through an interface.</summary>
public interface IHasHash
{
    string PasswordHash { get; }
}

public class Customer : BaseEntity<long>, IHasHash
{
    public string Name { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string PasswordHash { get; set; } = string.Empty;
    public List<Order> Orders { get; set; } = [];

    /// <summary>A get-only CLR property: not mapped by EF Core.</summary>
    public string Display => $"{Name} <{Email}>";
}

/// <summary>Value object, mapped as an owned type (ShippingAddress) and as a complex property (BillingAddress).</summary>
public sealed class Address : ValueObject
{
    public Address(string street, string city)
    {
        Street = street;
        City = city;
    }

    public string Street { get; private set; }
    public string City { get; private set; }

    protected override IEnumerable<object> GetEqualityComponents()
    {
        yield return Street;
        yield return City;
    }
}

/// <summary>Guid aggregate root (v7 id from its constructor), soft-deletable, tenant-filtered, raises domain events.</summary>
public class Order : AggregateRoot, ISoftDelete
{
    /// <summary>Deterministic: the v7 identifier's timestamp is the tests' fixed start time, not the system clock.</summary>
    public Order() : base(TestHost.Start)
    {
    }

    public Order(DateTimeOffset createdAt) : base(createdAt)
    {
    }

    public Order(Guid id) : base(id)
    {
    }

    public string Number { get; set; } = string.Empty;
    public int Tenant { get; set; } = 1;
    public int Priority { get; set; }
    public long? CustomerId { get; set; }
    public Customer? Customer { get; set; }
    public List<OrderLine> Lines { get; set; } = [];
    public List<OrderNote> Notes { get; set; } = [];
    public List<OrderComment> Comments { get; set; } = [];
    public Address? ShippingAddress { get; set; }
    public Address BillingAddress { get; set; } = new(string.Empty, string.Empty);

    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }

    public void Place() => RaiseDomainEvent(new OrderPlaced(Id, Number));

    public void CheckQuantities(params IBusinessRule[] rules) => CheckRule(rules);

    public OrderLine AddLine(int productId, int quantity)
    {
        CheckRule(new QuantityMustBePositiveRule(quantity));
        var line = new OrderLine { ProductId = productId, Quantity = quantity };
        Lines.Add(line);
        RaiseDomainEvent(new OrderLineAdded(Id, productId, quantity));
        return line;
    }
}

public class OrderLine : BaseEntity<int>
{
    public Guid OrderId { get; set; }
    public int ProductId { get; set; }
    public Product? Product { get; set; }
    public int Quantity { get; set; }
    public List<LineTag> Tags { get; set; } = [];
    public List<LineRemark> Remarks { get; set; } = [];
}

public class LineTag : BaseEntity<int>
{
    public int OrderLineId { get; set; }
    public string Label { get; set; } = string.Empty;
}

/// <summary>Soft-deletable dependent of OrderLine (Order, soft → OrderLine, plain → LineRemark, soft).</summary>
public class LineRemark : BaseEntity<int>, ISoftDelete
{
    public int OrderLineId { get; set; }
    public string Text { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class OrderNote : BaseEntity<int>
{
    public Guid OrderId { get; set; }
    public string Text { get; set; } = string.Empty;
}

/// <summary>Soft-deletable dependent of Order (required relationship).</summary>
public class OrderComment : BaseEntity<int>, ISoftDelete
{
    public Guid OrderId { get; set; }
    public string Text { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

/// <summary>Dependent of Product through an optional relationship (EF Core sets its key to null on Remove).</summary>
public class ProductReview : BaseEntity<int>
{
    public int? ProductId { get; set; }
    public string Text { get; set; } = string.Empty;
}

public sealed class QuantityMustBePositiveRule(int quantity) : BusinessRule
{
    public override bool IsBroken() => quantity <= 0;
    public override string Message => $"Quantity must be positive, was {quantity}.";
}

/// <summary>Aggregate root with a long key (no constructor-assigned id).</summary>
public class Warehouse : AggregateRoot<long>
{
    public string Code { get; set; } = string.Empty;
}

/// <summary>string key.</summary>
public class Document : BaseEntity<string>
{
    public string Title { get; set; } = string.Empty;
}

/// <summary>Guid key with EF Core's convention value generation (OnAdd), auditable, raises events.</summary>
public class Shipment : BaseAuditableEntity<Guid>
{
    public string? Label { get; set; }
    public void Ship() => AddDomainEvent(new ShipmentShipped(Id));
    public void Ping() => AddDomainEvent(new ShipmentPinged());
}

/// <summary>Guid key configured with ConfigureAsGuidV7 (ValueGeneratedNever): filled by the interceptor at save.</summary>
public class Parcel : BaseEntity<Guid>
{
    public string? Label { get; set; }
}

/// <summary>Ulid key mapped by ConfigureUlidEntities.</summary>
public class Gadget : BaseEntity<Ulid>
{
    public string Name { get; set; } = string.Empty;
}

/// <summary>Ulid key mapped by ConfigureAsUlid.</summary>
public class Widget : BaseEntity<Ulid>
{
}

/// <summary>int key with Ulid and Ulid? plain properties (mapped by ConfigureUlidEntities).</summary>
public class GadgetPart : BaseEntity<int>
{
    public Ulid? GadgetRef { get; set; }
    public Ulid Code { get; set; }
}

/// <summary>TPH hierarchy whose root implements ISoftDelete; derived types are filtered through the root.</summary>
public abstract class Animal : BaseEntity<int>, ISoftDelete
{
    public string Name { get; set; } = string.Empty;
    public int Tenant { get; set; } = 1;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class Dog : Animal
{
    public bool GoodBoy { get; set; } = true;
}

public class Cat : Animal
{
    public int Lives { get; set; } = 9;
}

// ===== Domain events =====

public sealed class OrderPlaced(Guid orderId, string number) : DomainEvent
{
    public Guid OrderId { get; } = orderId;
    public string Number { get; } = number;
}

public sealed class OrderLineAdded(Guid orderId, int productId, int quantity) : DomainEvent
{
    public Guid OrderId { get; } = orderId;
    public int ProductId { get; } = productId;
    public int Quantity { get; } = quantity;
}

public sealed class ShipmentShipped(Guid shipmentId) : DomainEvent
{
    public Guid ShipmentId { get; } = shipmentId;
}

/// <summary>Event without any registered handler.</summary>
public sealed class ShipmentPinged : DomainEvent;

public sealed class FixedTimeEvent(DateTime occurredOn) : DomainEvent(occurredOn);

/// <summary>Entity whose only string property is excluded from filtering.</summary>
public class Vault
{
    public int Id { get; set; }
    public string Secret { get; set; } = string.Empty;
}

/// <summary>Opaque value with a value converter and no useful ToString: change history must not expose its type name.</summary>
public sealed class TrailCode(string value)
{
    internal string Value { get; } = value;
}

/// <summary>Composite key (Region, Number); carries ignored, excluded, masked and converted properties for change history.</summary>
public class TrailRecord
{
    public string Region { get; set; } = string.Empty;
    public int Number { get; set; }
    public string Title { get; set; } = string.Empty;
    [FS.EntityFramework.Library.Attributes.AuditIgnore]
    public string? Secret { get; set; }
    public string? Hidden { get; set; }
    public string? Password { get; set; }
    public TrailCode Code { get; set; } = new("none");
}

/// <summary>Implements the audit interfaces explicitly over differently named mapped properties.</summary>
public class Memo : BaseEntity<int>, ICreationAuditableEntity, IModificationAuditableEntity
{
    public string Text { get; set; } = string.Empty;
    public DateTime Written { get; set; }
    public string? Author { get; set; }
    public DateTime? Edited { get; set; }
    public string? Editor { get; set; }

    DateTime ICreationAuditableEntity.CreatedAt { get => Written; set => Written = value; }
    string? ICreationAuditableEntity.CreatedBy { get => Author; set => Author = value; }
    DateTime? IModificationAuditableEntity.UpdatedAt { get => Edited; set => Edited = value; }
    string? IModificationAuditableEntity.UpdatedBy { get => Editor; set => Editor = value; }
}

/// <summary>[AuditIgnore] on a virtual base property that the derived type overrides.</summary>
public abstract class SecretBase
{
    public int Id { get; set; }
    [FS.EntityFramework.Library.Attributes.AuditIgnore]
    public virtual string? Token { get; set; }
}

public class SecretDerived : SecretBase
{
    public override string? Token { get; set; }
    public string Name { get; set; } = string.Empty;
}

/// <summary>Owned collection (OwnsMany) and an ignored owned reference, for change history.</summary>
public class Route
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<RouteStop> Stops { get; set; } = [];
    [FS.EntityFramework.Library.Attributes.AuditIgnore]
    public RouteSecret? Secret { get; set; }
    [FS.EntityFramework.Library.Attributes.AuditIgnore]
    public Address Hq { get; set; } = new(string.Empty, string.Empty);
}

public class RouteStop
{
    public int No { get; set; }
    public string City { get; set; } = string.Empty;
    public int Minutes { get; set; }
}

public class RouteSecret
{
    public string Code { get; set; } = string.Empty;
}

/// <summary>Owned collection whose key is its own Id; the ownership foreign key (TripId) is a separate shadow property.</summary>
public class Trip
{
    public int Id { get; set; }
    public List<TripLeg> Legs { get; set; } = [];
}

public class TripLeg
{
    public int Id { get; set; }
    public string From { get; set; } = string.Empty;
}

/// <summary>
/// Domain validation: invariants (name required, balance not negative), soft-deletable, an owned limit with its own
/// invariant, and a derived type (TPH) for validators registered for the base class.
/// </summary>
public class LedgerAccount : BaseEntity<int>, ISoftDelete, IValidatableEntity
{
    public string Name { get; set; } = string.Empty;
    public int Balance { get; set; }
    public AccountLimit Limit { get; set; } = new();

    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }

    public IEnumerable<IBusinessRule> GetInvariants() =>
    [
        new TestRule(Name.Length == 0, "account.name", "The name is required."),
        new TestRule(Balance < 0, "account.balance", "The balance cannot be negative.")
    ];
}

public class SavingsLedgerAccount : LedgerAccount
{
    public int Rate { get; set; }
}

/// <summary>Owned by <see cref="LedgerAccount"/>; validated on its own entry.</summary>
public class AccountLimit : IValidatableEntity
{
    public int Max { get; set; } = 100;

    public IEnumerable<IBusinessRule> GetInvariants() => [new TestRule(Max < 0, "limit.max", "The limit cannot be negative.")];
}

public sealed class TestRule(bool broken, string errorCode, string message) : IBusinessRule
{
    public bool IsBroken() => broken;
    public string Message => message;
    public string ErrorCode => errorCode;
}

/// <summary>Self-referencing non-root entity: a cycle of foreign keys without an aggregate root.</summary>
public class LoopNode : BaseEntity<int>
{
    public string Name { get; set; } = string.Empty;
    public int? NextId { get; set; }
    public LoopNode? Next { get; set; }
    public List<LoopNode> Previous { get; set; } = [];
}
