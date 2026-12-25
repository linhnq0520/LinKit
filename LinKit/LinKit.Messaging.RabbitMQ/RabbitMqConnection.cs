using System.Text;
using LinKit.Core.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace LinKit.Messaging.RabbitMQ;

/// <summary>
/// Consumes messages from a RabbitMQ queue and forwards them to a handler until the stopping token is signalled.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="global::RabbitMQ.Client.IModel"/> used for consumption is not thread-safe, so every channel operation
/// is serialized through an internal semaphore. The handler is awaited before the message is acknowledged, which keeps
/// delivery effectively at-least-once per message.
/// </para>
/// <para>
/// An existing queue is attached as-is (probed with <c>QueueDeclarePassive</c>) instead of being redeclared, so a queue
/// created elsewhere with different arguments does not fail with <c>PRECONDITION_FAILED</c>. Failed handler calls follow
/// <see cref="RabbitMqRetryPolicy.DecideFailureAction"/>: the message is requeued, republished to its own queue for
/// another attempt, or dead-lettered once <see cref="RabbitMqOptions.MaxRetryAttempts"/> is exhausted.
/// </para>
/// <para>
/// The consumer is supervised: when the channel or the connection shuts down (broker restart, network partition) the
/// wait completes and the channel is recreated with a bounded backoff. Without that supervisor the hosted service keeps
/// running while the queue silently stops being consumed.
/// </para>
/// </remarks>
public sealed class RabbitMqConnection : IBrokerConnection
{
    private readonly RabbitMqConnectionFactory _connectionFactory;
    private readonly ILogger<RabbitMqConnection>? _logger;
    private readonly ushort _prefetchCount;
    private readonly bool _requeueOnFailure;
    private readonly int _maxRetryAttempts;
    private readonly string? _deadLetterExchange;
    private readonly TimeSpan _confirmTimeout;

    /// <summary>Creates the consumer with the delivery settings taken from <see cref="RabbitMqOptions"/>.</summary>
    /// <param name="connectionFactory">Factory that supplies the shared AMQP connection.</param>
    /// <param name="serviceProvider">Provider used to resolve the optional logger.</param>
    /// <param name="options">Prefetch, retry and dead-letter settings; defaults are used when omitted.</param>
    public RabbitMqConnection(
        RabbitMqConnectionFactory connectionFactory,
        IServiceProvider serviceProvider,
        IOptions<RabbitMqOptions>? options = null
    )
    {
        _connectionFactory = connectionFactory;
        _logger = serviceProvider.GetService<ILogger<RabbitMqConnection>>();
        _prefetchCount =
            options?.Value.PrefetchCount > 0 ? options.Value.PrefetchCount : (ushort)50;
        _requeueOnFailure = options?.Value.RequeueOnFailure ?? true;
        _maxRetryAttempts = Math.Max(0, options?.Value.MaxRetryAttempts ?? 3);
        _deadLetterExchange = string.IsNullOrWhiteSpace(options?.Value.DeadLetterExchange)
            ? null
            : options!.Value.DeadLetterExchange;
        _confirmTimeout = options?.Value.PublisherConfirmTimeout ?? TimeSpan.FromSeconds(5);
    }

    private static bool QueueExists(IConnection connection, string queueName)
    {
        try
        {
            using var probe = connection.CreateModel();
            probe.QueueDeclarePassive(queueName);
            return true;
        }
        catch (global::RabbitMQ.Client.Exceptions.OperationInterruptedException)
        {
            return false;
        }
    }

    private static bool ExchangeExists(IConnection connection, string exchangeName)
    {
        try
        {
            using var probe = connection.CreateModel();
            probe.ExchangeDeclarePassive(exchangeName);
            return true;
        }
        catch (global::RabbitMQ.Client.Exceptions.OperationInterruptedException)
        {
            return false;
        }
    }

