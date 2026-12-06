using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LinKit.Core.BackgroundJobs;

/// <summary>
/// Runs one job on its schedule: computes the next delay with <see cref="Scheduler"/>, waits, then executes the job in a
/// fresh dependency injection scope. Concurrency is bounded by <see cref="JobConfig.MaxParallel"/>. Instances are created
/// and owned by <see cref="BackgroundJobManager"/>.
/// </summary>
/// <param name="config">Configuration of the job this runner owns.</param>
/// <param name="sp">Root provider used to create one scope per execution.</param>
/// <param name="timeProvider">Clock used for scheduling delays; defaults to the provider's registration or the system clock.</param>
public class JobRunner(JobConfig config, IServiceProvider sp, TimeProvider? timeProvider = null)
{
    /// <summary>Maximum time to wait in a single <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/> call.</summary>
    private static readonly TimeSpan MaxWaitChunk = TimeSpan.FromDays(1);

    private readonly IServiceProvider _serviceProvider = sp;
    private readonly ILogger<JobRunner>? _logger = sp.GetService<ILogger<JobRunner>>();
    private readonly TimeProvider _time = timeProvider ?? sp.GetService<TimeProvider>() ?? TimeProvider.System;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lifecycleLock = new();
    private readonly object _executionLock = new();
    private readonly HashSet<Task> _executionTasks = [];
    private Task? _runnerTask;
    private Task? _stopTask;
    private SemaphoreSlim? _parallelLimiter;

    /// <summary>
    /// Gets the configuration this runner was created with. <see cref="BackgroundJobManager"/> compares it with the new
    /// configuration to decide whether the runner must be restarted.
    /// </summary>
    public JobConfig CurrentConfig { get; } = config;

    /// <summary>
    /// Starts the scheduling loop. A runner instance is single-use; only its owning manager should start it.
    /// </summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_runnerTask is not null || _stopTask is not null)
            {
                throw new InvalidOperationException(
                    $"Job [{CurrentConfig.Name}] can only be started once."
                );
            }

