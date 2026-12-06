using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LinKit.Core.BackgroundJobs;

/// <summary>
/// Hosted service that owns the configured jobs. It reads <see cref="BackgroundJobConfig"/>, starts one
/// <see cref="JobRunner"/> per active job and reacts to configuration reloads by starting, restarting or stopping
/// individual jobs without touching the others. Register it with
/// <see cref="BackgroundJobServiceCollectionExtensions.AddBackgroundJobManager"/>.
/// </summary>
public class BackgroundJobManager : IHostedService, IBackgroundJobTrigger
{
    private readonly IOptionsMonitor<BackgroundJobConfig> _monitor;
    private readonly IServiceProvider _sp;
    private readonly ILogger<BackgroundJobManager>? _logger;
    private readonly IDisposable? _changeSubscription;
    private readonly Dictionary<string, JobRunner> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _stoppingTasks = [];
    private readonly object _lock = new();
    private bool _stopped;

    /// <summary>
    /// Initializes the manager and subscribes to configuration changes.
    /// </summary>
    /// <param name="monitor">Source of the job configuration, monitored for reloads.</param>
    /// <param name="sp">Root provider used to create the scope of every execution.</param>
    public BackgroundJobManager(IOptionsMonitor<BackgroundJobConfig> monitor, IServiceProvider sp)
    {
        _monitor = monitor;
        _sp = sp;
        _logger = sp.GetService<ILogger<BackgroundJobManager>>();
        _changeSubscription = _monitor.OnChange(OnConfigChanged);
    }

    /// <summary>
    /// Starts a runner for every active job in the current configuration.
    /// </summary>
    /// <param name="cancellationToken">Host startup token.</param>
    /// <returns>A completed task; runners run in the background.</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _logger?.LogInformation("BackgroundJobManager is starting.");
        LoadOrUpdateJobs(_monitor.CurrentValue);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops every runner and waits for active executions, up to each runner's five-second shutdown timeout.
    /// </summary>
    /// <param name="cancellationToken">Host shutdown token.</param>
    /// <returns>A task that completes when all runners finish or reach their shutdown timeout.</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger?.LogInformation("BackgroundJobManager is stopping. Stopping all running jobs.");
        JobRunner[] runners;
        Task[] stoppingTasks;
        lock (_lock)
        {
            if (_stopped)
                return;

            _stopped = true;
            runners = _jobs.Values.ToArray();
            _jobs.Clear();
            stoppingTasks = _stoppingTasks.ToArray();
        }

        // Disposed outside the lock: IOptionsMonitor.OnChange callbacks take the same lock, so disposing here while
        // holding it can deadlock with an in-flight configuration reload.
        _changeSubscription?.Dispose();

        IEnumerable<Task> awaitedStoppingTasks = cancellationToken.CanBeCanceled
            ? stoppingTasks.Select(task => task.WaitAsync(cancellationToken))
            : stoppingTasks;

