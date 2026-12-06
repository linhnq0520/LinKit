using CommerceSample.Modules.Catalog.Contracts;
using CommerceSample.Modules.Catalog.Domain;
using LinKit.Caching;
using LinKit.Data;
using LinKit.Tenancy;
using Microsoft.Extensions.Logging;

namespace CommerceSample.Modules.Catalog;

/// <summary>
/// <see cref="IProductCatalog"/> implementation over the tenant-aware typed repository. Every method joins the
/// caller's scoped <see cref="DataSession"/>, which is what makes a cross-module call transactional without either
/// module handing its entity to the other.
/// </summary>
internal sealed class ProductCatalog(
    ProductTypedRepository products,
    ICacheProvider cache,
    ITenantContext tenant
) : IProductCatalog
{
    public async Task<ProductSnapshot?> FindAsync(
        Guid productId,
        CancellationToken cancellationToken = default
    )
    {
        Product? product = await products.FindAsync(productId, cancellationToken);
        return product is null
            ? null
            : new ProductSnapshot(product.Id, product.Name, product.Price, product.Stock);
    }

    public async Task<IReadOnlyList<ProductSnapshot>> ListAsync(
        int skip,
        int take,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);

        List<Product> items = await products.ListAsync(skip, take, cancellationToken);
        return items.Select(product => new ProductSnapshot(
                product.Id,
                product.Name,
                product.Price,
                product.Stock
            ))
            .ToArray();
    }

    public async Task<IReadOnlyList<ProductSnapshot>> SearchAsync(
        string term,
        int take,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(term))
            return [];

        string needle = term.Trim().ToLowerInvariant();
        List<Product> items = await products
            .Query()
            .Where(product =>
                Sql.Lower(product.Name).Contains(needle)
            )
            .OrderBy(product => product.Name)
            .Take(Math.Clamp(take, 1, 50))
            .ToListAsync(cancellationToken);

        return items.Select(product => new ProductSnapshot(
                product.Id,
                product.Name,
                product.Price,
                product.Stock
            ))
            .ToArray();
    }

    public async Task<StockReservationResult> ReserveAsync(
        Guid productId,
        int quantity,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);

        Product? product = await products.FindAsync(productId, cancellationToken);
        if (product is null)
            return new StockReservationResult(StockReservationStatus.ProductNotFound);

        if (product.Stock < quantity)
            return new StockReservationResult(
                StockReservationStatus.InsufficientStock,
                product.Name,
                product.Price,
                product.Stock
            );

        product.Stock -= quantity;
        await products.UpdateAsync(product, cancellationToken);
        await InvalidateAsync(productId, cancellationToken);

        return new StockReservationResult(
            StockReservationStatus.Reserved,
            product.Name,
            product.Price,
            product.Stock
        );
    }

    public async Task ReleaseAsync(
        Guid productId,
        int quantity,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);

        Product? product = await products.FindAsync(productId, cancellationToken);
        if (product is null)
            return;

        product.Stock += quantity;
        await products.UpdateAsync(product, cancellationToken);
        await InvalidateAsync(productId, cancellationToken);
    }

    private async Task InvalidateAsync(Guid productId, CancellationToken cancellationToken = default) =>
        await cache.RemoveAsync(ProductCacheKeys.ById(TenantId(), productId), cancellationToken);

    private string TenantId() =>
        tenant.TenantId
        ?? throw new InvalidOperationException(
            "A tenant scope is required to read or write catalog data."
        );
}

/// <summary>Cache keys are a Catalog implementation detail; no other module builds them.</summary>
internal static class ProductCacheKeys
{
    public static string ById(string tenantId, Guid productId) =>
        $"catalog:products:{tenantId}:{productId:N}";
}
