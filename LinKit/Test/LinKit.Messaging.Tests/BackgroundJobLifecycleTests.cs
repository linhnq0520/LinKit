using LinKit.Core.BackgroundJobs;
using LinKit.Core.Cqrs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LinKit.Messaging.Tests;

public sealed class BackgroundJobLifecycleTests
{
    [Fact]
    public async Task StopAsync_WaitsForRunOnStartExecution_AndClampsMaxParallel()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IBackgroundJobMapper>(
            "lifecycle-test",
            new ControlledJobMapper(() =>
            {
                started.TrySetResult();
                return release.Task;
            })
        );
        services.AddKeyedSingleton<IMediator>("lifecycle-test", new StubMediator());

        using var provider = services.BuildServiceProvider();
        var runner = new JobRunner(
            new JobConfig
            {
                Name = "LifecycleTest",
                AssemblyName = "lifecycle-test",
                ScheduleType = ScheduleType.Interval,
                TimeIntervalSeconds = 3600,
                RunOnStart = true,
                MaxParallel = 0,
            },
            provider
        );

        runner.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var stopCancellation = new CancellationTokenSource();
        Task canceledWait = runner.StopAsync(stopCancellation.Token);
        stopCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);

        release.TrySetResult();
        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await runner.StopAsync();
    }

    [Fact]
    public async Task TriggerAsync_UsesCaseInsensitiveNameLookupForActiveJobs()
    {
        var firstExecutionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondExecutionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirstExecution = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int executionCount = 0;
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IBackgroundJobMapper>(
            "lifecycle-test",
            new ControlledJobMapper(() =>
            {
                if (Interlocked.Increment(ref executionCount) == 1)
                {
                    firstExecutionStarted.TrySetResult();
                    return releaseFirstExecution.Task;
                }

                secondExecutionStarted.TrySetResult();
                return Task.CompletedTask;
            })
        );
        services.AddKeyedSingleton<IMediator>("lifecycle-test", new StubMediator());

        using var provider = services.BuildServiceProvider();
        var config = new BackgroundJobConfig
        {
            BackgroundJobs =
            [
                new JobConfig
                {
                    Name = "CaseSensitiveJob",
                    AssemblyName = "lifecycle-test",
                    IsActive = true,
                    RunOnStart = true,
                    ScheduleType = ScheduleType.Interval,
                    TimeIntervalSeconds = 3600,
                    MaxParallel = 1,
                },
            ],
        };
        var manager = new BackgroundJobManager(
            new StaticOptionsMonitor<BackgroundJobConfig>(config),
            provider
        );
        await manager.StartAsync(CancellationToken.None);
        await firstExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task trigger = manager.TriggerAsync("casesensitivejob");
        await Task.Delay(50);
        bool triggerWaitsForActiveSlot =
            !trigger.IsCompleted && !secondExecutionStarted.Task.IsCompleted;

        releaseFirstExecution.TrySetResult();
        await trigger.WaitAsync(TimeSpan.FromSeconds(5));
        await secondExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await manager.StopAsync(CancellationToken.None);

        Assert.True(triggerWaitsForActiveSlot);
    }

    [Fact]
    public async Task ExecuteAsync_DisposesAsyncOnlyScopedServices()
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IBackgroundJobMapper>(
            "lifecycle-test",
            new ControlledJobMapper(() => Task.CompletedTask)
        );
        services.AddKeyedSingleton<IMediator>("lifecycle-test", new StubMediator());
        services.AddScoped<IJobHistoryLogger>(_ => new AsyncDisposableHistoryLogger(disposed));

        await using var provider = services.BuildServiceProvider();
        await BackgroundJobExecution.ExecuteAsync(
            new JobConfig
            {
                Name = "AsyncDisposeTest",
                AssemblyName = "lifecycle-test",
                IsLogHistory = true,
            },
            string.Empty,
            provider,
            CancellationToken.None
        );

        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ConfigurationReload_DoesNotBlockWhileStoppingOldRunner()
    {
        var executionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseExecution = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IBackgroundJobMapper>(
            "lifecycle-test",
            new ControlledJobMapper(() =>
            {
                executionStarted.TrySetResult();
                return releaseExecution.Task;
            })
        );
        services.AddKeyedSingleton<IMediator>("lifecycle-test", new StubMediator());
        var executionScopeDisposed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        services.AddScoped<IJobHistoryLogger>(_ =>
            new AsyncDisposableHistoryLogger(executionScopeDisposed)
        );

        await using var provider = services.BuildServiceProvider();
        var monitor = new StaticOptionsMonitor<BackgroundJobConfig>(
            new BackgroundJobConfig
            {
                BackgroundJobs =
                [
                    new JobConfig
                    {
                        Name = "ReloadTest",
                        AssemblyName = "lifecycle-test",
                        IsActive = true,
                        IsLogHistory = true,
                        RunOnStart = true,
                        ScheduleType = ScheduleType.Interval,
                        TimeIntervalSeconds = 3600,
                    },
                ],
            }
        );
        var manager = new BackgroundJobManager(monitor, provider);
        await manager.StartAsync(CancellationToken.None);
        await executionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task reload = Task.Run(() => monitor.Set(new BackgroundJobConfig()));
        bool reloadReturnedBeforeExecution = await Task.WhenAny(
            reload,
            Task.Delay(TimeSpan.FromSeconds(1))
        ) == reload;

        using var stopCancellation = new CancellationTokenSource();
        Task stop = manager.StopAsync(stopCancellation.Token);
        stopCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop)
            .WaitAsync(TimeSpan.FromSeconds(1));

        releaseExecution.TrySetResult();
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        await executionScopeDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(reloadReturnedBeforeExecution);
    }

    private sealed class ControlledJobMapper(Func<Task> execute) : IBackgroundJobMapper
    {
        public JobInfo GetJobInfoByName(string jobName) => new();

        public Func<IMediator, CancellationToken, Task>? GetExecutor(
            string jobName,
            string embeddedData,
            string executionId
        ) => (_, _) => execute();
    }

    private sealed class StubMediator : IMediator
    {
        public Task DispatchAsync(ICommand command, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<TResponse> DispatchAsync<TResponse>(
            ICommand<TResponse> command,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(default(TResponse)!);

        public Task<TResponse> DispatchQueryAsync<TResponse>(
            IQuery<TResponse> query,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(default(TResponse)!);

        public Task DispatchNotificationAsync<TNotification>(
            TNotification notification,
            PublishStrategy strategy = PublishStrategy.Sequential,
            CancellationToken ct = default
        )
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        private Action<T, string?>? _listener;

        public T CurrentValue => currentValue;

        public T Get(string? name) => currentValue;

        public IDisposable? OnChange(Action<T, string?> listener)
        {
            _listener = listener;
            return new NoopDisposable();
        }

        public void Set(T value) => _listener?.Invoke(value, null);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class AsyncDisposableHistoryLogger(TaskCompletionSource disposed)
        : IJobHistoryLogger,
            IAsyncDisposable
    {
        public Task LogAsync(
            JobExecutionHistory history,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
