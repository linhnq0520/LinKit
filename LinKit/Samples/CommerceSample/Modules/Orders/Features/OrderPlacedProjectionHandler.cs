using CommerceSample.Modules.Orders.Contracts;
using CommerceSample.Modules.Orders.Domain;
using LinKit.Core.Cqrs;
using LinKit.Outbox;
using Microsoft.Extensions.Logging;

namespace CommerceSample.Modules.Orders.Features;

/// <summary>
/// RabbitMQ consumer. The inbox claim is the first statement: a redelivered message is acknowledged without touching
/// the projection, which makes the consumer idempotent even though RabbitMQ is at-least-once.
/// </summary>
public sealed class OrderPlacedProjectionHandler(
    IInboxStore inbox,
    OrderProjectionTypedRepository projections,
    ILogger<OrderPlacedProjectionHandler> logger
) : ICommandHandler<OrderPlacedMessage>
{
    public async Task<Unit> HandleAsync(
        OrderPlacedMessage message,
        CancellationToken cancellationToken = default
    )
    {
        bool claimed = await inbox.TryMarkProcessedAsync(
            message.EventId.ToString("N"),
            "order-projection",
            TimeSpan.FromDays(7),
            cancellationToken
        );

        if (!claimed)
        {
            logger.LogInformation(
                "Duplicate OrderPlaced event {EventId} ignored by the projection.",
                message.EventId
            );
            return Unit.Value;
        }

        OrderProjection? projection = await projections.FindAsync(message.OrderId, cancellationToken);
        if (projection is null)
        {
            await projections.InsertAsync(
                new OrderProjection
                {
                    OrderId = message.OrderId,
                    Status = "Confirmed",
                    Amount = message.Amount,
                    UpdatedAtUtc = DateTime.UtcNow,
                },
                cancellationToken
            );
        }
        else
        {
            projection.Status = "Confirmed";
            projection.Amount = message.Amount;
            projection.UpdatedAtUtc = DateTime.UtcNow;
            await projections.UpdateAsync(projection, cancellationToken);
        }

        logger.LogInformation(
            "Projected OrderPlaced {OrderId} amount {Amount} for tenant {TenantId}.",
            message.OrderId,
            message.Amount,
            message.TenantId
        );
        return Unit.Value;
    }
}
