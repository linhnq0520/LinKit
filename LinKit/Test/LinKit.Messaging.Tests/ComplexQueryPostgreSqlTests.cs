using LinKit.Data;
using Npgsql;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Real PostgreSQL coverage for multi-table LINQ: four joined tables, tenant filters on every joined table, grouping,
/// HAVING, a correlated EXISTS and a LEFT JOIN with an empty side.
/// </summary>
public sealed class ComplexQueryPostgreSqlTests
{
    private const string Schema = """
        DROP TABLE IF EXISTS "query_report_lines";
        DROP TABLE IF EXISTS "query_report_orders";
        DROP TABLE IF EXISTS "query_report_products";
        DROP TABLE IF EXISTS "query_report_customers";

        CREATE TABLE "query_report_customers" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "Name" text NOT NULL,
            "Region" text NOT NULL,
            "TenantId" text NOT NULL
        );
        CREATE TABLE "query_report_products" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "Name" text NOT NULL,
            "Category" text NOT NULL,
            "Price" numeric NOT NULL
        );
        CREATE TABLE "query_report_orders" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "CustomerId" uuid NOT NULL,
            "Status" text NOT NULL,
            "CreatedAtUtc" timestamp NOT NULL,
            "TenantId" text NOT NULL
        );
        CREATE TABLE "query_report_lines" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "OrderId" uuid NOT NULL,
            "ProductId" uuid NOT NULL,
            "Quantity" integer NOT NULL,
            "Total" numeric NOT NULL,
            "TenantId" text NOT NULL
        );
        """;

    [ProviderFact("LINKIT_TEST_POSTGRES")]
    public Task FourTableJoinGroupsFiltersAndStaysInsideTheTenant() =>
        RunAsync(Environment.GetEnvironmentVariable("LINKIT_TEST_POSTGRES")!);

