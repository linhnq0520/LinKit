using LinKit.Sagas;

namespace CommerceSample.Modules.Fulfillment.Domain;

/// <summary>State persisted by the fulfillment saga (in-memory repository in this sample).</summary>
public sealed class OrderFulfillmentSagaData : SagaData
{
    public Guid OrderId { get; set; }

    public Guid ProductId { get; set; }

    public int Quantity { get; set; }

    public decimal Amount { get; set; }

    public string CustomerEmail { get; set; } = string.Empty;

    public bool StockReserved { get; set; }

    public string? PaymentId { get; set; }

    public string? TrackingId { get; set; }
}

/// <summary>Event shared by every step of the fulfillment saga.</summary>
public sealed record FulfillmentContext(
    Guid OrderId,
    Guid ProductId,
    int Quantity,
    decimal Amount,
    string CustomerEmail
);
