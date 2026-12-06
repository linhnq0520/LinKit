using LinKit.Messaging.RabbitMQ;
using RabbitMQ.Client;

namespace CommerceSample.Infrastructure;

/// <summary>
/// Provisioned topology for the sample. The generated consumer declares its queue but not the exchange binding, and
/// the outbox publishes to the exchange/routing key declared by <c>[Message]</c>; without this initializer an event
/// would be published to an exchange with no queue bound to it.
/// </summary>
public sealed class RabbitMqTopologyInitializer(
    RabbitMqConnectionFactory factory,
    ILogger<RabbitMqTopologyInitializer> logger
) : IHostedService
{
    public const string Exchange = "commerce.events";
    public const string ProjectionQueue = "commerce-order-projection";
    public const string DeadLetterQueue = "commerce-order-dlq";
    public const string OrderPlacedRoutingKey = "order.placed";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        IConnection connection = factory.GetConnection();
        using IModel channel = connection.CreateModel();

        channel.ExchangeDeclare(Exchange, ExchangeType.Topic, durable: true, autoDelete: false);
        channel.QueueDeclare(ProjectionQueue, durable: true, exclusive: false, autoDelete: false);
        channel.QueueBind(ProjectionQueue, Exchange, OrderPlacedRoutingKey);
        channel.QueueDeclare(DeadLetterQueue, durable: true, exclusive: false, autoDelete: false);

        logger.LogInformation(
            "RabbitMQ topology ready: exchange {Exchange}, queue {Queue} bound with {RoutingKey}.",
            Exchange,
            ProjectionQueue,
            OrderPlacedRoutingKey
        );

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