    private static TimeSpan RetryBackoff(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(Math.Max(attempt, 0), 5))));

    /// <summary>
    /// Starts consuming from <paramref name="queueName"/> only, using the configured prefetch, a durable queue and topic
    /// exchange defaults.
    /// </summary>
    /// <param name="queueName">Queue to consume from; created when it does not exist.</param>
    /// <param name="onMessageReceived">Handler invoked per message with the routing key, body and headers.</param>
    /// <param name="stoppingToken">Token that stops the consumer and closes the channel.</param>
    /// <returns>A task that completes when the consumer has stopped.</returns>
    public Task StartConsumingAsync(
        string queueName,
        Func<
            string,
            ReadOnlyMemory<byte>,
            IReadOnlyDictionary<string, object>,
            Task
        > onMessageReceived,
        CancellationToken stoppingToken
    ) =>
        StartConsumingAsync(
            queueName: queueName,
            exchangeName: null,
            exchangeType: ExchangeType.Topic,
            routingKeys: null,
            onMessageReceived: onMessageReceived,
            stoppingToken: stoppingToken,
            prefetchCount: _prefetchCount,
            durable: true,
            exclusive: false,
            autoDelete: false,
            queueArguments: null
        );

    /// <summary>
    /// Starts consuming from <paramref name="queueName"/>, declaring the exchange and bindings when they are supplied.
    /// </summary>
    /// <param name="queueName">Queue to consume from; an existing queue is attached as-is.</param>
    /// <param name="exchangeName">Exchange to declare and bind; <see langword="null"/> skips exchange setup.</param>
    /// <param name="exchangeType">Exchange type used when the exchange must be declared; defaults to direct.</param>
    /// <param name="routingKeys">Routing keys to bind; when empty the queue name is used as the binding key.</param>
    /// <param name="onMessageReceived">Handler invoked per message with the routing key, body and headers.</param>
    /// <param name="stoppingToken">Token that stops the consumer and closes the channel.</param>
    /// <param name="prefetchCount">Unacknowledged message limit; zero falls back to <see cref="RabbitMqOptions.PrefetchCount"/>.</param>
    /// <param name="durable">Whether a newly declared queue survives a broker restart.</param>
    /// <param name="exclusive">Whether a newly declared queue is restricted to this connection.</param>
    /// <param name="autoDelete">Whether a newly declared queue is deleted when the last consumer detaches.</param>
    /// <param name="queueArguments">Extra queue arguments such as a dead-letter exchange; null values are dropped.</param>
    /// <returns>A task that completes when the consumer has stopped.</returns>
    /// <exception cref="System.OperationCanceledException">Cancelled through <paramref name="stoppingToken"/>; treated as a normal shutdown.</exception>
    /// <exception cref="System.IO.IOException">The broker rejected the exchange, queue or binding declarations.</exception>
    public async Task StartConsumingAsync(
        string queueName,
        string? exchangeName,
        string exchangeType,
        IEnumerable<string>? routingKeys,
        Func<
            string,
            ReadOnlyMemory<byte>,
            IReadOnlyDictionary<string, object>,
            Task
        > onMessageReceived,
        CancellationToken stoppingToken,
        ushort prefetchCount = 10,
        bool durable = true,
        bool exclusive = false,
        bool autoDelete = false,
        IDictionary<string, object?>? queueArguments = null
    )
    {
        ushort effectivePrefetch = prefetchCount > 0 ? prefetchCount : _prefetchCount;
        _logger?.LogInformation(
            "Starting RabbitMQ consumer for queue '{QueueName}' (Exchange='{Exchange}', PrefetchCount={PrefetchCount})...",
            queueName,
            exchangeName ?? "(default)",
            effectivePrefetch
        );

        int failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeOnceAsync(
                        queueName,
                        exchangeName,
                        exchangeType,
                        routingKeys,
                        onMessageReceived,
                        stoppingToken,
                        effectivePrefetch,
                        durable,
                        exclusive,
                        autoDelete,
                        queueArguments
                    )
                    .ConfigureAwait(false);

                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (stoppingToken.IsCancellationRequested)
                    break;

                failures++;
                TimeSpan delay = RetryBackoff(failures);
                _logger?.LogError(
                    ex,
                    "RabbitMQ consumer for queue '{QueueName}' stopped unexpectedly; reconnecting in {Delay}.",
                    queueName,
                    delay
                );

                try
                {
                    await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task ConsumeOnceAsync(
        string queueName,
        string? exchangeName,
        string exchangeType,
        IEnumerable<string>? routingKeys,
        Func<
            string,
            ReadOnlyMemory<byte>,
            IReadOnlyDictionary<string, object>,
            Task
        > onMessageReceived,
        CancellationToken stoppingToken,
        ushort effectivePrefetch,
        bool durable,
        bool exclusive,
        bool autoDelete,
        IDictionary<string, object?>? queueArguments
    )
    {
        var connection = _connectionFactory.GetConnection();
        var channel = connection.CreateModel();
        // IModel is not thread-safe; concurrent Received handlers must serialize every channel operation.
        using var channelLock = new SemaphoreSlim(1, 1);
        string actualQueueName = queueName ?? string.Empty;
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        EventHandler<ShutdownEventArgs> onModelShutdown = (_, args) =>
        {
            _logger?.LogWarning(
                "RabbitMQ consumer channel for queue '{QueueName}' shut down ({ReplyCode}: {ReplyText}).",
                actualQueueName,
                args.ReplyCode,
                args.ReplyText
            );
            shutdown.TrySetResult();
        };
        EventHandler<ShutdownEventArgs> onConnectionShutdown = (_, args) =>
        {
            _logger?.LogWarning(
                "RabbitMQ connection shut down while consuming '{QueueName}' ({ReplyCode}: {ReplyText}).",
                actualQueueName,
                args.ReplyCode,
                args.ReplyText
            );
            shutdown.TrySetResult();
        };

        try
        {
            channel.BasicQos(0, effectivePrefetch, false);
            // Publisher confirms are required for retry/dead-letter publishes: without them an unroutable message is
            // dropped by the broker while the original is acked.
            channel.ConfirmSelect();

            if (!string.IsNullOrWhiteSpace(exchangeName))
            {
                channel.ExchangeDeclare(
                    exchange: exchangeName,
                    type: string.IsNullOrWhiteSpace(exchangeType)
                        ? ExchangeType.Direct
                        : exchangeType,
                    durable: true,
                    autoDelete: false
                );
            }

            if (_deadLetterExchange is not null && !ExchangeExists(connection, _deadLetterExchange))
            {
                channel.ExchangeDeclare(
                    exchange: _deadLetterExchange,
                    type: ExchangeType.Direct,
                    durable: true,
                    autoDelete: false
                );
            }

            IDictionary<string, object>? args = null;
            if (queueArguments != null)
            {
                args = new Dictionary<string, object>();
                foreach (var kv in queueArguments)
                {
                    if (kv.Value != null)
                        args[kv.Key] = kv.Value;
                }
            }

            if (!string.IsNullOrEmpty(queueName) && QueueExists(connection, queueName))
            {
                // Queue already exists (possibly created by another component with different
                // arguments, e.g. auto_delete). Attach to it as-is to avoid PRECONDITION_FAILED.
                actualQueueName = queueName;
            }
            else
            {
                var declareOk = channel.QueueDeclare(
                    queue: queueName ?? string.Empty,
                    durable: durable,
                    exclusive: exclusive,
                    autoDelete: autoDelete,
                    arguments: args
                );
                actualQueueName = declareOk.QueueName;
            }

            if (!string.IsNullOrWhiteSpace(exchangeName))
            {
                bool boundAny = false;
                if (routingKeys != null)
                {
                    foreach (var rk in routingKeys)
                    {
                        if (!string.IsNullOrWhiteSpace(rk))
                        {
                            channel.QueueBind(
                                queue: actualQueueName,
                                exchange: exchangeName,
                                routingKey: rk
                            );
                            boundAny = true;
                        }
                    }
                }

                if (!boundAny && !string.IsNullOrWhiteSpace(actualQueueName))
                {
                    channel.QueueBind(
                        queue: actualQueueName,
                        exchange: exchangeName,
                        routingKey: actualQueueName
                    );
                }
            }

            channel.ModelShutdown += onModelShutdown;
            connection.ConnectionShutdown += onConnectionShutdown;
            if (!channel.IsOpen || !connection.IsOpen)
                shutdown.TrySetResult();

            var consumer = new AsyncEventingBasicConsumer(channel);

            consumer.Received += async (_, ea) =>
            {
                var rawHeaders = ea.BasicProperties?.Headers;
                var headers = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

                if (rawHeaders != null)
                {
                    foreach (var kvp in rawHeaders)
                    {
                        if (kvp.Value is byte[] byteArr)
                        {
                            headers[kvp.Key] = Encoding.UTF8.GetString(byteArr);
                        }
                        else if (kvp.Value != null)
                        {
                            headers[kvp.Key] = kvp.Value;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(ea.BasicProperties?.CorrelationId))
                    headers[MessageHeaderNames.CorrelationId] = ea.BasicProperties.CorrelationId;
                if (!string.IsNullOrEmpty(ea.BasicProperties?.ReplyTo))
                    headers[MessageHeaderNames.ReplyTo] = ea.BasicProperties.ReplyTo;
                if (!string.IsNullOrEmpty(ea.BasicProperties?.MessageId))
                    headers[MessageHeaderNames.MessageId] = ea.BasicProperties.MessageId;

                var effectiveRoutingKey =
                    headers.TryGetValue("x-linkit-original-routing-key", out var origRkObj)
                    && origRkObj is string origRk
                    && !string.IsNullOrEmpty(origRk)
                        ? origRk
                        : ea.RoutingKey;

                try
                {
                    await onMessageReceived(effectiveRoutingKey, ea.Body, headers);

                    await channelLock.WaitAsync();
                    try
                    {
                        if (channel.IsOpen)
                        {
                            channel.BasicAck(ea.DeliveryTag, false);
                        }
                    }
                    finally
                    {
                        channelLock.Release();
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Shutdown, not a message failure: leave the delivery unacked so the broker requeues it on close.
                }
                catch (Exception ex)
                {
                    _logger?.LogError(
                        ex,
                        "Error processing message from queue '{QueueName}' (RoutingKey: '{RoutingKey}').",
                        actualQueueName,
                        effectiveRoutingKey
                    );

                    await HandleFailureAsync(
                            channel,
                            channelLock,
                            ea,
                            headers,
                            effectiveRoutingKey,
                            actualQueueName,
                            stoppingToken
                        )
                        .ConfigureAwait(false);
                }
            };

            var consumerTag = channel.BasicConsume(
                queue: actualQueueName,
                autoAck: false,
                consumer: consumer
            );

            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                try
                {
                    await Task.WhenAny(Task.Delay(Timeout.Infinite, waitCts.Token), shutdown.Task)
                        .ConfigureAwait(false);
                }
                finally
                {
                    waitCts.Cancel();
                }
            }
            finally
            {
                try
                {
                    _logger?.LogInformation(
                        "Stopping RabbitMQ consumer for queue '{QueueName}'...",
                        actualQueueName
                    );
                    await channelLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (channel.IsOpen)
                        {
                            channel.BasicCancel(consumerTag);
                            channel.Close();
                        }
                    }
                    finally
                    {
                        channelLock.Release();
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(
                        ex,
                        "Error while closing consumer channel for queue '{QueueName}'.",
                        actualQueueName
                    );
                }
            }
        }
        finally
        {
            channel.ModelShutdown -= onModelShutdown;
            connection.ConnectionShutdown -= onConnectionShutdown;
            channel.Dispose();
            shutdown.TrySetResult();
        }
    }

    private async Task HandleFailureAsync(
        IModel channel,
        SemaphoreSlim channelLock,
        BasicDeliverEventArgs ea,
        IReadOnlyDictionary<string, object> headers,
        string originalRoutingKey,
        string actualQueueName,
        CancellationToken stoppingToken
    )
    {
        var attemptCount = RabbitMqRetryPolicy.GetAttemptCount(headers);
        var action = RabbitMqRetryPolicy.DecideFailureAction(
            attemptCount,
            _maxRetryAttempts,
            _requeueOnFailure,
            _deadLetterExchange is not null
        );

        if (action is RabbitMqFailureAction.Retry or RabbitMqFailureAction.DeadLetter)
        {
            try
            {
                // Backoff before retry AND before dead-lettering. If the DLX has no bound queue, mandatory publish
                // returns the message and BasicNack(requeue:true) redelivers it; without a delay that becomes a
                // thousands-of-messages-per-second tight loop.
                await Task.Delay(RetryBackoff(attemptCount), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // shutdown: leave unacked for redelivery
            }
        }

        await channelLock.WaitAsync(stoppingToken).ConfigureAwait(false);
        try
        {
            if (!channel.IsOpen)
                return;

            if (action == RabbitMqFailureAction.Drop)
            {
                _logger?.LogWarning(
                    "Message from queue '{QueueName}' (RoutingKey: '{RoutingKey}') failed after {Attempts} attempt(s) and will not be requeued; it is dead-lettered by the broker if the queue has a DLX, otherwise dropped.",
                    actualQueueName,
                    originalRoutingKey,
                    attemptCount + 1
                );
                channel.BasicNack(ea.DeliveryTag, false, false);
                return;
            }

            // When retrying, publish directly to the failing consumer queue via the default exchange ("")
            // so retries do not broadcast duplicate messages to other queues bound to the same exchange.
            var useDirectQueueRetry =
                action == RabbitMqFailureAction.Retry && !string.IsNullOrEmpty(actualQueueName);
            var targetExchange =
                action == RabbitMqFailureAction.DeadLetter
                    ? _deadLetterExchange!
                    : (useDirectQueueRetry ? string.Empty : ea.Exchange);
            var targetRoutingKey = useDirectQueueRetry ? actualQueueName : originalRoutingKey;

            var properties = channel.CreateBasicProperties();
            if (ea.BasicProperties is not null)
            {
                properties.Persistent = ea.BasicProperties.Persistent;
                properties.DeliveryMode = ea.BasicProperties.DeliveryMode;
                properties.CorrelationId = ea.BasicProperties.CorrelationId;
                properties.ReplyTo = ea.BasicProperties.ReplyTo;
                properties.MessageId = ea.BasicProperties.MessageId;
                properties.ContentType = ea.BasicProperties.ContentType;
                properties.ContentEncoding = ea.BasicProperties.ContentEncoding;
                properties.Type = ea.BasicProperties.Type;
                properties.Expiration = ea.BasicProperties.Expiration;
                properties.Priority = ea.BasicProperties.Priority;
                properties.Timestamp = ea.BasicProperties.Timestamp;
            }

            var retryHeaders = ea.BasicProperties?.Headers is null
                ? new Dictionary<string, object>()
                : new Dictionary<string, object>(ea.BasicProperties.Headers);
            retryHeaders[RabbitMqRetryPolicy.AttemptHeader] = attemptCount + 1;
            if (useDirectQueueRetry && !string.IsNullOrEmpty(originalRoutingKey))
            {
                retryHeaders["x-linkit-original-routing-key"] = originalRoutingKey;
            }
            properties.Headers = retryHeaders;

            // Correlate basic.return with this publish: publish id travels as a header so it survives brokers that
            // rewrite MessageId.
            string publishId = Guid.NewGuid().ToString("N");
            retryHeaders[PublishIdHeader] = Encoding.UTF8.GetBytes(publishId);
            int returned = 0;
            EventHandler<BasicReturnEventArgs> onReturn = (_, args) =>
            {
                if (
                    args.BasicProperties?.Headers is { } returnedHeaders
                    && returnedHeaders.TryGetValue(PublishIdHeader, out var id)
                    && id is byte[] bytes
                    && Encoding.UTF8.GetString(bytes) == publishId
                )
                {
                    Volatile.Write(ref returned, 1);
                }
            };
            channel.BasicReturn += onReturn;
            try
            {
                channel.BasicPublish(
                    exchange: targetExchange,
                    routingKey: targetRoutingKey,
                    mandatory: true,
                    basicProperties: properties,
                    body: ea.Body
                );

                if (!channel.WaitForConfirms(_confirmTimeout))
                {
                    throw new IOException("The broker did not confirm the retry/dead-letter publish.");
                }

                if (Volatile.Read(ref returned) != 0)
                {
                    // mandatory + basic.return: no queue is bound to the target. Acking would lose the message.
                    _logger?.LogError(
                        "Message from queue '{QueueName}' (RoutingKey: '{RoutingKey}') could not be routed to '{Target}' (exchange '{Exchange}'); requeueing the original.",
                        actualQueueName,
                        originalRoutingKey,
                        targetRoutingKey,
                        targetExchange
                    );
                    channel.BasicNack(ea.DeliveryTag, false, true);
                    return;
                }

                channel.BasicAck(ea.DeliveryTag, false);

                if (action == RabbitMqFailureAction.DeadLetter)
                {
                    _logger?.LogWarning(
                        "Message from queue '{QueueName}' (RoutingKey: '{RoutingKey}') exhausted {MaxAttempts} retry attempt(s); dead-lettered to exchange '{DeadLetterExchange}'.",
                        actualQueueName,
                        originalRoutingKey,
                        _maxRetryAttempts,
                        _deadLetterExchange
                    );
                }
            }
            catch (Exception publishEx)
            {
                // Keep at-least-once: if the retry/DLX publish fails, requeue the original instead of losing it.
                _logger?.LogError(
                    publishEx,
                    "Failed to {Action} message from queue '{QueueName}' (RoutingKey: '{RoutingKey}'); requeueing the original.",
                    action == RabbitMqFailureAction.DeadLetter ? "dead-letter" : "retry",
                    actualQueueName,
                    originalRoutingKey
                );
                if (channel.IsOpen)
                {
                    channel.BasicNack(ea.DeliveryTag, false, true);
                }
            }
            finally
            {
                channel.BasicReturn -= onReturn;
            }
        }
        finally
        {
            channelLock.Release();
        }
    }

    private const string PublishIdHeader = "x-linkit-publish-id";
}
