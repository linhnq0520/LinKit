using System.Diagnostics;
using CommerceSample.BuildingBlocks.Messaging;
using LinKit.Core.Cqrs;
using LinKit.Core.Diagnostics;
using LinKit.Core.Results;
using LinKit.Core.Validation;
using LinKit.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CommerceSample.BuildingBlocks.Behaviors;

/// <summary>
/// Resolves every <see cref="IValidator{T}"/> registered for the request and turns failures into a
/// <see cref="ValidationException"/>, which the generated exception middleware maps to HTTP 400.
/// </summary>
[CqrsBehavior(typeof(object), -900)]
public sealed class ValidationBehavior<TRequest, TResponse>(IServiceProvider services)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken
    )
    {
        List<ValidationError>? errors = null;
        foreach (IValidator<TRequest> validator in services.GetServices<IValidator<TRequest>>())
        {
            foreach (ValidationError error in validator.Validate(request))
                (errors ??= []).Add(error);
        }

        if (errors is not null)
            throw new ValidationException(errors);

        return await next().ConfigureAwait(false);
    }
}

/// <summary>Logs the request name and elapsed time; the outermost user behavior in this sample.</summary>
[CqrsBehavior(typeof(object), -1000)]
public sealed class LoggingBehavior<TRequest, TResponse>(
    ILogger<LoggingBehavior<TRequest, TResponse>> logger
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken
    )
    {
        string name = typeof(TRequest).Name;
        long started = Stopwatch.GetTimestamp();
        try
        {
            return await next().ConfigureAwait(false);
        }
        finally
        {
            logger.LogInformation(
                "{Request} completed in {ElapsedMs:0.0} ms.",
                name,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds
            );
        }
    }
}

/// <summary>Wraps every request in a LinKit OpenTelemetry activity and records the request metrics.</summary>
[CqrsBehavior(typeof(object), -1100)]
public sealed class TracingBehavior<TRequest, TResponse>
    : TracingPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>;

/// <summary>
/// Opens the tenant carried by an <see cref="ITenantScopedMessage"/> before any consumer-side handler runs, so the
/// RabbitMQ projection writes tenant-scoped rows even though no HTTP middleware is involved.
/// </summary>
[CqrsBehavior(typeof(object), -1200)]
public sealed class TenantScopeBehavior<TRequest, TResponse>(ITenantAccessor accessor)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken
    )
    {
        if (
            request
            is ITenantScopedMessage { TenantId: string tenantId }
            && !string.IsNullOrWhiteSpace(tenantId)
        )
        {
            using ITenantScope scope = accessor.BeginScope(tenantId);
            return await next().ConfigureAwait(false);
        }

        return await next().ConfigureAwait(false);
    }
}