            _parallelLimiter = new SemaphoreSlim(Math.Max(1, CurrentConfig.MaxParallel));
            _runnerTask = Task.Run(RunAsync);
        }
    }

    /// <summary>
    /// Cancels the scheduling loop and waits up to five seconds for active executions to finish. Safe to call more than
    /// once.
    /// </summary>
    public void Stop()
    {
        StopAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Cancels the scheduling loop and waits up to five seconds for active executions to finish.
    /// </summary>
    /// <param name="cancellationToken">Token that can cancel the wait for shutdown.</param>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stopTask;
        lock (_lifecycleLock)
        {
            stopTask = _stopTask ??= StopCoreAsync();
        }

        return cancellationToken.CanBeCanceled
            ? stopTask.WaitAsync(cancellationToken)
            : stopTask;
    }

    private async Task StopCoreAsync()
    {
        try
        {
            _cts.Cancel();
        }
        catch (AggregateException ex)
        {
            _logger?.LogError(ex, "One or more cancellation callbacks failed for job {Job}.", CurrentConfig.Name);
        }

        Task completion = CompleteStopAsync();
        try
        {
            await completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            _logger?.LogWarning(
                "Job [{Job}] did not stop within five seconds; its resources will be released when active executions finish.",
                CurrentConfig.Name
            );
        }
        finally
        {
            if (completion.IsCompleted)
            {
                DisposeResources();
            }
            else
            {
                _ = DisposeResourcesWhenStoppedAsync(completion);
            }
        }
    }

    private async Task CompleteStopAsync()
    {
        if (_runnerTask is not null)
        {
            try
            {
                await _runnerTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error stopping the scheduling loop for job {Job}.", CurrentConfig.Name);
            }
        }

        Task[] executions;
        lock (_executionLock)
        {
            executions = _executionTasks.ToArray();
        }

        try
        {
            await Task.WhenAll(executions).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error waiting for active executions of job {Job}.", CurrentConfig.Name);
        }
    }

    private async Task DisposeResourcesWhenStoppedAsync(Task completion)
    {
        await completion.ConfigureAwait(false);
        DisposeResources();
    }

    private void DisposeResources()
    {
        lock (_lifecycleLock)
        {
            _parallelLimiter?.Dispose();
            _parallelLimiter = null;
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Runs the job immediately, waiting for a free slot when the job already runs <see cref="JobConfig.MaxParallel"/>
    /// times.
    /// </summary>
    /// <param name="embeddedDataOverride">Payload for this run, or <see langword="null"/> to use the configured payload.</param>
    /// <param name="cancellationToken">Token that cancels the wait and the run.</param>
    /// <returns>A task that completes when the run finishes.</returns>
    /// <exception cref="InvalidOperationException">The runner has not been started or has already been stopped.</exception>
    public async Task TriggerNowAsync(
        string? embeddedDataOverride,
        CancellationToken cancellationToken = default
    )
    {
        CancellationTokenSource linked;
        Task execution;
        lock (_lifecycleLock)
        {
            if (_parallelLimiter == null || _stopTask is not null)
            {
                throw new InvalidOperationException(
                    $"Job [{CurrentConfig.Name}] is not running and cannot be triggered."
                );
            }

            linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _cts.Token
            );
            execution = TrackExecution(() =>
                ExecuteManualJobAsync(embeddedDataOverride, linked.Token)
            );
        }

        using (linked)
        {
            await execution;
        }
    }

    private async Task ExecuteManualJobAsync(string? embeddedDataOverride, CancellationToken token)
    {
        SemaphoreSlim limiter = _parallelLimiter
            ?? throw new InvalidOperationException(
                $"Job [{CurrentConfig.Name}] is not running and cannot be triggered."
            );

        await limiter.WaitAsync(token);
        try
        {
            string embeddedData = embeddedDataOverride ?? CurrentConfig.EmbeddedData;
            string executionId = Guid.NewGuid().ToString("N");
            await BackgroundJobExecution.ExecuteAsync(
                CurrentConfig,
                embeddedData,
                _serviceProvider,
                token,
                _logger,
                executionId
            );
        }
        finally
        {
            limiter.Release();
        }
    }

    /// <summary>
    /// Starts one scheduled execution. The permit acquired by the caller is released by the execution itself, which
    /// keeps the limiter balanced even when the runner is shutting down.
    /// </summary>
    private void StartExecution(SemaphoreSlim limiter) =>
        _ = TrackExecution(() => ExecuteJobLogicAsync(limiter));

    private async Task ExecuteJobLogicAsync(SemaphoreSlim limiter)
    {
        string executionId = Guid.NewGuid().ToString("N");
        _logger?.LogDebug(
            "Scheduling job execution for [{Job}] with ExecutionId [{ExecutionId}].",
            CurrentConfig.Name,
            executionId
        );

        try
        {
            await BackgroundJobExecution.ExecuteAsync(
                CurrentConfig,
                CurrentConfig.EmbeddedData,
                _serviceProvider,
                _cts.Token,
                _logger,
                executionId
            );
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error executing scheduled job {Job}.", CurrentConfig.Name);
        }
        finally
        {
            limiter.Release();
        }
    }

    private Task TrackExecution(Func<Task> execute)
    {
        Task task = execute();
        lock (_executionLock)
        {
            _executionTasks.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (_executionLock)
                {
                    _executionTasks.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

        return task;
    }

    private async Task RunAsync()
    {
        _logger?.LogInformation(
            "Job [{Job}] started with schedule type: {ScheduleType}.",
            CurrentConfig.Name,
            CurrentConfig.ScheduleType
        );

        if (CurrentConfig.RunOnStart)
        {
            _logger?.LogInformation(
                "Job [{Job}] configured to RunOnStart. Executing immediately.",
                CurrentConfig.Name
            );
            SemaphoreSlim limiter = _parallelLimiter!;
            bool acquired = false;
            try
            {
                await limiter.WaitAsync(_cts.Token);
                acquired = true;
                StartExecution(limiter);
                acquired = false; // ownership moved to the execution, which releases the permit.
            }
            catch (OperationCanceledException)
            {
                if (acquired)
                    limiter.Release();
            }
            catch (Exception ex)
            {
                if (acquired)
                    limiter.Release();
                _logger?.LogError(
                    ex,
                    "Error executing RunOnStart for job {Job}",
                    CurrentConfig.Name
                );
            }
        }

        while (!_cts.Token.IsCancellationRequested)
        {
            try
            {
                TimeSpan delay = Scheduler.GetNextDelay(
                    CurrentConfig,
                    _time.GetUtcNow().UtcDateTime,
                    _logger
                );

                _logger?.LogDebug(
                    "Job [{Job}] will run next in {Delay}.",
                    CurrentConfig.Name,
                    delay
                );

                // Never shorten the semantic delay: chunk long waits instead of turning a far-future run into a
                // five-minute poll. Task.Delay also stops immediately when the runner is cancelled.
                while (delay > MaxWaitChunk)
                {
                    await Task.Delay(MaxWaitChunk, _time, _cts.Token);
                    delay -= MaxWaitChunk;
                }

                await Task.Delay(delay, _time, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_cts.Token.IsCancellationRequested)
            {
                break;
            }

            SemaphoreSlim limiter = _parallelLimiter!;
            bool acquired = false;
            try
            {
                await limiter.WaitAsync(_cts.Token);
                acquired = true;
                StartExecution(limiter);
                acquired = false; // ownership moved to the execution, which releases the permit.
            }
            catch (OperationCanceledException)
            {
                if (acquired)
                    limiter.Release();
                break;
            }
            catch (Exception ex)
            {
                if (acquired)
                    limiter.Release();
                _logger?.LogError(
                    ex,
                    "Error scheduling job execution for {Job}",
                    CurrentConfig.Name
                );
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), _time, _cts.Token);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        _logger?.LogInformation("Job [{Job}] stopped.", CurrentConfig.Name);
    }
}