        await Task.WhenAll(
            awaitedStoppingTasks.Concat(
                runners.Select(runner => runner.StopAsync(cancellationToken))
            )
        );
    }

    /// <inheritdoc />
    public Task TriggerAsync(string jobName, CancellationToken cancellationToken = default) =>
        TriggerAsync(jobName, embeddedData: null, cancellationToken);

    /// <inheritdoc />
    public async Task TriggerAsync(
        string jobName,
        string? embeddedData,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);

        JobRunner? runner;
        lock (_lock)
        {
            _jobs.TryGetValue(jobName, out runner);
        }

        if (runner != null)
        {
            _logger?.LogInformation("Manually triggering active job [{Job}].", jobName);
            await runner.TriggerNowAsync(embeddedData, cancellationToken);
            return;
        }

        JobConfig? jobConfig = _monitor.CurrentValue.BackgroundJobs.FirstOrDefault(j =>
            string.Equals(j.Name, jobName, StringComparison.OrdinalIgnoreCase)
        );

        if (jobConfig == null)
        {
            throw new InvalidOperationException(
                $"Background job '{jobName}' was not found in configuration."
            );
        }

        _logger?.LogInformation(
            "Manually triggering job [{Job}] from configuration (not currently scheduled).",
            jobName
        );

        string data = embeddedData ?? jobConfig.EmbeddedData;
        await BackgroundJobExecution.ExecuteAsync(jobConfig, data, _sp, cancellationToken, _logger);
    }

    private void OnConfigChanged(BackgroundJobConfig newConfig)
    {
        _logger?.LogInformation("Configuration changed. Reloading background jobs.");
        LoadOrUpdateJobs(newConfig);
    }

    private void LoadOrUpdateJobs(BackgroundJobConfig config)
    {
        try
        {
            LoadOrUpdateJobsCore(config);
        }
        catch (Exception ex)
        {
            // This method runs on the options-reload thread; an exception here would tear down the reload pipeline.
            _logger?.LogError(ex, "Failed to apply the background job configuration; keeping the running jobs.");
        }
    }

    private void LoadOrUpdateJobsCore(BackgroundJobConfig config)
    {
        var runnersToStop = new List<(JobRunner Runner, TaskCompletionSource Completion)>();
        var timeProvider = _sp.GetService<TimeProvider>();
        lock (_lock)
        {
            if (_stopped)
                return;

            var activeJobsFromConfig = new Dictionary<string, JobConfig>(
                StringComparer.OrdinalIgnoreCase
            );
            foreach (var job in config.BackgroundJobs ?? [])
            {
                if (!job.IsActive)
                    continue;

                if (string.IsNullOrWhiteSpace(job.Name))
                {
                    _logger?.LogWarning(
                        "Ignoring an active background job with an empty Name; a name is required to resolve its handler."
                    );
                    continue;
                }

                if (!activeJobsFromConfig.TryAdd(job.Name, job))
                {
                    // Last-wins silently would make the schedule depend on JSON ordering; report the duplicate.
                    _logger?.LogWarning(
                        "Ignoring duplicate background job definition [{Job}]; keep one entry per job name.",
                        job.Name
                    );
                    continue;
                }

                if (string.IsNullOrWhiteSpace(job.AssemblyName))
                {
                    _logger?.LogWarning(
                        "Job [{Job}] has no AssemblyName. The generated mapper is registered per assembly, so the job cannot resolve its handler.",
                        job.Name
                    );
                }
            }

            var runningJobNames = _jobs.Keys.ToList();
            foreach (var jobName in runningJobNames)
            {
                if (!activeJobsFromConfig.ContainsKey(jobName))
                {
                    _logger?.LogInformation(
                        "Stopping job {Job} because it was removed or deactivated.",
                        jobName
                    );
                    if (_jobs.TryGetValue(jobName, out var runnerToStop))
                    {
                        QueueRunnerStop(runnerToStop, runnersToStop);
                        _jobs.Remove(jobName);
                    }
                }
            }

            foreach (var newJobConfig in activeJobsFromConfig.Values)
            {
                if (_jobs.TryGetValue(newJobConfig.Name, out var existingRunner))
                {
                    if (!existingRunner.CurrentConfig.Equals(newJobConfig))
                    {
                        _logger?.LogInformation(
                            "Restarting job {Job} due to configuration change.",
                            newJobConfig.Name
                        );
                        QueueRunnerStop(existingRunner, runnersToStop);

                        var newRunner = new JobRunner(newJobConfig, _sp, timeProvider);
                        _jobs[newJobConfig.Name] = newRunner;
                        newRunner.Start();
                    }
                }
                else
                {
                    _logger?.LogInformation(
                        "Starting new or reactivated job {Job}.",
                        newJobConfig.Name
                    );
                    var newRunner = new JobRunner(newJobConfig, _sp, timeProvider);
                    _jobs[newJobConfig.Name] = newRunner;
                    newRunner.Start();
                }
            }
        }

        foreach (var (runner, completion) in runnersToStop)
            _ = StopRunnerAsync(runner, completion);
    }

    private void QueueRunnerStop(
        JobRunner runner,
        ICollection<(JobRunner Runner, TaskCompletionSource Completion)> runnersToStop
    )
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stoppingTasks.Add(completion.Task);
        runnersToStop.Add((runner, completion));
    }

    private async Task StopRunnerAsync(JobRunner runner, TaskCompletionSource completion)
    {
        try
        {
            await runner.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error stopping reconfigured job {Job}.", runner.CurrentConfig.Name);
        }
        finally
        {
            completion.TrySetResult();
            lock (_lock)
                _stoppingTasks.Remove(completion.Task);
        }
    }
}
