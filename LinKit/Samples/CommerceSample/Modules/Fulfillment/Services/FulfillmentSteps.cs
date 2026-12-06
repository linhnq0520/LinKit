using CommerceSample.Modules.Catalog.Contracts;
using CommerceSample.Modules.Fulfillment.Domain;
using CommerceSample.Modules.Fulfillment.Services;
using LinKit.Core.Abstractions;
using LinKit.Sagas;

namespace CommerceSample.Modules.Fulfillment.Services;

/// <summary>Reserves stock through the Catalog contract and releases it when a later step fails.</summary>
[AddScoped]
public sealed class ReserveStockStep(IProductCatalog catalog)
    : ISagaStep<OrderFulfillmentSagaData, FulfillmentContext>
{
    public string Name => "ReserveStock";

    public async Task ExecuteAsync(
        OrderFulfillmentSagaData data,
        FulfillmentContext @event,
        CancellationToken cancellationToken = default
    )
    {
        StockReservationResult result = await catalog.ReserveAsync(
            @event.ProductId,
            @event.Quantity,
            cancellationToken
        );

        switch (result.Status)
        {
            case StockReservationStatus.ProductNotFound:
                throw new InvalidOperationException($"Product {@event.ProductId} no longer exists.");
            case StockReservationStatus.InsufficientStock:
                throw new InvalidOperationException(
                    $"Insufficient stock for '{result.ProductName}': {result.AvailableStock} left."
                );
        }

        data.ProductId = @event.ProductId;
        data.Quantity = @event.Quantity;
        data.StockReserved = true;
    }

    public async Task CompensateAsync(
        OrderFulfillmentSagaData data,
        FulfillmentContext @event,
        CancellationToken cancellationToken = default
    )
    {
        if (!data.StockReserved)
            return;

        await catalog.ReleaseAsync(@event.ProductId, @event.Quantity, cancellationToken);
        data.StockReserved = false;
    }
}

/// <summary>Charges the customer and refunds when a later step fails.</summary>
[AddScoped]
public sealed class ChargePaymentStep(IPaymentGateway gateway)
    : ISagaStep<OrderFulfillmentSagaData, FulfillmentContext>
{
    public string Name => "ChargePayment";

    public async Task ExecuteAsync(
        OrderFulfillmentSagaData data,
        FulfillmentContext @event,
        CancellationToken cancellationToken = default
    )
    {
        data.PaymentId = await gateway.ChargeAsync(@event.Amount, cancellationToken);
    }

    public Task CompensateAsync(
        OrderFulfillmentSagaData data,
        FulfillmentContext @event,
        CancellationToken cancellationToken = default
    ) =>
        data.PaymentId is null
            ? Task.CompletedTask
            : gateway.RefundAsync(data.PaymentId, @event.Amount, cancellationToken);
}

/// <summary>Arranges shipping and cancels it when a later step fails.</summary>
[AddScoped]
public sealed class ShipOrderStep(IShippingService shipping)
    : ISagaStep<OrderFulfillmentSagaData, FulfillmentContext>
{
    public string Name => "ShipOrder";

    public async Task ExecuteAsync(
        OrderFulfillmentSagaData data,
        FulfillmentContext @event,
        CancellationToken cancellationToken = default
    )
    {
        data.TrackingId = await shipping.ArrangeAsync(@event.OrderId, cancellationToken);
    }

    public Task CompensateAsync(
        OrderFulfillmentSagaData data,
        FulfillmentContext @event,
        CancellationToken cancellationToken = default
    ) =>
        data.TrackingId is null
            ? Task.CompletedTask
            : shipping.CancelAsync(data.TrackingId, cancellationToken);
}
