using CommerceSample.BuildingBlocks.Modules;
using CommerceSample.Modules.Fulfillment.Services;
using LinKit.Core.Endpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CommerceSample.Modules.Fulfillment;

/// <summary>
/// Fulfillment module: orchestrates stock reservation, payment and shipping through a saga. It never touches the
/// Catalog or Orders repositories; it calls their contracts. Its endpoints share the <c>/api/orders</c> prefix but
/// carry their own OpenAPI tag, which keeps the module visible in Swagger.
/// </summary>
[ApiRouteGroup("api/orders", Tag = "Fulfillment")]
public sealed class FulfillmentModule : IModule
{
    /// <inheritdoc/>
    public string Name => "Fulfillment";

    /// <inheritdoc/>
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        // The handler receives the concrete steps so it can chain them in the order the saga requires. The
        // [AddScoped] attributes additionally register each step as ISagaStep for coordinator-based flows.
        services.AddScoped<ReserveStockStep>();
        services.AddScoped<ChargePaymentStep>();
        services.AddScoped<ShipOrderStep>();
    }
}
