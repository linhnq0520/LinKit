using LinKit.Data;

namespace CommerceSample.Modules.Catalog.Contracts;

/// <summary>
/// Read-only view of a product that other modules may consume. It deliberately carries no persistence or JSON
/// concerns, so the Catalog module can change its entity without breaking its consumers.
/// </summary>
public sealed record ProductSnapshot(Guid Id, string Name, decimal Price, int Stock);

/// <summary>Outcome of a stock reservation performed by another module.</summary>
public enum StockReservationStatus
{
    /// <summary>The requested quantity is reserved; stock was decremented.</summary>
    Reserved,

    /// <summary>The product does not exist in the current tenant.</summary>
    ProductNotFound,

    /// <summary>The product exists but does not have enough stock.</summary>
    InsufficientStock,
}

/// <summary>Result of <see cref="IProductCatalog.ReserveAsync"/>.</summary>
public sealed record StockReservationResult(
    StockReservationStatus Status,
    string? ProductName = null,
    decimal UnitPrice = 0m,
    int AvailableStock = 0
);

/// <summary>
/// Catalog boundary exposed to other modules. Implementations run on the caller's scoped unit of work, so a
/// reservation joins the caller's transaction: the order and the stock decrement commit or roll back together.
/// </summary>
public interface IProductCatalog
{
    /// <summary>Reads a product snapshot from the current tenant, or <see langword="null"/> when it does not exist.</summary>
    Task<ProductSnapshot?> FindAsync(Guid productId, CancellationToken cancellationToken = default);

    /// <summary>Lists a page of products of the current tenant; used by the assistant for live stock answers.</summary>
    Task<IReadOnlyList<ProductSnapshot>> ListAsync(
        int skip,
        int take,
        CancellationToken cancellationToken = default
    );

    /// <summary>Finds products whose name contains <paramref name="term"/>, case-insensitively.</summary>
    Task<IReadOnlyList<ProductSnapshot>> SearchAsync(
        string term,
        int take,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reserves <paramref name="quantity"/> units. The caller must own a transaction when the reservation has to be
    /// atomic with its own writes; a concurrency conflict is surfaced as <see cref="DataConcurrencyException"/> so the
    /// whole transaction can be retried.
    /// </summary>
    Task<StockReservationResult> ReserveAsync(
        Guid productId,
        int quantity,
        CancellationToken cancellationToken = default
    );

    /// <summary>Releases a previously reserved quantity; used by saga compensation.</summary>
    Task ReleaseAsync(Guid productId, int quantity, CancellationToken cancellationToken = default);
}
