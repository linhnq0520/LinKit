using System.Text.Json.Serialization;
using CommerceSample.BuildingBlocks.Json;
using LinKit.Data;

namespace CommerceSample.Modules.Orders.Domain;

/// <summary>One line of an order. Stored as a JSON column so the aggregate is written in one statement.</summary>
public sealed record OrderLine(Guid ProductId, string Name, int Quantity, decimal UnitPrice)
{
    public decimal Total => Quantity * UnitPrice;
}

/// <summary>Order aggregate written together with its outbox message in one transaction.</summary>
[Table("orders", Schema = "public")]
[MultiTenant]
public sealed class Order
{
    [PrimaryKey]
    public Guid Id { get; set; }

    [MaxLength(320)]
    public string CustomerEmail { get; set; } = string.Empty;

    public decimal TotalAmount { get; set; }

    [MaxLength(40)]
    public string Status { get; set; } = "Placed";

    [JsonColumn(typeof(CommerceJsonContext))]
    public List<OrderLine> Lines { get; set; } = [];

    [ConcurrencyCheck]
    public int Version { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Read model maintained by the RabbitMQ consumer. It demonstrates the inbox pattern: the same integration event
/// delivered twice must not update the projection twice.
/// </summary>
[Table("order_projections", Schema = "public")]
[MultiTenant]
public sealed class OrderProjection
{
    [PrimaryKey]
    public Guid OrderId { get; set; }

    [MaxLength(40)]
    public string Status { get; set; } = "Pending";

    public decimal Amount { get; set; }

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public string TenantId { get; set; } = string.Empty;
}
