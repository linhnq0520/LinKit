using LinKit.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Optimistic concurrency must work for every numeric token type, not only <see cref="long"/>; the SQL parameter is
/// always numeric, so the repository converts the boxed value instead of casting it.
/// </summary>
public sealed class VersionedRepositoryTests
{
    [Fact]
    public async Task IntConcurrencyTokenIsBumpedAndDetectsAStaleWriter()
    {
        string connectionString =
            $"Data Source=versioned-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync();
        await using (var schema = anchor.CreateCommand())
        {
            schema.CommandText = """
                CREATE TABLE versioned_widgets (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Name TEXT NOT NULL,
                    Version INTEGER NOT NULL
                );
                """;
            await schema.ExecuteNonQueryAsync();
        }

        await using var session = new DataSession(
            () => new SqliteConnection(connectionString),
            new SqlDialect(DatabaseKind.Sqlite)
        );
        var widgets = new VersionedWidgetTypedRepository(session);

        var widget = new VersionedWidget { Id = Guid.NewGuid(), Name = "A" };
        await widgets.InsertAsync(widget);
        Assert.Equal(1, widget.Version);

        widget.Name = "B";
        await widgets.UpdateAsync(widget);
        Assert.Equal(2, widget.Version);

        // A writer that kept the first version must lose the race.
        await using var stale = new DataSession(
            () => new SqliteConnection(connectionString),
            new SqlDialect(DatabaseKind.Sqlite)
        );
        var staleWidget = await new VersionedWidgetTypedRepository(stale).FindAsync(widget.Id);
        Assert.NotNull(staleWidget);
        staleWidget!.Name = "C";
        staleWidget.Version = 1;

        await Assert.ThrowsAsync<DataConcurrencyException>(() =>
            new VersionedWidgetTypedRepository(stale).UpdateAsync(staleWidget)
        );
    }
}
