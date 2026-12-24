using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LinKit.Core.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LinKit.Outbox;

/// <summary>
/// Background worker that drains the outbox and publishes each stored message through
/// <see cref="IBrokerProducer"/>. Claiming uses a lease so several instances can run the same loop without
/// double-publishing, and failures are retried with exponential backoff before being dead-lettered.
/// </summary>
/// <remarks>
/// The service creates a new DI scope per poll, which means <see cref="IOutboxStore"/> and
/// <see cref="IBrokerProducer"/> may be scoped. The ambient tenant captured at save time is restored for the duration
/// of each dispatch, so interceptors observe the original tenant instead of the publisher's.
/// </remarks>
public class OutboxPublisherService : BackgroundService
{
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<OutboxPublisherService> _logger;
    private readonly OutboxOptions _options;
    private readonly TimeProvider _time;
    private DateTime _lastPurgeUtc = DateTime.MinValue;

    /// <summary>Creates the publisher loop from the registered options.</summary>
    /// <param name="serviceProvider">Root provider used to create one scope per poll.</param>
    /// <param name="logger">Logger for dispatch, retry and dead-letter events.</param>
    /// <param name="options">Polling, batching and retry settings.</param>
    /// <param name="timeProvider">Clock used for backoff scheduling; defaults to the system clock.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> has no value.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The supplied options fail <see cref="OutboxOptions.Validate"/>.</exception>
    public OutboxPublisherService(
        IServiceProvider serviceProvider,
        ILogger<OutboxPublisherService> logger,
        IOptions<OutboxOptions> options,
        TimeProvider? timeProvider = null
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        _serviceProvider = serviceProvider;
        _logger = logger;
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _time = timeProvider ?? serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
    }

    /// <summary>
    /// Creates the publisher loop from a concrete options instance. Kept for direct construction (tests, tools) and
    /// for code that has not moved to <see cref="IOptions{T}"/> yet; the DI container resolves the
    /// <see cref="IOptions{T}"/> overload.
    /// </summary>
    /// <param name="serviceProvider">Root provider used to create one scope per poll.</param>
    /// <param name="logger">Logger for dispatch, retry and dead-letter events.</param>
    /// <param name="options">Polling, batching and retry settings.</param>
    /// <param name="timeProvider">Clock used for backoff scheduling; defaults to the system clock.</param>
    public OutboxPublisherService(
        IServiceProvider serviceProvider,
        ILogger<OutboxPublisherService> logger,
        OutboxOptions options,
        TimeProvider? timeProvider = null
    )
        : this(
            serviceProvider,
            logger,
            Microsoft.Extensions.Options.Options.Create(
                options ?? throw new ArgumentNullException(nameof(options))
            ),
            timeProvider
        ) { }

    private static string SanitizeTopic(string messageType)
    {
        var start = messageType.LastIndexOf('.') + 1;
        // Kafka limits topics to 249 characters and RabbitMQ to 255 bytes; leave room for a suffix.
        int length = messageType.Length - start;
        if (length > 200)
            length = 200;

        return string.Create(
            length,
            (messageType, start, length),
            static (span, state) =>
            {
                for (var i = 0; i < span.Length; i++)
                {
                    var c = state.messageType[state.start + i];
                    span[i] = c
                        is (>= 'a' and <= 'z')
                            or (>= 'A' and <= 'Z')
                            or (>= '0' and <= '9')
                            or '_'
                            or '-'
                            or '.'
                        ? c
                        : '_';
                }
            }
        );
    }

    /// <summary>
    /// Runs the claim-publish loop until the host stops. Each iteration claims at most
    /// <see cref="OutboxOptions.BatchSize"/> messages, publishes them in FIFO order and updates their state; a full
    /// batch is drained back-to-back without waiting.
    /// </summary>
    /// <param name="stoppingToken">Signalled when the host is shutting down; in-flight messages are left leased so
    /// another instance (or the lease timeout) can resume them.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OutboxPublisherService started");

