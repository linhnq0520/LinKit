using CommerceSample.Modules.Fulfillment.Domain;
using CommerceSample.Modules.Fulfillment.Services;
using CommerceSample.Modules.Orders.Contracts;
using LinKit.Core.Cqrs;
using LinKit.Core.Endpoints;
using LinKit.Core.Results;
using LinKit.Sagas;

namespace CommerceSample.Modules.Fulfillment.Features;

/// <summary>Runs the fulfillment saga for a placed order.</summary>
[HttpPost("{id:guid}/fulfill", Summary = "Fulfill an order through a saga", AsParameters = true)]
public sealed record FulfillOrderCommand(Guid Id) : ICommand<Result<string>>;

public sealed class FulfillOrderHandler(
    IOrderFulfillmentLookup orders,
    SagaCoordinator<OrderFulfillmentSagaData> saga,
    ReserveStockStep reserve,
    ChargePaymentStep charge,
    ShipOrderStep ship
) : ICommandHandler<FulfillOrderCommand, Result<string>>
{
    public async Task<Result<string>> HandleAsync(
        FulfillOrderCommand request,
        CancellationToken cancellationToken = default
    )
    {
        OrderFulfillmentInfo? order = await orders.FindAsync(request.Id, cancellationToken);
        if (order is null)
            return Result<string>.NotFound($"Order {request.Id} was not found.");

        var context = new FulfillmentContext(
            order.OrderId,
            order.ProductId,
            order.Quantity,
            order.Amount,
            order.CustomerEmail
        );

        try
        {
            OrderFulfillmentSagaData state = await saga
                .Begin(order.OrderId)
                .Step(reserve, context, "StockReserved")
                .Step(charge, context, "PaymentCharged")
                .Step(ship, context, "Shipped")
                .ExecuteAsync(cancellationToken);

            return state.CurrentState;
        }
        catch (InvalidOperationException ex)
        {
            // The coordinator has already compensated every completed step.
            return Result<string>.Failure(ex.Message, "SagaFailed");
        }
    }
}
