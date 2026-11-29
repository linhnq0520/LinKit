using LinKit.Core.Abstractions;
using LinKit.Core.BackgroundJobs;
using LinKit.Core.Cqrs;

namespace MonolithSample.Behaviors;

/// <summary>
/// Scoped observation point used to prove that a background job really travelled through the CQRS pipeline.
/// </summary>
[AddScoped]
public class BackgroundJobExecutionTracker
{
    /// <summary>
    /// Gets the number of job requests that reached the pipeline in this scope.
    /// </summary>
    public int ExecutionCount { get; private set; }

    /// <summary>
    /// Gets the execution identifier carried by the last job request.
    /// </summary>
    public string? LastExecutionId { get; private set; }

    /// <summary>
    /// Records one job request.
    /// </summary>
    /// <param name="job">The job request that entered the pipeline.</param>
    public void Record(BackgroundJobCommand job)
    {
        ExecutionCount++;
        LastExecutionId = job.ExecutionId;
    }
}

/// <summary>
/// Targets a base class, not a contract interface: the behavior is generated into the pipeline of every
/// request that derives from <see cref="BackgroundJobCommand"/>, and stays out of ordinary HTTP commands.
/// This is how the job runner and the generated job mapper correlate a job execution exactly like a request.
/// </summary>
[CqrsBehavior(typeof(BackgroundJobCommand), -100)]
public class BackgroundJobTrackingBehavior<TRequest, TResponse>(
    BackgroundJobExecutionTracker tracker
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    /// <inheritdoc />
    public Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken
    )
    {
        if (request is BackgroundJobCommand job)
        {
            tracker.Record(job);
        }

        return next();
    }
}