        while (!stoppingToken.IsCancellationRequested)
        {
            var drainedFullBatch = false;
            var batchFailed = false;

            try
            {
                await using var scope = _serviceProvider.CreateAsyncScope();
                var outboxStore = scope.ServiceProvider.GetService<IOutboxStore>();
                var producer = scope.ServiceProvider.GetService<IBrokerProducer>();

                if (outboxStore == null || producer == null)
                {
                    // Nothing can ever be published in this configuration; say so once per poll instead of silently
                    // spinning, and slow the loop down.
                    _logger.LogWarning(
                        "Outbox publisher is registered but {Missing} is not. Register a store and a broker producer.",
                        outboxStore == null ? nameof(IOutboxStore) : nameof(IBrokerProducer)
                    );
                    await Task.Delay(_options.PollInterval, _time, stoppingToken);
                    continue;
                }

                var pendingMessages = await outboxStore
                    .ClaimPendingAsync(_options.BatchSize, _options.LeaseDuration, stoppingToken)
                    .ConfigureAwait(false);

                drainedFullBatch = pendingMessages.Count >= _options.BatchSize;

                foreach (var msg in pendingMessages)
                {
                    if (stoppingToken.IsCancellationRequested)
                        break;

                    try
                    {
                        string messageId = msg.Id.ToString("N");
                        var headers = new MessageHeaders(msg.Headers);
                        headers.MessageType = msg.MessageType;
                        headers.TryAdd(MessageHeaderNames.PartitionKey, messageId);
                        headers.TryAdd(MessageHeaderNames.MessageId, messageId);

                        string topic = headers.DestinationTopic ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(topic))
                        {
                            topic = SanitizeTopic(msg.MessageType);
                        }

                        // A [Message] attribute (or an explicit header) can pin the routing key independently of the topic.
                        var routingKey = headers.RoutingKey
                            is { Length: > 0 } explicitRoutingKey
                            ? explicitRoutingKey
                            : topic;

                        // Restore the ambient state captured at save time (tenant id, and any other registered
                        // interceptor) so nothing published for one tenant runs as another.
                        using var messageScope = MessageConsumeInterceptors.Enter(
                            scope.ServiceProvider,
                            headers
                        );
                        // Hand the stored JSON to the broker as bytes: parsing it into a JsonDocument only for the
                        // producer to serialize it again doubled the CPU and allocations of every dispatch.
                        await producer
                            .ProduceAsync(
                                topic,
                                routingKey,
                                Encoding.UTF8.GetBytes(msg.Payload),
                                headers,
                                stoppingToken
                            )
                            .ConfigureAwait(false);

                        await outboxStore
                            .MarkProcessedAsync(msg.Id, msg.LockOwner, stoppingToken)
                            .ConfigureAwait(false);

                        _logger.LogDebug(
                            "Dispatched outbox message {MessageId} ({MessageType})",
                            msg.Id,
                            msg.MessageType
                        );
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        // Leave the message leased; the lease expiry lets another instance resume it.
                        break;
                    }
                    catch (OutboxLeaseLostException ex)
                    {
                        // Another instance reclaimed the message; its owner decides the outcome. Never overwrite it.
                        _logger.LogDebug(
                            ex,
                            "Dropped the outcome of outbox message {MessageId}: the lease was lost.",
                            msg.Id
                        );
                    }
                    catch (Exception ex)
                    {
                        batchFailed = true;
                        var attempt = msg.RetryCount + 1;
                        if (attempt >= _options.MaxRetries)
                            _logger.LogCritical(
                                ex,
                                "Outbox message {MessageId} dead-lettered after {Attempts} attempts",
                                msg.Id,
                                attempt
                            );
                        else
                            _logger.LogError(
                                ex,
                                "Failed to dispatch outbox message {MessageId} (attempt {Attempt})",
                                msg.Id,
                                attempt
                            );

                        var next =
                            _time.GetUtcNow().UtcDateTime + _options.GetRetryDelayWithJitter(attempt);

                        // History/state must be written even during shutdown, otherwise the lease expires and the
                        // message is redelivered with no record of the failure.
                        try
                        {
                            await outboxStore
                                .MarkFailedAsync(
                                    msg.Id,
                                    ex.Message,
                                    next,
                                    msg.LockOwner,
                                    CancellationToken.None
                                )
                                .ConfigureAwait(false);
                        }
                        catch (OutboxLeaseLostException leaseLost)
                        {
                            _logger.LogDebug(
                                leaseLost,
                                "Dropped the failure of outbox message {MessageId}: the lease was lost.",
                                msg.Id
                            );
                        }

                        if (_options.StopBatchOnFailure)
                        {
                            // Do not let later messages overtake this one: FIFO order per partition key depends on it.
                            break;
                        }
                    }
                }

                await PurgeIfDueAsync(outboxStore, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing outbox messages");
                batchFailed = true;
            }

            if (drainedFullBatch && !batchFailed)
                continue;

            try
            {
                // A failed batch backs off before the next poll so a poisoned batch cannot spin the CPU.
                TimeSpan delay = batchFailed
                    ? TimeSpan.FromTicks(
                        Math.Min(_options.PollInterval.Ticks * 2, TimeSpan.FromMinutes(1).Ticks)
                    )
                    : _options.PollInterval;

                await Task.Delay(delay, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("OutboxPublisherService stopped");
    }

    private async Task PurgeIfDueAsync(IOutboxStore store, CancellationToken stoppingToken)
    {
        if (_options.ProcessedRetention <= TimeSpan.Zero)
            return;

        var now = _time.GetUtcNow().UtcDateTime;
        if (_lastPurgeUtc != DateTime.MinValue && now - _lastPurgeUtc < PurgeInterval)
            return;

        _lastPurgeUtc = now;
        try
        {
            int removed = await store
                .PurgeProcessedAsync(now - _options.ProcessedRetention, _options.PurgeBatchSize, stoppingToken)
                .ConfigureAwait(false);
            if (removed > 0)
                _logger.LogInformation("Purged {Count} processed outbox messages.", removed);
        }
        catch (Exception ex)
        {
            // Purging is housekeeping: never let it stop delivery.
            _logger.LogWarning(ex, "Failed to purge processed outbox messages.");
        }
    }
}

/// <summary>
/// Registration helpers for the transactional outbox and idempotent inbox.
/// </summary>
public static class OutboxServiceCollectionExtensions
{
    private static void AddCommon(IServiceCollection services, Action<OutboxOptions>? configure)
    {
        // Validate through the options pipeline so a misconfigured deployment fails at host start instead of on the
        // first dispatch, and so IConfiguration binding and reload are supported.
        services
            .AddOptions<OutboxOptions>()
            .Configure(options => configure?.Invoke(options))
            .Validate(
                options =>
                {
                    options.Validate();
                    return true;
                },
                "Invalid outbox configuration."
            )
            .ValidateOnStart();

        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(
            services,
            TimeProvider.System
        );
    }

    /// <summary>
    /// Registers in-memory transactional outbox and idempotent inbox stores.
    /// NOTE: In-memory store is intended for development and testing. Production deployments should register a durable store.
    /// </summary>
    /// <param name="services">Service collection to configure.</param>
    /// <param name="configure">Optional callback that adjusts <see cref="OutboxOptions"/> before validation.</param>
    /// <returns>The same collection, to allow call chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The configured options fail <see cref="OutboxOptions.Validate"/>.</exception>
    public static IServiceCollection AddLinKitOutbox(
        this IServiceCollection services,
        Action<OutboxOptions>? configure = null
    )
    {
        AddCommon(services, configure);
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<
            IOutboxStore
        >(
            services,
            static sp => new InMemoryOutboxStore(
                sp.GetRequiredService<IOptions<OutboxOptions>>().Value,
                sp.GetService<TimeProvider>()
            )
        );
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<
            IInboxStore,
            InMemoryInboxStore
        >(services);
        services.AddHostedService<OutboxPublisherService>();
        return services;
    }

    /// <summary>
    /// Registers custom durable outbox and inbox stores.
    /// </summary>
    /// <typeparam name="TOutboxStore">Store implementation resolving to a durable backend.</typeparam>
    /// <typeparam name="TInboxStore">Inbox ledger implementation resolving to a durable backend.</typeparam>
    /// <param name="services">Service collection to configure.</param>
    /// <param name="configure">Optional callback that adjusts <see cref="OutboxOptions"/> before validation.</param>
    /// <returns>The same collection, to allow call chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The configured options fail <see cref="OutboxOptions.Validate"/>.</exception>
    public static IServiceCollection AddLinKitOutbox<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
            TOutboxStore,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TInboxStore
    >(this IServiceCollection services, Action<OutboxOptions>? configure = null)
        where TOutboxStore : class, IOutboxStore
        where TInboxStore : class, IInboxStore
    {
        AddCommon(services, configure);
        services.AddScoped<IOutboxStore, TOutboxStore>();
        services.AddScoped<IInboxStore, TInboxStore>();
        services.AddHostedService<OutboxPublisherService>();
        return services;
    }
}
