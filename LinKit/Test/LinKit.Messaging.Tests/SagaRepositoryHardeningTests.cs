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
}
