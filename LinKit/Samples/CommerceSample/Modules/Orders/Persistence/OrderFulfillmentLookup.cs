using CommerceSample.Modules.Orders.Contracts;
using CommerceSample.Modules.Orders.Domain;
using LinKit.Data;

namespace CommerceSample.Modules.Orders;

/// <summary><see cref="IOrderFulfillmentLookup"/> over the tenant-aware order repository.</summary>
internal sealed class OrderFulfillmentLookup(OrderTypedRepository orders) : IOrderFulfillmentLookup
{
    public async Task<OrderFulfillmentInfo?> FindAsync(
        Guid orderId,
        CancellationToken cancellationToken = default
    )
    {
        Order? order = await orders.FindAsync(orderId, cancellationToken);
        if (order is null)
            return null;

        OrderLine line = order.Lines[0];
        return new OrderFulfillmentInfo(
            order.Id,
            line.ProductId,
            line.Quantity,
            order.TotalAmount,
            order.CustomerEmail
        );
    }
}
