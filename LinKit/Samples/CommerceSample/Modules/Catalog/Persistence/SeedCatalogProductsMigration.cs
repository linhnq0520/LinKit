using CommerceSample.Modules.Catalog.Domain;
using LinKit.Data;

namespace CommerceSample.Modules.Catalog.Persistence;

/// <summary>
/// Seeds the demo catalog through the code-first migration API instead of raw <c>INSERT</c> statements. The repository
/// is bound to the migration connection/transaction and to the <c>demo</c> tenant, so the same migration runs on
/// PostgreSQL, SQL Server, MySQL, SQLite and Oracle, and a failure rolls the seed back with the migration.
/// </summary>
/// <remarks>
/// Schema changes (DDL) still need SQL because every provider spells them differently; data migrations do not.
/// </remarks>
[Migration("2026.12.05.01", Description = "Seed demo catalog products")]
public sealed class SeedCatalogProductsMigration : IMigration
{
    private static readonly Guid KeyboardId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid DockId = new("22222222-2222-2222-2222-222222222222");

    public async Task UpAsync(IMigrationContext context, CancellationToken ct = default)
    {
        Repository<Product, Guid> products = context.GetMigrationRepository<Product, Guid>("demo");

        await SeedAsync(
            products,
            new Product
            {
                Id = KeyboardId,
                Name = "Mechanical Keyboard",
                Price = 129.00m,
                Stock = 25,
                CreatedAtUtc = DateTime.UtcNow,
            },
            ct
        );

        await SeedAsync(
            products,
            new Product
            {
                Id = DockId,
                Name = "USB-C Dock",
                Price = 89.50m,
                Stock = 40,
                CreatedAtUtc = DateTime.UtcNow,
            },
            ct
        );
    }

    public async Task DownAsync(IMigrationContext context, CancellationToken ct = default)
    {
        Repository<Product, Guid> products = context.GetMigrationRepository<Product, Guid>("demo");
        await products.DeleteAsync(KeyboardId, ct);
        await products.DeleteAsync(DockId, ct);
    }

    private static async Task SeedAsync(
        Repository<Product, Guid> products,
        Product product,
        CancellationToken ct
    )
    {
        // Idempotent by primary key. Migration history already prevents a second run; this also protects a database
        // that was restored from a partial backup.
        if (await products.FindAsync(product.Id, ct) is null)
            await products.InsertAsync(product, ct);
    }
}
