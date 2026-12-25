using LinKit.Data;
using LinKit.Data.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LinKit.Messaging.Tests;

public sealed class MigrationRunnerTests
{
    [Fact]
    public async Task RunPendingAsyncAppliesInNaturalOrderRecordsHistoryAndReportsStatus()
    {
        string connectionString = $"Data Source=migrations-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using SqliteConnection anchor = new(connectionString);
        await anchor.OpenAsync();
        await using (SqliteCommand create = anchor.CreateCommand())
        {
            create.CommandText = "CREATE TABLE migration_probe (Id TEXT PRIMARY KEY, Value TEXT NOT NULL);";
            await create.ExecuteNonQueryAsync();
        }

        var registry = new ProbeMigrationRegistry(
            new MigrationDescriptor("2", "second", typeof(ProbeMigration), _ => new ProbeMigration("2")),
            new MigrationDescriptor("10", "tenth", typeof(ProbeMigration), _ => new ProbeMigration("10"))
        );
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        var runner = new MigrationRunner(
            new DelegateDbConnectionFactory(DatabaseDialect.Sqlite, () => new SqliteConnection(connectionString)),
            registry,
            services
        );

        IReadOnlyList<MigrationStatus> before = await runner.GetStatusAsync();
        Assert.Equal(["2", "10"], before.Select(item => item.Version).ToArray());
        Assert.All(before, item => Assert.False(item.IsApplied));

        MigrationRunResult firstRun = await runner.RunPendingAsync();
        Assert.Equal(2, firstRun.AppliedCount);
        Assert.All(firstRun.Migrations, item => Assert.True(item.IsApplied));
        Assert.All(firstRun.Migrations, item => Assert.NotNull(item.AppliedAt));
        Assert.All(firstRun.Migrations, item => Assert.True(item.ExecutionTimeMs >= 0));

        await using (SqliteCommand query = anchor.CreateCommand())
        {
            query.CommandText = "SELECT Id FROM migration_probe ORDER BY rowid;";
            var values = new List<string>();
            await using SqliteDataReader reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync()) values.Add(reader.GetString(0));
            Assert.Equal(["2", "10"], values);
        }

        await using (SqliteCommand history = anchor.CreateCommand())
        {
            history.CommandText = "SELECT COUNT(*) FROM __linkit_migrations;";
            Assert.Equal(2L, Convert.ToInt64(await history.ExecuteScalarAsync()));
        }

        MigrationRunResult secondRun = await runner.RunPendingAsync();
        Assert.Equal(0, secondRun.AppliedCount);
        Assert.All(secondRun.Migrations, item => Assert.True(item.IsApplied));
    }

    private sealed class ProbeMigration(string version) : IMigration
    {
        public async Task UpAsync(IMigrationContext context, CancellationToken ct = default)
        {
            await context.ExecuteSqlAsync(
                "INSERT INTO migration_probe (Id, Value) VALUES (@id, @value);",
                new Dictionary<string, object?> { ["id"] = version, ["value"] = $"applied-{version}" },
                ct
            );
        }
    }

    private sealed class ProbeMigrationRegistry(params MigrationDescriptor[] descriptors) : IMigrationRegistry
    {
        public IReadOnlyList<MigrationDescriptor> GetMigrations() => descriptors;
    }
}
