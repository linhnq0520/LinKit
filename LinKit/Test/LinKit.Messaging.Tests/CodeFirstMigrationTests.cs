using LinKit.Data;
using LinKit.Data.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Code-first data migrations: the repository handed to a migration must join the migration transaction, apply the
/// requested tenant and write the tenant column automatically on insert.
/// </summary>
public sealed class CodeFirstMigrationTests
{
    private const string Schema = """
        CREATE TABLE tenant_widgets (
            Id TEXT NOT NULL PRIMARY KEY,
            Name TEXT NOT NULL,
            Version INTEGER NOT NULL,
            TenantId TEXT NOT NULL
        );
        """;

    [Fact]
    public async Task GeneratedSafeRepositoryEnforcesTenantAndConcurrencyForTheDefaultInterface()
    {
        string connectionString =
            $"Data Source=safe-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync();
        await using (var command = anchor.CreateCommand())
        {
            command.CommandText = Schema;
            await command.ExecuteNonQueryAsync();
        }

        await using var tenantA = new DataSession(
            () => new SqliteConnection(connectionString),
            new SqlDialect(DatabaseKind.Sqlite),
            tenantId: "tenant-a"
        );
        await using var tenantB = new DataSession(
            () => new SqliteConnection(connectionString),
            new SqlDialect(DatabaseKind.Sqlite),
            tenantId: "tenant-b"
        );

        var widgetA = new TenantWidget { Id = Guid.NewGuid(), Name = "A" };
        var widgetB = new TenantWidget { Id = Guid.NewGuid(), Name = "B" };
        await new TenantWidgetTypedRepository(tenantA).InsertAsync(widgetA);
        await new TenantWidgetTypedRepository(tenantB).InsertAsync(widgetB);

        var safe = new TenantWidgetSafeRepository(new TenantWidgetTypedRepository(tenantA));
        Assert.NotNull(await safe.GetByIdAsync(widgetA.Id));
        Assert.Null(await safe.GetByIdAsync(widgetB.Id));
        Assert.Single(await safe.ListAsync());

        // Escape hatches intentionally throw rather than silently bypassing tenant predicates.
        Assert.Throws<NotSupportedException>(() => safe.Query());

        TenantWidget? loaded = await safe.GetByIdAsync(widgetA.Id);
        Assert.NotNull(loaded);
        loaded!.Name = "A2";
        await safe.UpdateAsync(loaded);

        loaded.Version = 1;
        loaded.Name = "stale";
        await Assert.ThrowsAsync<DataConcurrencyException>(() => safe.UpdateAsync(loaded));
    }

    [Fact]
    public async Task GetMigrationRepositoryJoinsTheMigrationTransactionAndTenant()
    {
        string connectionString =
            $"Data Source=code-first-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync();
        await using (var command = anchor.CreateCommand())
        {
            command.CommandText = Schema;
            await command.ExecuteNonQueryAsync();
        }

        await using var transaction = await anchor.BeginTransactionAsync();
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<EntityMap<TenantWidget, Guid>>(TenantWidgetMap.Instance)
            .BuildServiceProvider();

        var context = new MigrationContext(
            anchor,
            transaction,
            DatabaseDialect.Sqlite,
            services
        );

        Repository<TenantWidget, Guid> tenantA = context.GetMigrationRepository<TenantWidget, Guid>(
            "tenant-a"
        );
        var widget = new TenantWidget { Id = Guid.NewGuid(), Name = "Keyboard" };
        await tenantA.InsertAsync(widget);

        // The tenant column is filled from the session, not from the caller.
        Assert.Equal("tenant-a", widget.TenantId);
        Assert.NotNull(await tenantA.FindAsync(widget.Id));

        Repository<TenantWidget, Guid> tenantB = context.GetMigrationRepository<TenantWidget, Guid>(
            "tenant-b"
        );
        Assert.Null(await tenantB.FindAsync(widget.Id));

        // The write participates in the migration transaction: a rollback removes it.
        await transaction.RollbackAsync();

        await using var count = anchor.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM tenant_widgets";
        Assert.Equal(0L, Convert.ToInt64(await count.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task GetMigrationRepositoryRejectsAnEntityWithoutAGeneratedMap()
    {
        await using var anchor = new SqliteConnection("Data Source=:memory:");
        await anchor.OpenAsync();

        var context = new MigrationContext(
            anchor,
            null,
            DatabaseDialect.Sqlite,
            new ServiceCollection().BuildServiceProvider()
        );

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = context.GetMigrationRepository<TenantWidget, Guid>("tenant-a");
        });
    }
}
