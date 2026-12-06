using CommerceSample.Modules.Orders.Domain;
using LinKit.Core.Cqrs;
using LinKit.Core.Endpoints;
using LinKit.Core.Results;

namespace CommerceSample.Modules.Orders.Features;

/// <summary>Read model returned by the order endpoints.</summary>
public sealed record OrderDto(
    Guid Id,
    string CustomerEmail,
    decimal TotalAmount,
    string Status,
    string? ProjectionStatus,
    IReadOnlyList<OrderLine> Lines,
    DateTime CreatedAtUtc
);

/// <summary>Reads an order and the projection status produced by the RabbitMQ consumer.</summary>
[HttpGet("{id:guid}", Summary = "Get an order")]
public sealed record GetOrderQuery(Guid Id) : IQuery<Result<OrderDto>>;

public sealed class GetOrderHandler(
    OrderTypedRepository orders,
    OrderProjectionTypedRepository projections
) : IQueryHandler<GetOrderQuery, Result<OrderDto>>
{
    public async Task<Result<OrderDto>> HandleAsync(
        GetOrderQuery request,
        CancellationToken cancellationToken = default
    )
    {
        Order? order = await orders.FindAsync(request.Id, cancellationToken);
        if (order is null)
            return Result<OrderDto>.NotFound($"Order {request.Id} was not found.");

        OrderProjection? projection = await projections.FindAsync(request.Id, cancellationToken);

        return new OrderDto(
            order.Id,
            order.CustomerEmail,
            order.TotalAmount,
            order.Status,
            projection?.Status,
            order.Lines,
            order.CreatedAtUtc
        );
    }
}
