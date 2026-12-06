using CommerceSample.Modules.Orders.Contracts;
using CommerceSample.Modules.Orders.Domain;

namespace CommerceSample.Modules.Orders;

/// <summary><see cref="IOrderAssistantLookup"/> over the tenant-aware order repositories.</summary>
internal sealed class OrderAssistantLookup(
    OrderTypedRepository orders,
    OrderProjectionTypedRepository projections
) : IOrderAssistantLookup
{
    public async Task<OrderSummary?> FindAsync(
        Guid orderId,
        CancellationToken cancellationToken = default
    )
    {
        Order? order = await orders.FindAsync(orderId, cancellationToken);
        if (order is null)
            return null;

        OrderProjection? projection = await projections.FindAsync(orderId, cancellationToken);
        return Map(order, projection);
    }

    public async Task<IReadOnlyList<OrderSummary>> ListRecentAsync(
        string customerEmail,
        int take,
        CancellationToken cancellationToken = default
    )
    {
        List<Order> recent = await orders
            .Query()
            .Where(table => table.CustomerEmail == customerEmail)
            .OrderByDescending(table => table.CreatedAtUtc)
            .Take(Math.Clamp(take, 1, 20))
            .ToListAsync(cancellationToken);

        if (recent.Count == 0)
            return [];

        // Two queries total instead of one projection lookup per order. IN is chunked by the provider's parameter
        // limit inside the query builder, so a page of 20 orders stays one round trip per table.
        Guid[] orderIds = recent.Select(order => order.Id).ToArray();
        List<OrderProjection> projectionRows = await projections
            .Query()
            .Where(projection => projection.OrderId.In(orderIds))
            .ToListAsync(cancellationToken);
        Dictionary<Guid, OrderProjection> projectionsById = projectionRows.ToDictionary(
            projection => projection.OrderId
        );

        var summaries = new OrderSummary[recent.Count];
        for (int index = 0; index < recent.Count; index++)
        {
            Order order = recent[index];
            projectionsById.TryGetValue(order.Id, out OrderProjection? projection);
            summaries[index] = Map(order, projection);
        }
        return summaries;
    }

    private static OrderSummary Map(Order order, OrderProjection? projection) =>
        new(
            order.Id,
            order.CustomerEmail,
            order.TotalAmount,
            order.Status,
            projection?.Status,
            order.Lines.Select(line => new OrderLineSummary(
                    line.ProductId,
                    line.Name,
                    line.Quantity,
                    line.UnitPrice
                ))
                .ToArray(),
            order.CreatedAtUtc
        );
}
