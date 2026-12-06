using LinKit.Core.Cqrs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LinKit.Core.BackgroundJobs;

internal static class BackgroundJobExecution
{
    /// <summary>Upper bound for a persisted error message, so a long stack trace cannot overflow a history column.</summary>
    private const int MaxHistoryErrorMessageLength = 4000;

    public static async Task ExecuteAsync(
        JobConfig config,
        string embeddedData,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        string? executionId = null
    )
    {
        executionId ??= Guid.NewGuid().ToString("N");
        await using AsyncServiceScope scope = serviceProvider.CreateAsyncScope();

        var history = new JobExecutionHistory
        {
            ExecutionId = executionId,
            JobName = config.Name,
            StartTime = DateTime.UtcNow,
            EmbeddedData = embeddedData,
            IsSuccess = false,
        };

        using var logScope = logger?.BeginScope(
            new Dictionary<string, object>
            {
                ["ExecutionId"] = executionId,
                ["JobName"] = config.Name,
            }
        );

        try
        {
            logger?.LogDebug(
                "Executing job instance for [{Job}] with ExecutionId [{ExecutionId}].",
                config.Name,
                executionId
            );
            IBackgroundJobMapper? backgroundJobMapper =
                scope.ServiceProvider.GetKeyedService<IBackgroundJobMapper>(config.AssemblyName);

            Func<IMediator, CancellationToken, Task>? executor = backgroundJobMapper?.GetExecutor(
                config.Name,
                embeddedData,
                executionId
            );
            if (executor == null)
            {
                history.ErrorMessage = "Job executor not found.";
                logger?.LogWarning(
                    "Job executor not found for job: {Job} (ExecutionId: {ExecutionId})",
                    config.Name,
                    executionId
                );
                return;
            }

            IMediator mediator =
                scope.ServiceProvider.GetKeyedService<IMediator>(config.AssemblyName)
                ?? scope.ServiceProvider.GetService<IMediator>()
                ?? throw new InvalidOperationException(
                    $"IMediator is not registered for Assembly: {config.AssemblyName}"
                );

            await executor(mediator, cancellationToken);

            history.IsSuccess = true;
            logger?.LogDebug(
                "Finished job instance for [{Job}] with ExecutionId [{ExecutionId}].",
                config.Name,
                executionId
            );
        }
        catch (Exception ex)
        {
            history.IsSuccess = false;
            // Keep the stack trace for diagnostics but bound it: a history column may be far shorter than ToString().
            string detail = ex.ToString();
            history.ErrorMessage =
                detail.Length > MaxHistoryErrorMessageLength
                    ? detail[..MaxHistoryErrorMessageLength]
                    : detail;
            logger?.LogError(
                ex,
                "Error executing job instance for {Job} (ExecutionId: {ExecutionId})",
                config.Name,
                executionId
            );
        }
        finally
        {
            history.EndTime = DateTime.UtcNow;

            // Resolve the history logger only when history is enabled: GetService would otherwise build the whole
            // scoped dependency graph (often a DbContext) for every execution.
            if (config.IsLogHistory)
            {
                try
                {
                    // A fresh scope keeps the history write out of the handler's (possibly faulted) unit of work, so
                    // the record survives exactly when the handler failed.
                    await using AsyncServiceScope historyScope = serviceProvider.CreateAsyncScope();
                    var historyLogger = historyScope.ServiceProvider.GetService<IJobHistoryLogger>();
                    if (historyLogger != null)
                    {
                        // Host shutdown cancels the job token; history must still be persisted.
                        using var logCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await historyLogger.LogAsync(history, logCts.Token);
                    }
                }
                catch (Exception exLog)
                {
                    logger?.LogError(
                        exLog,
                        "Error saving job history for {Job} (ExecutionId: {ExecutionId})",
                        config.Name,
                        executionId
                    );
                }
            }
        }
    }
}
