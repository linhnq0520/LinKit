using CommerceSample.BuildingBlocks.Modules;
using CommerceSample.Modules.Orders.Contracts;
using CommerceSample.Modules.Orders.Features;
using LinKit.Core.Endpoints;
using LinKit.Core.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CommerceSample.Modules.Orders;

/// <summary>
/// Orders module: owns the order aggregate, the order projection and the outbox event it publishes. Endpoints below
/// <c>CommerceSample.Modules.Orders</c> are mapped under <c>/api/orders</c>.
/// </summary>
[ApiRouteGroup("api/orders", Tag = "Orders")]
public sealed class OrdersModule : IModule
{
    /// <inheritdoc/>
    public string Name => "Orders";

    /// <inheritdoc/>
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        // Fulfillment reads orders through this contract; the aggregate and repository stay private to Orders.
        services.AddScoped<IOrderFulfillmentLookup, OrderFulfillmentLookup>();
        // The assistant only needs read access; it is a separate contract so it can never mutate orders.
        services.AddScoped<IOrderAssistantLookup, OrderAssistantLookup>();
        services.AddScoped<IValidator<PlaceOrderCommand>, PlaceOrderValidator>();
    }
}
