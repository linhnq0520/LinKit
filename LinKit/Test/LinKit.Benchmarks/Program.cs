using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LinKit.Caching;
using LinKit.Core.Messaging;
using LinKit.Json;

// Dependency-free micro-benchmark harness. Unlike a test it reports throughput and allocation per operation, so a
// change can be compared before/after without adding BenchmarkDotNet to the repository.
//
//   dotnet run -c Release --project LinKit/Test/LinKit.Benchmarks
//
// It is intentionally not a test project: CI runs it only when asked, so timing noise never fails a build.

Console.WriteLine("LinKit micro-benchmarks (net10.0)\n");

using JsonDocument document = JsonDocument.Parse("""{"a":{"b":[1,2,3],"c":"value"}}""");
Benchmark("JsonPath lookup (cached path)", 200_000, () =>
{
    _ = document.RootElement.GetValueByPath<int>("$.a.b[1]");
});

Benchmark("JsonPath parse (cache hit)", 500_000, () => _ = JsonPath.Parse("$.a.b[1]"));

InMemoryCacheProvider cache = new();
SyncColdVoid(cache.SetAsync("hit", new Payload("value"), TimeSpan.FromMinutes(1)));
Benchmark("InMemoryCache GetAsync (hit)", 200_000, () =>
{
    _ = SyncCold(cache.GetAsync<Payload>("hit"));
});
Benchmark("InMemoryCache SetAsync", 100_000, () =>
{
    SyncColdVoid(cache.SetAsync("write", new Payload("value"), TimeSpan.FromMinutes(1)));
});

// The steady-state path above never fills the cache. This one crosses capacity on every write, exercising the
// bounded expired scan and sample-based LRU eviction instead of only the dictionary insert.
InMemoryCacheProvider evictionCache = new(maxCapacity: 256);
int evictionKey = 0;
Benchmark("InMemoryCache SetAsync (unique keys, eviction)", 50_000, () =>
{
    int key = Interlocked.Increment(ref evictionKey);
    SyncColdVoid(evictionCache.SetAsync($"evict-{key}", new Payload("value")));
});

const string payload = """{"orderId":"0123456789abcdef","quantity":2,"notes":"a moderately sized message body"}""";
Benchmark("Outbox handoff: UTF8 bytes", 200_000, () => _ = Encoding.UTF8.GetBytes(payload));
Benchmark("Outbox handoff: parse + reserialize", 100_000, () =>
{
    using JsonDocument document = JsonDocument.Parse(payload);
    _ = LinKitMessageJson.SerializeToUtf8Bytes(document.RootElement);
});

Benchmark("MessageHeaders create + 3 sets", 200_000, () =>
{
    MessageHeaders headers = new()
    {
        MessageType = "Orders.Created",
        CorrelationId = "c-1",
        TenantId = "tenant-a",
    };
    _ = headers.Count;
});

return 0;

static T SyncCold<T>(ValueTask<T> task) =>
    task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();

static void SyncColdVoid(ValueTask task)
{
    if (!task.IsCompletedSuccessfully)
        task.AsTask().GetAwaiter().GetResult();
}

static void Benchmark(string name, int iterations, Action action)
{
    for (int i = 0; i < Math.Min(iterations / 10, 2_000); i++)
        action();

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
    Stopwatch stopwatch = Stopwatch.StartNew();
    for (int i = 0; i < iterations; i++)
        action();
    stopwatch.Stop();
    long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

    double nsPerOperation = stopwatch.Elapsed.TotalNanoseconds / iterations;
    double bytesPerOperation = (double)allocated / iterations;

    Console.WriteLine(
        $"{name,-42} {nsPerOperation,10:N0} ns/op {bytesPerOperation,9:N1} B/op"
    );
}

internal sealed record Payload(string Value);
