namespace CommerceSample.Modules.Orders.Contracts;

/// <summary>One line of an order as exposed to the assistant.</summary>
public sealed record OrderLineSummary(Guid ProductId, string Name, int Quantity, decimal UnitPrice);

/// <summary>Read-only order projection consumed by the assistant and other read models.</summary>
public sealed record OrderSummary(
    Guid Id,
    string CustomerEmail,
    decimal TotalAmount,
    string Status,
    string? ProjectionStatus,
    IReadOnlyList<OrderLineSummary> Lines,
    DateTime CreatedAtUtc
);

/// <summary>
/// Order queries exposed to the assistant module. Keeping this separate from <see cref="IOrderFulfillmentLookup"/>
/// makes the read contract explicit: the assistant can list an order and its projection status, but cannot mutate it.
/// </summary>
public interface IOrderAssistantLookup
{
    /// <summary>Reads one order of the current tenant.</summary>
    Task<OrderSummary?> FindAsync(Guid orderId, CancellationToken cancellationToken = default);

    /// <summary>Lists the most recent orders of one customer email in the current tenant.</summary>
    Task<IReadOnlyList<OrderSummary>> ListRecentAsync(
        string customerEmail,
        int take,
        CancellationToken cancellationToken = default
    );
}
