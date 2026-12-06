using CommerceSample.Modules.Catalog.Domain;
using LinKit.Core.BackgroundJobs;
using LinKit.Core.Cqrs;
using LinKit.Data;
using LinKit.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CommerceSample.Modules.Catalog.Inventory;

/// <summary>Periodic job that reports products at or below the reorder threshold.</summary>
[BackgroundJob("InventoryReconciliation")]
public sealed class ReconcileInventoryCommand : BackgroundJobCommand
{
    public int LowStockThreshold { get; init; } = 5;
}

/// <summary>
/// Runs once per configured tenant. A tenant-scoped repository created without an ambient tenant would fail, so the
/// job creates a DI scope and a tenant scope per iteration instead of relying on the background context.
/// </summary>
public sealed class ReconcileInventoryHandler(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<ReconcileInventoryHandler> logger
) : ICommandHandler<ReconcileInventoryCommand>
{
    public async Task<Unit> HandleAsync(
        ReconcileInventoryCommand request,
        CancellationToken cancellationToken = default
    )
    {
        string[] tenants = configuration.GetSection("Demo:Tenants").Get<string[]>() ?? ["demo"];

        foreach (string tenant in tenants)
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            ITenantAccessor accessor = scope.ServiceProvider.GetRequiredService<ITenantAccessor>();
            using ITenantScope tenantScope = accessor.BeginScope(tenant);

            ProductTypedRepository products =
                scope.ServiceProvider.GetRequiredService<ProductTypedRepository>();

            List<Product> all = await products.ListAsync(0, 1_000, cancellationToken);
            Product[] low = all.Where(product => product.Stock <= request.LowStockThreshold).ToArray();

            logger.LogInformation(
                "Inventory reconciliation for tenant {TenantId} checked {Count} products; {Low} need attention.",
                tenant,
                all.Count,
                low.Length
            );

            foreach (Product product in low)
            {
                logger.LogWarning(
                    "Low stock: {Product} ({Stock} left, tenant {TenantId}).",
                    product.Name,
                    product.Stock,
                    product.TenantId
                );
            }
        }

        return Unit.Value;
    }
}
