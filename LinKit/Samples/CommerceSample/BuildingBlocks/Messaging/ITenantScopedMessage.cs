namespace CommerceSample.BuildingBlocks.Messaging;

/// <summary>
/// Marks an integration event that carries the tenant it belongs to. A pipeline behavior opens the tenant scope
/// before the consumer handler runs, so a background consumer writes tenant-scoped rows exactly like an HTTP request.
/// </summary>
public interface ITenantScopedMessage
{
    /// <summary>Tenant that owns the message.</summary>
    string TenantId { get; }
}
