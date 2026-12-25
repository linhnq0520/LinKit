using LinKit.Sagas;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Guards the optimistic-concurrency contract of the in-memory saga repository: loads must be detached copies.
/// </summary>
public sealed class SagaRepositoryHardeningTests
{
    private sealed class TestSagaData : SagaData
    {
        public int Value { get; set; }
    }

    [Fact]
    public async Task ConcurrentWorkersCannotBothSaveTheSameLoadedState()
    {
        var repository = new InMemorySagaRepository<TestSagaData>();
        var seed = new TestSagaData { CurrentState = "Started" };
        await repository.SaveAsync(seed);

        TestSagaData first = (await repository.FindByCorrelationIdAsync(seed.CorrelationId))!;
        TestSagaData second = (await repository.FindByCorrelationIdAsync(seed.CorrelationId))!;
        Assert.NotSame(first, second);

        first.Value = 1;
        await repository.SaveAsync(first);

        second.Value = 2;
        await Assert.ThrowsAsync<SagaConcurrencyException>(() => repository.SaveAsync(second));
    }

    [Fact]
    public async Task LoadingTwiceDoesNotShareTheCompensationLedger()
    {
        var repository = new InMemorySagaRepository<TestSagaData>();
        var seed = new TestSagaData { CurrentState = "Started" };
        await repository.SaveAsync(seed);

        TestSagaData first = (await repository.FindByCorrelationIdAsync(seed.CorrelationId))!;
        TestSagaData second = (await repository.FindByCorrelationIdAsync(seed.CorrelationId))!;

        first.CompensatedSteps.Add("Charge");

        Assert.Empty(second.CompensatedSteps);
    }

    private sealed class ConcurrencyRacingStep(
        ISagaRepository<TestSagaData> repository,
        Action onCompensate
    ) : ISagaStep<TestSagaData, string>
    {
        public async Task ExecuteAsync(
            TestSagaData data,
            string @event,
            CancellationToken cancellationToken = default
        )
        {
            // Simulate another worker committing the same saga concurrently before this worker saves.
            var winner = (await repository.FindByCorrelationIdAsync(data.CorrelationId, cancellationToken))!;
            winner.CurrentState = "WonByOtherWorker";
            await repository.SaveAsync(winner, cancellationToken);
        }

        public Task CompensateAsync(
            TestSagaData data,
            string @event,
            CancellationToken cancellationToken = default
        )
        {
            onCompensate();
            return Task.CompletedTask;
        }
    }

    private sealed class FailingStep(bool compensationFails) : ISagaStep<TestSagaData, string>
    {
        public Task ExecuteAsync(
            TestSagaData data,
            string @event,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("step failed");

        public Task CompensateAsync(
            TestSagaData data,
            string @event,
            CancellationToken cancellationToken = default
        ) =>
            compensationFails
                ? throw new InvalidOperationException("compensation failed")
                : Task.CompletedTask;
    }

    [Fact]
    public async Task SagaCoordinatorDoesNotCompensateWhenSaveThrowsConcurrencyException()
    {
        var repository = new InMemorySagaRepository<TestSagaData>();
        var seed = new TestSagaData { CurrentState = "Started" };
        await repository.SaveAsync(seed);

        bool compensated = false;
        var coordinator = new SagaCoordinator<TestSagaData>(repository);
        var step = new ConcurrencyRacingStep(repository, () => compensated = true);

        await Assert.ThrowsAsync<SagaConcurrencyException>(() =>
            coordinator.ExecuteStepAsync(seed.CorrelationId, "evt", step, "Done")
        );

        Assert.False(compensated);
        var persisted = await repository.FindByCorrelationIdAsync(seed.CorrelationId);
        Assert.Equal("WonByOtherWorker", persisted?.CurrentState);
    }

    [Fact]
    public async Task SagaCoordinatorMarksCompensationFailedWhenCompensationThrows()
    {
        var repository = new InMemorySagaRepository<TestSagaData>();
        var seed = new TestSagaData { CurrentState = "Started" };
        await repository.SaveAsync(seed);

        var coordinator = new SagaCoordinator<TestSagaData>(repository);
        var step = new FailingStep(compensationFails: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.Begin(seed.CorrelationId).Step(step, "evt", "Charged").ExecuteAsync()
        );

        var persisted = await repository.FindByCorrelationIdAsync(seed.CorrelationId);
        Assert.Equal("Charged_CompensationFailed", persisted?.CurrentState);
    }
}