    private static async Task RunAsync(string connectionString)
    {
        await using var anchor = new DataSession(
            () => new NpgsqlConnection(connectionString),
            new SqlDialect(DatabaseKind.PostgreSql),
            tenantId: "tenant-a"
        );
        await anchor.ExecuteSqlAsync(Schema);

        try
        {
            var customersA = new ReportCustomerTypedRepository(anchor);
            var ordersA = new ReportOrderTypedRepository(anchor);
            var linesA = new ReportOrderLineTypedRepository(anchor);
            var products = new ReportProductTypedRepository(anchor);

            await customersA.InsertAsync(new ReportCustomer
            {
                Id = CustomerNorth,
                Name = "North Buyer",
                Region = "North",
            });
            await customersA.InsertAsync(new ReportCustomer
            {
                Id = CustomerNoOrders,
                Name = "No Orders",
                Region = "South",
            });
            await customersA.InsertAsync(new ReportCustomer
            {
                Id = CustomerOpenOrder,
                Name = "Open Buyer",
                Region = "East",
            });

            await products.InsertAsync(new ReportProduct
            {
                Id = BookA,
                Name = "Book A",
                Category = "Books",
                Price = 30m,
            });
            await products.InsertAsync(new ReportProduct
            {
                Id = BookB,
                Name = "Book B",
                Category = "Books",
                Price = 40m,
            });
            await products.InsertAsync(new ReportProduct
            {
                Id = Cable,
                Name = "Cable",
                Category = "Electronics",
                Price = 15m,
            });

            await ordersA.InsertAsync(new ReportOrder
            {
                Id = OrderOne,
                CustomerId = CustomerNorth,
                Status = "Paid",
                CreatedAtUtc = Since.AddDays(1),
            });
            await ordersA.InsertAsync(new ReportOrder
            {
                Id = OrderTwo,
                CustomerId = CustomerNorth,
                Status = "Paid",
                CreatedAtUtc = Since.AddDays(2),
            });
            await ordersA.InsertAsync(new ReportOrder
            {
                Id = OrderOpen,
                CustomerId = CustomerOpenOrder,
                Status = "Open",
                CreatedAtUtc = Since.AddDays(3),
            });

            await linesA.InsertAsync(new ReportOrderLine
            {
                Id = Guid.NewGuid(),
                OrderId = OrderOne,
                ProductId = BookA,
                Quantity = 1,
                Total = 30m,
            });
            await linesA.InsertAsync(new ReportOrderLine
            {
                Id = Guid.NewGuid(),
                OrderId = OrderOne,
                ProductId = BookB,
                Quantity = 2,
                Total = 80m,
            });
            await linesA.InsertAsync(new ReportOrderLine
            {
                Id = Guid.NewGuid(),
                OrderId = OrderOne,
                ProductId = Cable,
                Quantity = 1,
                Total = 15m,
            });
            await linesA.InsertAsync(new ReportOrderLine
            {
                Id = Guid.NewGuid(),
                OrderId = OrderTwo,
                ProductId = BookA,
                Quantity = 1,
                Total = 30m,
            });

            // Same product, different tenant: the joined order/line must never appear in the report.
            await using (var tenantB = new DataSession(
                () => new NpgsqlConnection(connectionString),
                new SqlDialect(DatabaseKind.PostgreSql),
                tenantId: "tenant-b"
            ))
            {
                await new ReportCustomerTypedRepository(tenantB).InsertAsync(new ReportCustomer
                {
                    Id = CustomerOtherTenant,
                    Name = "Other Tenant",
                    Region = "South",
                });
                await new ReportOrderTypedRepository(tenantB).InsertAsync(new ReportOrder
                {
                    Id = OrderOtherTenant,
                    CustomerId = CustomerOtherTenant,
                    Status = "Paid",
                    CreatedAtUtc = Since.AddDays(1),
                });
                await new ReportOrderLineTypedRepository(tenantB).InsertAsync(new ReportOrderLine
                {
                    Id = Guid.NewGuid(),
                    OrderId = OrderOtherTenant,
                    ProductId = BookB,
                    Quantity = 5,
                    Total = 200m,
                });
            }

            var reportQuery = ordersA
                .Query()
                .InnerJoin(customersA, (order, customer) => order.CustomerId.Equal(customer.Id))
                .InnerJoin(linesA, (order, _, line) => order.Id.Equal(line.OrderId))
                .InnerJoin(products, (_, __, line, product) => line.ProductId.Equal(product.Id))
                .Where(
                    (order, _, __, product) =>
                        order.Status == "Paid"
                        & product.Category == "Books"
                        & order.CreatedAtUtc >= Since
                )
                .GroupBy((_, customer, __, product) => [customer.Region, product.Category])
                .Having((_, __, line, ___) => Sql.Sum(line.Total).GreaterThanOrEqual(100m))
                .Select(
                    (_, customer, line, product) =>
                        new Projection<RegionCategoryReport>(
                            [
                                customer.Region,
                                product.Category,
                                Sql.Count(),
                                Sql.Sum(line.Total),
                            ],
                            reader => new RegionCategoryReport(
                                DbValues.Read<string>(reader, 0),
                                DbValues.Read<string>(reader, 1),
                                DbValues.Read<long>(reader, 2),
                                DbValues.Read<decimal?>(reader, 3)
                            )
                        )
                )
                .OrderByDescending((_, __, line, ___) => Sql.Sum(line.Total));

            var command = reportQuery.AsQuery().ToCommand();
            Assert.Equal(3, Count(command.Sql, "INNER JOIN"));
            Assert.Contains("GROUP BY", command.Sql, StringComparison.Ordinal);
            Assert.Contains("HAVING", command.Sql, StringComparison.Ordinal);
            Assert.Contains("ORDER BY", command.Sql, StringComparison.Ordinal);
            // Tenant filters must be present for all three tenant-scoped joined tables.
            Assert.True(Count(command.Sql, "\"TenantId\" =") >= 3, command.Sql);

            var report = await reportQuery.ToListAsync();

            RegionCategoryReport row = Assert.Single(report);
            Assert.Equal("North", row.Region);
            Assert.Equal("Books", row.Category);
            Assert.Equal(3, row.LineCount);
            Assert.Equal(140m, row.Revenue);

            long ordersWithLargeLine = await ordersA
                .Query()
                .Where(order => order.Status == "Paid")
                .WhereExists(
                    linesA,
                    (order, line) => order.Id.Equal(line.OrderId) & line.Quantity >= 2
                )
                .CountAsync();
            Assert.Equal(1, ordersWithLargeLine);

            var customerCounts = await customersA
                .Query()
                .LeftJoin(ordersA, (customer, order) => customer.Id.Equal(order.CustomerId))
                .GroupBy((customer, _) => [customer.Name])
                .Select(
                    (customer, order) =>
                        new Projection<CustomerOrderCount>(
                            [customer.Name, Sql.Count(order.Id)],
                            reader => new CustomerOrderCount(
                                DbValues.Read<string>(reader, 0),
                                DbValues.Read<long>(reader, 1)
                            )
                        )
                )
                .OrderBy((customer, _) => customer.Name)
                .ToListAsync();

            Assert.True(
                customerCounts.Any(row => row.Name == "North Buyer" && row.Orders == 2),
                string.Join("; ", customerCounts)
            );
            Assert.True(
                customerCounts.Any(row => row.Name == "No Orders" && row.Orders == 0),
                string.Join("; ", customerCounts)
            );
            Assert.True(
                customerCounts.Any(row => row.Name == "Open Buyer" && row.Orders == 1),
                string.Join("; ", customerCounts)
            );
        }
        finally
        {
            await anchor.ExecuteSqlAsync(
                """
                DROP TABLE IF EXISTS "query_report_lines";
                DROP TABLE IF EXISTS "query_report_orders";
                DROP TABLE IF EXISTS "query_report_products";
                DROP TABLE IF EXISTS "query_report_customers";
                """
            );
        }
    }

    private static readonly DateTime Since = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid CustomerNorth = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid CustomerNoOrders = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid CustomerOpenOrder = new("44444444-4444-4444-4444-444444444444");
    private static readonly Guid CustomerOtherTenant = new("33333333-3333-3333-3333-333333333333");
    private static readonly Guid BookA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid BookB = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid Cable = new("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid OrderOne = new("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid OrderTwo = new("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
    private static readonly Guid OrderOpen = new("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private static readonly Guid OrderOtherTenant = new("99999999-9999-9999-9999-999999999999");

    /// <summary>Grouped report row.</summary>
    public sealed record RegionCategoryReport(
        string Region,
        string Category,
        long LineCount,
        decimal? Revenue
    );

    /// <summary>Customer order count from the left join.</summary>
    public sealed record CustomerOrderCount(string Name, long Orders);

    private static int Count(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
