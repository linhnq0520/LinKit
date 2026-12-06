using CommerceSample.BuildingBlocks.Modules;
using CommerceSample.Modules.Catalog.Contracts;
using CommerceSample.Modules.Catalog.Features;
using LinKit.Core.Endpoints;
using LinKit.Core.Validation;
using LinKit.Data;
using LinKit.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CommerceSample.Modules.Catalog;

/// <summary>
/// Catalog module: owns the product aggregate, its endpoints, its cache and its data migration. The class-level
/// <see cref="ApiRouteGroupAttribute"/> scopes every endpoint declared below <c>CommerceSample.Modules.Catalog</c>
/// to <c>/api/catalog</c> with the Catalog tag.
/// </summary>
[ApiRouteGroup("api/catalog", Tag = "Catalog")]
public sealed class CatalogModule : IModule
{
    /// <inheritdoc/>
    public string Name => "Catalog";

    /// <inheritdoc/>
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        // Only the contract is visible to other modules; the implementation stays internal to this module.
        services.AddScoped<IProductCatalog, ProductCatalog>();

        // Validators are resolved by the validation pipeline behavior through IEnumerable<IValidator<T>>.
        services.AddScoped<IValidator<CreateProductCommand>, CreateProductValidator>();
    }
}
