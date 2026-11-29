using System.Diagnostics;
using LinKit.Core.Diagnostics;
using LinKit.Core.Cqrs;
using MonolithSample.Modules.Catalog.Commands;
using Xunit;

namespace LinKit.Messaging.Tests;

public sealed class TracingPipelineBehaviorTests
{
    [Fact]
    public async Task IsCommandTag_IncludesGenericCommandContracts()
    {
        Activity? startedActivity = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LinKitDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStarted = activity => startedActivity = activity,
        };
        ActivitySource.AddActivityListener(listener);

        var behavior = new TracingPipelineBehavior<CreateProductCommand, Guid>();
        await behavior.HandleAsync(
            new CreateProductCommand("Keyboard", 100m, 10m, 5),
            () => Task.FromResult(Guid.NewGuid()),
            CancellationToken.None
        );

        Assert.Equal(true, startedActivity?.GetTagItem("linkit.request.is_command"));
    }
}
