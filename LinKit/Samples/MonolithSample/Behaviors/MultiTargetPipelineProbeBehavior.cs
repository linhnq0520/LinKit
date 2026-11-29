using LinKit.Core.Abstractions;
using LinKit.Core.BackgroundJobs;
using LinKit.Core.Cqrs;

namespace MonolithSample.Behaviors;

[AddScoped]
public sealed class MultiTargetPipelineProbe
{
    private readonly List<Type> _requestTypes = [];
    private readonly List<string> _behaviorOrder = [];

    public IReadOnlyList<Type> RequestTypes => _requestTypes;
    public IReadOnlyList<string> BehaviorOrder => _behaviorOrder;

    public void Record(Type requestType) => _requestTypes.Add(requestType);

    public void RecordBehavior(string behaviorName) => _behaviorOrder.Add(behaviorName);
}

[AddScoped]
public sealed class ClosedGenericPipelineProbe
{
    public int ExecutionCount { get; private set; }

    public void Record() => ExecutionCount++;
}

[CqrsBehavior(typeof(IQuery<>), -90)]
[CqrsBehavior(typeof(BackgroundJobCommand), -80)]
[CqrsBehavior(typeof(ICommand), -100)]
public sealed class MultiTargetPipelineProbeBehavior<TRequest, TResponse>(
    MultiTargetPipelineProbe probe
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken
    )
    {
        probe.Record(typeof(TRequest));
        probe.RecordBehavior("multi-target");
        return next();
    }
}

[CqrsBehavior(typeof(BackgroundJobCommand), -90)]
public sealed class PipelineOrderProbeBehavior<TRequest, TResponse>(
    MultiTargetPipelineProbe probe
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken
    )
    {
        probe.RecordBehavior("single-target");
        return next();
    }
}

[CqrsBehavior(typeof(BackgroundJobCommand), -110)]
public sealed class SpecificGlobalProbeBehavior<TRequest, TResponse>(
    MultiTargetPipelineProbe probe
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken
    )
    {
        probe.RecordBehavior("specific-global");
        return next();
    }
}

[CqrsBehavior(typeof(IRequest<Guid>), -95)]
public sealed class ClosedGenericTargetProbeBehavior<TRequest, TResponse>(
    ClosedGenericPipelineProbe probe
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken
    )
    {
        probe.Record();
        return next();
    }
}
