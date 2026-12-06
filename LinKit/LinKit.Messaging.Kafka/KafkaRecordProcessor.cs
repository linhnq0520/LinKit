using Microsoft.Extensions.Logging;

namespace LinKit.Messaging.Kafka;

internal static class KafkaRecordProcessor
{
    internal static async Task ProcessAsync(
        Func<Task> processMessage,
        Action commitOffset,
        Action seekToRecord,
        string topic,
        string? key,
        TimeSpan retryDelay,
        CancellationToken cancellationToken,
        ILogger? logger,
        int attempt = 1,
        int maxAttempts = 0,
        Func<Exception, Task>? deadLetter = null
    )
    {
        try
        {
            await processMessage();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (maxAttempts > 0 && attempt >= maxAttempts && deadLetter != null)
            {
                logger?.LogCritical(
                    ex,
                    "Kafka message from topic {Topic} (Key: {Key}) failed {Attempts} times; dead-lettering.",
                    topic,
                    key,
                    attempt);
                // If DLQ publishing fails we fall through to the normal retry path, keeping at-least-once.
                try
                {
                    await deadLetter(ex);
                    TryCommit(commitOffset, topic, key, logger);
                    return;
                }
                catch (Exception dlqEx) when (dlqEx is not OperationCanceledException)
                {
                    logger?.LogError(dlqEx, "Dead-letter publish failed for topic {Topic}; the record will be retried.", topic);
                }
            }

            logger?.LogError(
                ex,
                "Error processing Kafka message from topic {Topic} (Key: {Key}), attempt {Attempt}; the record will be retried.",
                topic,
                key,
                attempt);
            seekToRecord();
            await Task.Delay(retryDelay, cancellationToken);
            return;
        }

        // The handler succeeded. A commit failure (rebalance, Local_State, IllegalGeneration) must not be treated as a
        // handler failure: seeking here would reprocess a message that was already handled and eventually dead-letter it
        // even though it succeeded. The broker redelivers the record to the new owner of the partition instead.
        TryCommit(commitOffset, topic, key, logger);
    }

    private static void TryCommit(Action commitOffset, string topic, string? key, ILogger? logger)
    {
        try
        {
            commitOffset();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "Could not commit the Kafka offset for topic {Topic} (Key: {Key}). The record was processed; the broker may redeliver it.",
                topic,
                key);
        }
    }
}
