namespace CommerceSample.Modules.Orders.Contracts;

/// <summary>
/// The slice of an order the fulfillment module needs. Fulfillment depends on this contract, never on the
/// <c>Order</c> aggregate or its repository.
/// </summary>
public sealed record OrderFulfillmentInfo(
    Guid OrderId,
    Guid ProductId,
    int Quantity,
    decimal Amount,
    string CustomerEmail
);

/// <summary>Orders boundary consumed by the fulfillment module.</summary>
public interface IOrderFulfillmentLookup
{
    /// <summary>Reads the fulfillment data of an order in the current tenant, or <see langword="null"/>.</summary>
    Task<OrderFulfillmentInfo?> FindAsync(Guid orderId, CancellationToken cancellationToken = default);
}
