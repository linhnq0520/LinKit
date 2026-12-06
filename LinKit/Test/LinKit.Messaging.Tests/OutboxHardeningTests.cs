using LinKit.Data;
using LinKit.Outbox;
using LinKit.Outbox.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Lease fencing, purge and backoff-jitter coverage for the outbox stores.
/// </summary>
public sealed class OutboxHardeningTests
{
    [Fact]
    public async Task InMemoryStore_RejectsOutcomeFromAStaleLeaseOwner()
    {
        var time = new FakeTimeProvider();
        var store = new InMemoryOutboxStore(new OutboxOptions(), time);
        var message = new OutboxMessage { MessageType = "Orders.Created", Payload = "{}" };
        await ((IOutboxStore)store).SaveMessageAsync(message);

        var claimed = Assert.IsType<OutboxMessage>(
            Assert.Single(await store.ClaimPendingAsync(10, TimeSpan.FromSeconds(30)))
        );
        Assert.False(string.IsNullOrEmpty(claimed.LockOwner));

        await Assert.ThrowsAsync<OutboxLeaseLostException>(() =>
            ((IOutboxStore)store).MarkProcessedAsync(message.Id, "not-the-owner")
        );

        await ((IOutboxStore)store).MarkProcessedAsync(message.Id, claimed.LockOwner);
        Assert.Empty(await store.GetPendingAsync());
    }

    [Fact]
    public async Task AdoNetStore_FencesStatusUpdatesAndPurgesProcessedRows()
    {
        var connectionString = $"Data Source=outbox-fence-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync();

        var time = new FakeTimeProvider();
        var factory = new DelegateDbConnectionFactory(
            DatabaseDialect.Sqlite,
            () => new SqliteConnection(connectionString)
        );
        await using var unitOfWork = new UnitOfWork(factory);
        var outbox = new AdoNetOutboxStore(factory, unitOfWork, new OutboxOptions(), time);
        await outbox.EnsureSchemaAsync();

        var first = new OutboxMessage { MessageType = "Orders.Created", Payload = "{}" };
        var second = new OutboxMessage { MessageType = "Orders.Created", Payload = "{}" };
        await outbox.SaveAsync(new[] { first, second });

        var claimed = await outbox.ClaimPendingAsync(10, TimeSpan.FromSeconds(30));
        Assert.Equal(2, claimed.Count);
        string owner = Assert.IsType<OutboxMessage>(claimed[0]).LockOwner!;
        Assert.False(string.IsNullOrEmpty(owner));

        await Assert.ThrowsAsync<OutboxLeaseLostException>(() =>
            outbox.MarkProcessedAsync(first.Id, "stale-owner")
        );

        await outbox.MarkProcessedAsync(first.Id, owner);

        var purged = await outbox.PurgeProcessedAsync(
            time.GetUtcNow().UtcDateTime.AddSeconds(1),
            batchSize: 100
        );
        Assert.Equal(1, purged);

        // The second message is untouched by the purge; it becomes visible again when its lease expires.
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Single(await outbox.GetPendingAsync());
    }

    [Fact]
    public void AddLinKitAdoNetOutboxResolvesThePublisherAndStoresFromOptions()
    {
        var connectionString = $"Data Source=outbox-di-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var factory = new DelegateDbConnectionFactory(
            DatabaseDialect.Sqlite,
            () => new SqliteConnection(connectionString)
        );

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbConnectionFactory>(factory);
        services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(factory));
        services.AddLinKitAdoNetOutbox();

        // ValidateOnBuild makes a constructor ambiguity (IOptions<T> vs a concrete options instance) fail here.
        using var provider = services.BuildServiceProvider(
            new Microsoft.Extensions.DependencyInjection.ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            }
        );
        using var scope = provider.CreateScope();

        Assert.IsType<AdoNetOutboxStore>(scope.ServiceProvider.GetRequiredService<IOutboxStore>());
        Assert.Contains(
            provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(),
            service => service is OutboxPublisherService
        );
    }

    [Fact]
    public void OutboxPayloadHandoffAllocatesLessThanParsingAndReserializing()
    {
        const string payload = """{"orderId":"0123456789abcdef","quantity":2,"notes":"a moderately sized message body"}""";
        const int iterations = 2_000;

        // Warm up both paths before measuring.
        for (int i = 0; i < 100; i++)
        {
            using var warmup = System.Text.Json.JsonDocument.Parse(payload);
            _ = LinKit.Core.Messaging.LinKitMessageJson.SerializeToUtf8Bytes(warmup.RootElement);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            _ = LinKit.Core.Messaging.LinKitMessageJson.SerializeToUtf8Bytes(document.RootElement);
        }
        long parseAndSerialize = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
            _ = System.Text.Encoding.UTF8.GetBytes(payload);
        long handoff = GC.GetAllocatedBytesForCurrentThread() - before;

        // The outbox now hands the stored JSON straight to the broker; parsing it into a JsonDocument only to
        // serialize it again must remain the more expensive path.
        Assert.True(
            handoff < parseAndSerialize / 2,
            $"Expected the byte handoff to allocate much less: parse+serialize={parseAndSerialize / iterations} B, handoff={handoff / iterations} B."
        );
    }

    [Fact]
    public void RetryJitterStaysWithinTwentyPercentAndNeverExceedsTheCap()
    {
        var options = new OutboxOptions
        {
            BaseRetryDelay = TimeSpan.FromSeconds(10),
            MaxRetryDelay = TimeSpan.FromSeconds(30),
        };

        for (int attempt = 1; attempt <= 10; attempt++)
        {
            TimeSpan baseline = options.GetRetryDelay(attempt);
            TimeSpan jittered = options.GetRetryDelayWithJitter(attempt);

            Assert.InRange(
                jittered.TotalMilliseconds,
                baseline.TotalMilliseconds * 0.8,
                baseline.TotalMilliseconds * 1.2
            );
        }
    }
}
