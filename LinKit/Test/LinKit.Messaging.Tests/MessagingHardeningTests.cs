using LinKit.Messaging.Kafka;
using LinKit.Messaging.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Kafka offset-commit and broker-options coverage for the reliability pass.
/// </summary>
public sealed class MessagingHardeningTests
{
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
