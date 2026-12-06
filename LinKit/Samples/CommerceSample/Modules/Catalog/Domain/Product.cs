using System.Text.Json.Serialization;
using LinKit.Data;

namespace CommerceSample.Modules.Catalog.Domain;

/// <summary>
/// Catalog product. The table is multi-tenant, soft-deletable and versioned: LinKit.Data adds the tenant predicate,
/// excludes soft-deleted rows and applies optimistic concurrency on every write.
/// </summary>
[Table("products", Schema = "public")]
[MultiTenant]
[SoftDelete]
public sealed class Product
{
    [PrimaryKey]
    public Guid Id { get; set; }

    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    public decimal Price { get; set; }

    public int Stock { get; set; }

    [ConcurrencyCheck]
    public int Version { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public DateTime? DeletedAt { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
