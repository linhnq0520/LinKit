using LinKit.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Batching and identity-assignment regressions for the data layer.
/// </summary>
public sealed class DataHardeningTests
{
    private const string Schema = """
        CREATE TABLE typed_query_products (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Name TEXT NOT NULL,
            CategoryId INTEGER NULL,
            Price NUMERIC NOT NULL,
            Tags TEXT NULL,
            Notes TEXT NULL,
            DeletedAt TEXT NULL
        );
        """;

    [Theory]
    [InlineData(DatabaseKind.Sqlite)]
    [InlineData(DatabaseKind.SqlServer)]
    [InlineData(DatabaseKind.PostgreSql)]
    [InlineData(DatabaseKind.MySql)]
    [InlineData(DatabaseKind.Oracle)]
    public void MaxInItemsAlwaysFitsTheParameterLimit(DatabaseKind kind)
    {
        var dialect = new SqlDialect(kind);

        Assert.InRange(dialect.MaxInItems, 1, dialect.MaxParameters);
    }

    [Fact]
    public async Task FindManyAsyncSplitsKeysIntoProviderSizedChunks()
    {
        await using var harness = await Harness.CreateAsync();
        var ids = new List<int>();
        for (int i = 0; i < 300; i++)
        {
            var product = new TypedQueryProduct { Name = $"P{i}", Price = i };
            await harness.Products.InsertAsync(product);
            ids.Add(product.Id);
        }

        // 1200 keys is above SQLite's 999-parameter limit; without chunking the statement would throw.
        var found = await harness.Products.FindManyAsync(ids.Concat(ids).Concat(ids).Concat(ids));

        Assert.Equal(300, found.Count);
    }

    [Fact]
    public async Task DeleteRangeAsyncIgnoresDuplicateKeys()
    {
        await using var harness = await Harness.CreateAsync();
        var first = new TypedQueryProduct { Name = "A", Price = 1 };
        var second = new TypedQueryProduct { Name = "B", Price = 2 };
        await harness.Products.InsertRangeAsync([first, second]);

        await harness.Products.DeleteRangeAsync([first.Id, first.Id, second.Id]);

        Assert.Empty(await harness.Products.ListAsync());
    }

    [Fact]
    public async Task InsertRangeAsyncAssignsEachEntityItsOwnIdentity()
    {
        await using var harness = await Harness.CreateAsync();
        var products = Enumerable
            .Range(0, 50)
            .Select(i => new TypedQueryProduct { Name = $"P{i}", Price = i })
            .ToList();

        await harness.Products.InsertRangeAsync(products);

        Assert.Equal(50, products.Select(p => p.Id).Distinct().Count());
        Assert.DoesNotContain(products, p => p.Id == 0);
    }

    [Fact]
    public void PostgreSqlBindingNormalisesDateTimeKindWithoutShiftingTheValue()
    {
        var dialect = new SqlDialect(DatabaseKind.PostgreSql);
        var value = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        using var command = new Npgsql.NpgsqlCommand();
        var parameter = dialect.Bind(command, 0, value);

        var bound = Assert.IsType<DateTime>(parameter.Value);
        Assert.Equal(DateTimeKind.Unspecified, bound.Kind);
        Assert.Equal(value.Ticks, bound.Ticks);
    }

    private sealed class Harness(SqliteConnection anchor, DataSession session) : IAsyncDisposable
    {
        public TypedQueryProductTypedRepository Products { get; } = new(session);

        public static async Task<Harness> CreateAsync()
        {
            var connectionString =
                $"Data Source=data-hardening-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var anchor = new SqliteConnection(connectionString);
            await anchor.OpenAsync();

            await using (var command = anchor.CreateCommand())
            {
                command.CommandText = Schema;
                await command.ExecuteNonQueryAsync();
            }

            var session = new DataSession(
                () => new SqliteConnection(connectionString),
                new SqlDialect(DatabaseKind.Sqlite)
            );

            return new Harness(anchor, session);
        }

        public async ValueTask DisposeAsync()
        {
            await session.DisposeAsync();
            await anchor.DisposeAsync();
        }
    }
}
