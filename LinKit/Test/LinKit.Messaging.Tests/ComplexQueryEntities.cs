using LinKit.Data;

namespace LinKit.Messaging.Tests;

// Entities for the real-database multi-join test. Names are prefixed so the test can create/drop them without
// touching application tables.

/// <summary>Customer dimension for the reporting query.</summary>
[Table("query_report_customers")]
[MultiTenant]
public sealed class ReportCustomer
{
    /// <summary>Primary key.</summary>
    [PrimaryKey]
    public Guid Id { get; set; }

    /// <summary>Display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Sales region used for grouping.</summary>
    public string Region { get; set; } = string.Empty;

    /// <summary>Owning tenant.</summary>
    public string TenantId { get; set; } = string.Empty;
}

/// <summary>Product dimension for the reporting query.</summary>
[Table("query_report_products")]
public sealed class ReportProduct
{
    /// <summary>Primary key.</summary>
    [PrimaryKey]
    public Guid Id { get; set; }

    /// <summary>Display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Product category used for grouping and filtering.</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>Unit price.</summary>
    public decimal Price { get; set; }
}

/// <summary>Order fact table for the reporting query.</summary>
[Table("query_report_orders")]
[MultiTenant]
public sealed class ReportOrder
{
    /// <summary>Primary key.</summary>
    [PrimaryKey]
    public Guid Id { get; set; }

    /// <summary>Customer that placed the order.</summary>
    public Guid CustomerId { get; set; }

    /// <summary>Order status.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Creation timestamp.</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Owning tenant.</summary>
    public string TenantId { get; set; } = string.Empty;
}

/// <summary>Order line fact table for the reporting query.</summary>
[Table("query_report_lines")]
[MultiTenant]
public sealed class ReportOrderLine
{
    /// <summary>Primary key.</summary>
    [PrimaryKey]
    public Guid Id { get; set; }

    /// <summary>Order that owns the line.</summary>
    public Guid OrderId { get; set; }

    /// <summary>Purchased product.</summary>
    public Guid ProductId { get; set; }

    /// <summary>Purchased quantity.</summary>
    public int Quantity { get; set; }

    /// <summary>Line total, stored so the translator does not need arithmetic expressions.</summary>
    public decimal Total { get; set; }

    /// <summary>Owning tenant.</summary>
    public string TenantId { get; set; } = string.Empty;
}
