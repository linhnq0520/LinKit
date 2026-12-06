using LinKit.Tenancy;
using Microsoft.AspNetCore.Mvc;

namespace CommerceSample.Infrastructure;

/// <summary>
/// Resolves the tenant from <c>x-tenant-id</c> for every <c>/api</c> request and fails fast when it is missing or
/// invalid. The scope flows into LinKit.Data's tenant resolver, the outbox tenant capture and the cache key prefix.
/// </summary>
public sealed class TenantResolutionMiddleware(RequestDelegate next)
{
    public const string HeaderName = "x-tenant-id";

    public async Task InvokeAsync(HttpContext context, ITenantAccessor accessor)
    {
        if (!context.Request.Path.StartsWithSegments("/api"))
        {
            await next(context);
            return;
        }

        string? tenantId = context.Request.Headers[HeaderName].ToString();
        if (!TenantPropagation.IsValidTenantId(tenantId))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "A tenant is required",
                    Detail =
                        $"Send a valid '{HeaderName}' header (1-128 characters: letters, digits, '.', '_', ':' or '-').",
                }
            );
            return;
        }

        using ITenantScope scope = accessor.BeginScope(tenantId!);
        await next(context);
    }
}
