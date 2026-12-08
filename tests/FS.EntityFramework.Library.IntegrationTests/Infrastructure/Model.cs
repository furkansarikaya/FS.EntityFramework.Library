using FS.EntityFramework.Library.Common;

namespace FS.EntityFramework.Library.IntegrationTests.Infrastructure;

// The integration model. It is smaller than the main suite's model and built for what a real provider translates:
// navigation paths two levels deep, every filterable value type (decimal, Guid, enum, DateTime, DateTimeOffset),
// named query filters, Guid v7 / Ulid keys and an optimistic concurrency token.
// Keys of seeded rows are assigned by the tests (ValueGeneratedNever), so assertions never depend on identity values.

public enum ItemStatus
{
    Draft,
    Active,
    Discontinued
}

public class Department : BaseEntity<int>
{
    public string Name { get; set; } = string.Empty;
}

public class Category : BaseEntity<int>
{
    public string Name { get; set; } = string.Empty;
    public int? DepartmentId { get; set; }
    public Department? Department { get; set; }
    public List<Item> Items { get; set; } = [];
}

/// <summary>int key, auditable, soft-deletable, tenant-filtered; one property of every filterable value type.</summary>
public class Item : BaseAuditableEntity<int>, ISoftDelete
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int Stock { get; set; }
    public bool IsActive { get; set; }
    public ItemStatus Status { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public DateTimeOffset? ListedAt { get; set; }
    public Guid? ExternalId { get; set; }
    public int Tenant { get; set; } = 1;
    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

/// <summary>
/// Soft-deletable principal with a required plain dependent (<see cref="Sheet"/>, which has a soft-deletable
/// <see cref="SheetComment"/>) and an optional dependent (<see cref="Bookmark"/>): soft delete versus cascades.
/// </summary>
public class Binder : BaseEntity<int>, ISoftDelete
{
    public string Name { get; set; } = string.Empty;
    public List<Sheet> Sheets { get; set; } = [];
    public List<Bookmark> Bookmarks { get; set; } = [];
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class Sheet : BaseEntity<int>
{
    public int BinderId { get; set; }
    public string Title { get; set; } = string.Empty;
    public List<SheetComment> Comments { get; set; } = [];
}

public class SheetComment : BaseEntity<int>, ISoftDelete
{
    public int SheetId { get; set; }
    public string Text { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}

public class Bookmark : BaseEntity<int>
{
    public int? BinderId { get; set; }
    public string Label { get; set; } = string.Empty;
}

/// <summary>
/// A <see cref="DateTime"/> column mapped as PostgreSQL <c>timestamp without time zone</c> (legacy schemas), which
/// rejects <c>Kind = Utc</c> parameters (SQL Server: <c>datetime2</c>).
/// </summary>
public class Shift : BaseEntity<int>
{
    public DateTime StartsAt { get; set; }
}

/// <summary>Guid aggregate root; its <see cref="AggregateRoot{TKey}.Version"/> is mapped as a concurrency token.</summary>
public class Order : AggregateRoot
{
    public Order()
    {
    }

    public Order(Guid id) : base(id)
    {
    }

    public string Number { get; set; } = string.Empty;
    public List<OrderLine> Lines { get; set; } = [];
    public List<OrderNote> Notes { get; set; } = [];

    public void Place() => RaiseDomainEvent(new OrderPlaced(Id, Number));

    /// <summary>Raises an integration event (outbox scenarios).</summary>
    public void Ship(int sequence) => RaiseDomainEvent(new OrderShipped(Id, Number, sequence));

    public void AddLine(int itemId, int quantity)
    {
        Lines.Add(new OrderLine { ItemId = itemId, Quantity = quantity });
        RaiseDomainEvent(new OrderLineAdded(Id, itemId, quantity));
    }
}

public class OrderLine : BaseEntity<int>
{
    public Guid OrderId { get; set; }
    public int ItemId { get; set; }
    public Item? Item { get; set; }
    public int Quantity { get; set; }
}

public class OrderNote : BaseEntity<int>
{
    public Guid OrderId { get; set; }
    public string Text { get; set; } = string.Empty;
}

/// <summary>Guid key configured with ConfigureAsGuidV7: the library fills it at save from the injected clock.</summary>
public class Parcel : BaseEntity<Guid>
{
    public string Label { get; set; } = string.Empty;
}

/// <summary>Ulid key mapped by ConfigureUlidEntities (26-character string column).</summary>
public class Gadget : BaseEntity<Ulid>
{
    public string Name { get; set; } = string.Empty;
}

/// <summary>Not soft-deletable: bulk delete removes its rows.</summary>
public class LogEntry : BaseEntity<int>
{
    public string Level { get; set; } = string.Empty;
}

/// <summary>
/// Optimistic concurrency through the provider's native row version: SQL Server <c>rowversion</c>, PostgreSQL
/// <c>xmin</c>. The token is a shadow property (<see cref="IntegrationDbContext.RowVersion"/>), configured per provider.
/// </summary>
public class Ticket : BaseEntity<int>
{
    public string Title { get; set; } = string.Empty;
}

// ===== Domain events =====

public sealed class OrderPlaced(Guid orderId, string number) : DomainEvent
{
    public Guid OrderId { get; } = orderId;
    public string Number { get; } = number;
}

/// <summary>Integration event: written to the outbox with <c>WithOutbox()</c>.</summary>
public sealed class OrderShipped(Guid orderId, string number, int sequence) : DomainEvent, FS.EntityFramework.Library.Outbox.IIntegrationEvent
{
    public Guid OrderId { get; } = orderId;
    public string Number { get; } = number;
    public int Sequence { get; } = sequence;
}

public sealed class OrderLineAdded(Guid orderId, int itemId, int quantity) : DomainEvent
{
    public Guid OrderId { get; } = orderId;
    public int ItemId { get; } = itemId;
    public int Quantity { get; } = quantity;
}

/// <summary>Library tenant entity (<c>WithMultiTenancy()</c>, named filter "FS.Tenant"), soft-deletable.</summary>
public class Account : BaseEntity<int>, ITenantEntity, ISoftDelete
{
    public string Name { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedBy { get; set; }
}
