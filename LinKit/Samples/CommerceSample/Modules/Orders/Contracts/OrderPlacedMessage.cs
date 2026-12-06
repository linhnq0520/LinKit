using CommerceSample.BuildingBlocks.Messaging;
using LinKit.Core.Cqrs;
using LinKit.Core.Messaging;

namespace CommerceSample.Modules.Orders.Contracts;

/// <summary>
/// Integration event published after an order is committed. It is both a broker contract (the
/// <see cref="MessageAttribute"/> metadata drives the outbox topic/routing key) and a CQRS command handled by the
/// in-process projection consumer.
/// </summary>
[Message(
    "commerce.events",
    RoutingKey = "order.placed",
    QueueName = "commerce-order-projection",
    MaxRetries = 3,
    RetryIntervalMs = 500,
    DeadLetterQueue = "commerce-order-dlq"
)]
public sealed record OrderPlacedMessage(
    Guid EventId,
    Guid OrderId,
    Guid ProductId,
    int Quantity,
    decimal Amount,
    string CustomerEmail,
    string TenantId
) : ICommand, ITenantScopedMessage;
