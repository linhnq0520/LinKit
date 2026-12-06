using CommerceSample.Modules.Catalog.Domain;
using LinKit.Caching;
using CommerceSample.Modules.Catalog;
using LinKit.Core.Cqrs;
using LinKit.Core.Endpoints;
using LinKit.Core.Results;
using LinKit.Data;
using LinKit.Tenancy;

namespace CommerceSample.Modules.Catalog.Features;

/// <summary>Reads one product, serving it from the hybrid cache when possible.</summary>
[HttpGet("products/{id:guid}", Summary = "Get a product by id")]
public sealed record GetProductQuery(Guid Id) : IQuery<Result<ProductDto>>;

public sealed class GetProductHandler(
    ProductTypedRepository products,
    ICacheProvider cache,
    ITenantContext tenant
) : IQueryHandler<GetProductQuery, Result<ProductDto>>
{
    public async Task<Result<ProductDto>> HandleAsync(
        GetProductQuery request,
        CancellationToken cancellationToken = default
    )
    {
        string tenantId =
            tenant.TenantId
            ?? throw new InvalidOperationException(
                "A tenant scope is required to read catalog data."
            );
        string cacheKey = ProductCacheKeys.ById(tenantId, request.Id);

        var (found, cached) = await cache.TryGetAsync<ProductDto>(cacheKey, cancellationToken);
        if (found && cached is not null)
            return cached;

        Product? product = await products.FindAsync(request.Id, cancellationToken);
        if (product is null)
            return Result<ProductDto>.NotFound($"Product {request.Id} was not found.");

        var dto = new ProductDto(
            product.Id,
            product.Name,
            product.Price,
            product.Stock,
            product.CreatedAtUtc
        );

        // A not-found result is intentionally not cached so a newly created product is visible immediately.
        await cache.SetAsync(
            cacheKey,
            dto,
            TimeSpan.FromMinutes(5),
            cancellationToken: cancellationToken
        );
        return dto;
    }
}

/// <summary>Lists products of the current tenant with paging.</summary>
[HttpGet("products", Summary = "List products")]
public sealed record ListProductsQuery(int Page = 1, int Size = 20)
    : IQuery<Result<PagedResult<ProductDto>>>;

public sealed class ListProductsHandler(ProductTypedRepository products)
    : IQueryHandler<ListProductsQuery, Result<PagedResult<ProductDto>>>
{
    public async Task<Result<PagedResult<ProductDto>>> HandleAsync(
        ListProductsQuery request,
        CancellationToken cancellationToken = default
    )
    {
        int page = Math.Max(1, request.Page);
        int size = Math.Clamp(request.Size, 1, 100);

        PagedResult<Product> result = await products
            .Query()
            .OrderBy(table => table.Name)
            .ToPagedListAsync(page, size, cancellationToken);

        return new PagedResult<ProductDto>
        {
            Items = result.Items.Select(product => new ProductDto(
                    product.Id,
                    product.Name,
                    product.Price,
                    product.Stock,
                    product.CreatedAtUtc
                ))
                .ToArray(),
            TotalCount = result.TotalCount,
            PageNumber = result.PageNumber,
            PageSize = result.PageSize,
        };
    }
}
