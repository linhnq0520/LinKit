using LinKit.Messaging.Kafka;
using LinKit.Messaging.RabbitMQ;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Kafka offset-commit and broker-options coverage for the reliability pass.
/// </summary>
public sealed class MessagingHardeningTests
{
    [Fact]
    public void RabbitMqOptionsSetupBindsTlsConcurrencyHeartbeatAndConfirmTimeout()
    {
        IConfigurationSection section = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["RabbitMQ:UseTls"] = "true",
                    ["RabbitMQ:DispatchConcurrency"] = "7",
                    ["RabbitMQ:RequestedHeartbeat"] = "00:00:45",
                    ["RabbitMQ:PublisherConfirmTimeout"] = "00:00:09",
                }
            )
            .Build()
            .GetSection("RabbitMQ");

        var options = new RabbitMqOptions();
        new RabbitMqOptionsSetup(section).Configure(options);

        Assert.True(options.UseTls);
        Assert.Equal((ushort)7, options.DispatchConcurrency);
        Assert.Equal(TimeSpan.FromSeconds(45), options.RequestedHeartbeat);
        Assert.Equal(TimeSpan.FromSeconds(9), options.PublisherConfirmTimeout);
    }

    [Fact]
    public void KafkaOptionsSetupBindsPollSessionAndRetryDelay()
    {
        IConfigurationSection section = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Kafka:MaxPollIntervalMs"] = "120000",
                    ["Kafka:SessionTimeoutMs"] = "15000",
                    ["Kafka:ProcessingRetryDelay"] = "00:00:03",
                }
            )
            .Build()
            .GetSection("Kafka");

        var options = new KafkaOptions();
        new KafkaOptionsSetup(section).Configure(options);

        Assert.Equal(120_000, options.MaxPollIntervalMs);
        Assert.Equal(15_000, options.SessionTimeoutMs);
        Assert.Equal(TimeSpan.FromSeconds(3), options.ProcessingRetryDelay);
    }
    [Fact]
    public async Task Kafka_CommitFailureAfterSuccessfulHandlerDoesNotSeekOrDeadLetter()
    {
        int commits = 0;
        int seeks = 0;
        int deadLetters = 0;

        await KafkaRecordProcessor.ProcessAsync(
            () => Task.CompletedTask,
            () =>
            {
                commits++;
                throw new InvalidOperationException("rebalance in progress");
            },
            () => seeks++,
            "orders",
            "order-1",
            TimeSpan.Zero,
            CancellationToken.None,
            NullLogger.Instance,
            attempt: 1,
            maxAttempts: 3,
            deadLetter: _ =>
            {
                deadLetters++;
                return Task.CompletedTask;
            }
        );

        Assert.Equal(1, commits);
        Assert.Equal(0, seeks);
        Assert.Equal(0, deadLetters);
    }

    [Fact]
    public async Task Kafka_DeadLetterCommitFailureIsReportedButNotTreatedAsHandlerFailure()
    {
        int commits = 0;
        int seeks = 0;
        int deadLetters = 0;

        await KafkaRecordProcessor.ProcessAsync(
            () => Task.FromException(new InvalidOperationException("poison")),
            () =>
            {
                commits++;
                throw new InvalidOperationException("rebalance in progress");
            },
            () => seeks++,
            "orders",
            "order-1",
            TimeSpan.Zero,
            CancellationToken.None,
            NullLogger.Instance,
            attempt: 3,
            maxAttempts: 3,
            deadLetter: _ =>
            {
                deadLetters++;
                return Task.CompletedTask;
            }
        );

        Assert.Equal(1, commits);
        Assert.Equal(0, seeks);
        Assert.Equal(1, deadLetters);
    }

    [Fact]
    public void KafkaOptionsValidateNewConsumerSettings()
    {
        Assert.Contains(
            new KafkaOptions { MaxPollIntervalMs = 0 }.Validate(),
            error => error.Contains("MaxPollIntervalMs")
        );
        Assert.Contains(
            new KafkaOptions { SessionTimeoutMs = 0 }.Validate(),
            error => error.Contains("SessionTimeoutMs")
        );
        Assert.Contains(
            new KafkaOptions { ProcessingRetryDelay = TimeSpan.FromSeconds(-1) }.Validate(),
            error => error.Contains("ProcessingRetryDelay")
        );
    }

    [Fact]
    public void RabbitMqOptionsValidateConcurrencyAndConfirmSettings()
    {
        Assert.Contains(
            new RabbitMqOptions { DispatchConcurrency = 0 }.Validate(),
            error => error.Contains("DispatchConcurrency")
        );
        Assert.Contains(
            new RabbitMqOptions { PublisherConfirmTimeout = TimeSpan.Zero }.Validate(),
            error => error.Contains("PublisherConfirmTimeout")
        );
        Assert.Contains(
            new RabbitMqOptions { RequestedHeartbeat = TimeSpan.FromSeconds(-1) }.Validate(),
            error => error.Contains("RequestedHeartbeat")
        );
    }
}
