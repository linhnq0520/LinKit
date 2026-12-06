using LinKit.Data;

namespace LinKit.Messaging.Tests;

/// <summary>Tenant-scoped entity used to verify transactional, code-first migrations.</summary>
[Table("tenant_widgets")]
[MultiTenant]
public sealed class TenantWidget
{
    [PrimaryKey]
    public Guid Id { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [ConcurrencyCheck]
    public int Version { get; set; }

    public string TenantId { get; set; } = string.Empty;
}
