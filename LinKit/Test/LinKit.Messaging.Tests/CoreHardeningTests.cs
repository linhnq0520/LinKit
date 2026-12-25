using System.Globalization;
using LinKit.Caching;
using LinKit.Core.BackgroundJobs;
using LinKit.Core.Messaging;
using LinKit.Resilience;
using LinKit.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>
/// Regression tests for the hardening pass: culture-invariant schedules, cache hit semantics, breaker accounting,
/// tenant extraction and removable headers.
/// </summary>
public sealed class CoreHardeningTests
{
    // ---------------------------------------------------------------- Scheduler

    [Fact]
    public void Scheduler_ParsesTimeOfDayInvariantly()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            // A culture whose time separator is '.' used to make "08:00:00" unparsable.
            CultureInfo.CurrentCulture = new CultureInfo("fi-FI");

            var config = new JobConfig
            {
                Name = "daily",
                ScheduleType = ScheduleType.Daily,
                TimeOfDay = "08:00:00",
                UtcOffsetHours = 0,
            };

            TimeSpan delay = Scheduler.GetNextDelay(
                config,
                new DateTime(2026, 1, 1, 6, 0, 0, DateTimeKind.Utc)
            );

            Assert.Equal(TimeSpan.FromHours(2), delay);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("08:00:00:00")]
    [InlineData("not-a-time")]
    public void Scheduler_InvalidTimeOfDayFallsBackToRetryDelay(string timeOfDay)
    {
        var config = new JobConfig
        {
            Name = "daily",
            ScheduleType = ScheduleType.Daily,
            TimeOfDay = timeOfDay,
        };

        Assert.Equal(
            TimeSpan.FromMinutes(5),
            Scheduler.GetNextDelay(config, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        );
    }

    [Fact]
    public void Scheduler_DstFallBackSecondPassDoesNotBusyLoop()
    {
        // 2026-11-01 is US DST fall-back: 01:00..02:00 America/New_York repeats (EDT -04:00 then EST -05:00).
        // At 06:05 UTC it is 01:05 EST (second pass); a daily job scheduled for 01:30 must wait 25 minutes until
        // 06:30 UTC (01:30 EST) instead of picking the already-elapsed 05:30 UTC (01:30 EDT) and clamping to 100ms.
        var config = new JobConfig
        {
            Name = "dst-daily",
            ScheduleType = ScheduleType.Daily,
            TimeOfDay = "01:30:00",
            TimeZoneId = "America/New_York",
        };

        TimeSpan delay = Scheduler.GetNextDelay(
            config,
            new DateTime(2026, 11, 1, 6, 5, 0, DateTimeKind.Utc)
        );

        Assert.Equal(TimeSpan.FromMinutes(25), delay);
    }

    [Fact]
    public async Task Resilience_NegativeRetryAfterIsClampedToZero()
    {
        var time = new FakeTimeProvider();
        int attempts = 0;
        var options = new ResilienceOptions
        {
            MaxRetries = 1,
            RetryDelay = TimeSpan.FromMilliseconds(50),
            MaxRetryDelay = TimeSpan.FromSeconds(1),
            RetryAfter = _ => TimeSpan.FromSeconds(-5),
        };

        int result = await ResiliencePipeline.ExecuteAsync(
            "neg-retry-after-" + Guid.NewGuid().ToString("N"),
            _ =>
            {
                if (++attempts == 1)
                    throw new IOException("transient");
                return Task.FromResult(42);
            },
            options,
            timeProvider: time
        );

        Assert.Equal(42, result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Resilience_RetryDelayWithJitterNeverExceedsMaxRetryDelay()
    {
        var options = new ResilienceOptions
        {
            MaxRetries = 1,
            RetryDelay = TimeSpan.FromMilliseconds(20),
            MaxRetryDelay = TimeSpan.FromMilliseconds(20),
            Backoff = LinKit.Core.Resilience.BackoffType.Exponential,
        };

        for (int i = 0; i < 20; i++)
        {
            var time = new FakeTimeProvider();
            int attempts = 0;
            Task<int> run = ResiliencePipeline.ExecuteAsync(
                "cap-jitter-" + Guid.NewGuid().ToString("N"),
                _ =>
                {
                    if (++attempts == 1)
                        throw new IOException("transient");
                    return Task.FromResult(7);
                },
                options,
                timeProvider: time
            );

            // Advancing by exactly MaxRetryDelay must always release the retry timer.
            time.Advance(options.MaxRetryDelay);
            int value = await run;
            Assert.Equal(7, value);
            Assert.Equal(2, attempts);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    public void Scheduler_NonPositiveIntervalDoesNotSpin(double seconds)
    {
        var config = new JobConfig
        {
            Name = "interval",
            ScheduleType = ScheduleType.Interval,
            TimeIntervalSeconds = seconds,
        };

        Assert.Equal(
            TimeSpan.FromMinutes(5),
            Scheduler.GetNextDelay(config, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        );
    }

    [Fact]
    public void Scheduler_ClampsSubMillisecondDelay()
    {
        var config = new JobConfig
        {
            Name = "interval",
            ScheduleType = ScheduleType.Interval,
            TimeIntervalSeconds = 0.0001,
        };

        TimeSpan delay = Scheduler.GetNextDelay(
            config,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        );

        Assert.True(delay >= TimeSpan.FromMilliseconds(100), $"delay was {delay}");
    }

    // ---------------------------------------------------------------- Cache

    [Fact]
    public async Task Cache_DefaultValueIsAHitThroughTryGetAsync()
    {
        var cache = new InMemoryCacheProvider();
        await cache.SetAsync("zero", 0, TimeSpan.FromMinutes(1));
        await cache.SetAsync("false", false, TimeSpan.FromMinutes(1));

        var zero = await cache.TryGetAsync<int>("zero");
        var flag = await cache.TryGetAsync<bool>("false");

        Assert.True(zero.Found);
        Assert.Equal(0, zero.Value);
        Assert.True(flag.Found);
        Assert.False(flag.Value);
    }

    [Fact]
    public async Task Cache_GetOrCreateDoesNotRecomputeCachedDefault()
    {
        ICacheProvider cache = new MinimalCacheProvider();
        await cache.SetAsync("zero", 0, TimeSpan.FromMinutes(1));
        int calls = 0;

        int value = await cache.GetOrCreateAsync(
            "zero",
            _ =>
            {
                calls++;
                return Task.FromResult(0);
            }
        );

        Assert.Equal(0, value);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Cache_EvictionKeepsTheCacheBounded()
    {
        var cache = new InMemoryCacheProvider(maxCapacity: 64);
        for (int i = 0; i < 400; i++)
            await cache.SetAsync($"key-{i}", i, TimeSpan.FromMinutes(10));

        Assert.True(cache.Count <= 64, $"count was {cache.Count}");
    }

    // ---------------------------------------------------------------- Circuit breaker / pipeline

    [Fact]
    public void CircuitBreaker_IgnoresStaleFailureAfterRecovery()
    {
        var time = new FakeTimeProvider();
        var breaker = new CircuitBreakerState(time);

        Assert.True(breaker.CanExecute(30, out long staleGeneration));
        breaker.OnFailure(1, staleGeneration); // trips the breaker
        Assert.Equal(CircuitState.Open, breaker.State);

        time.Advance(TimeSpan.FromSeconds(31));
        Assert.True(breaker.CanExecute(30, out long probeGeneration));
        Assert.Equal(CircuitState.HalfOpen, breaker.State);

        breaker.OnSuccess(probeGeneration);
        Assert.Equal(CircuitState.Closed, breaker.State);

        // A failure admitted before the breaker tripped must not reopen it.
        breaker.OnFailure(1, staleGeneration);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public async Task ResiliencePipeline_CountsOneFailurePerOperation()
    {
        var options = new ResilienceOptions
        {
            MaxRetries = 3,
            RetryDelay = TimeSpan.Zero,
            MaxRetryDelay = TimeSpan.Zero,
            BreakerFailureThreshold = 2,
            BreakerDurationSeconds = 30,
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ResiliencePipeline.ExecuteAsync<int>(
                "hardening-breaker",
                _ => throw new InvalidOperationException("boom"),
                options
            )
        );

        Assert.Equal("boom", exception.Message);
    }

    [Fact]
    public async Task ResiliencePipeline_HonoursServerDirectedRetryAfter()
    {
        var options = new ResilienceOptions
        {
            MaxRetries = 1,
            RetryDelay = TimeSpan.FromMilliseconds(1),
            MaxRetryDelay = TimeSpan.FromSeconds(5),
            RetryAfter = _ => TimeSpan.FromMilliseconds(20),
        };

        int attempts = 0;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ResiliencePipeline.ExecuteAsync<int>(
                "retry-after",
                _ =>
                {
                    attempts++;
                    throw new InvalidOperationException("transient");
                },
                options
            )
        );

        stopwatch.Stop();
        Assert.Equal(2, attempts);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(15));
    }

    // ---------------------------------------------------------------- Tenancy / headers

    [Fact]
    public void TenantConsumeInterceptor_DoesNotCreateAnEmptyTenant()
    {
        var accessor = new TenantAccessor();
        var interceptor = new TenantConsumeInterceptor(accessor);

        using var scope = interceptor.Enter(
            new ServiceCollection().BuildServiceProvider(),
            new Dictionary<string, object>()
        );

        Assert.NotNull(scope);
        Assert.Null(accessor.Current);
        Assert.Throws<InvalidOperationException>(() => accessor.Require());
    }

    [Fact]
    public void TenantPropagation_RejectsNonStringAndInvalidHeaders()
    {
        var headers = new Dictionary<string, object>
        {
            [TenantPropagation.TenantMessageHeader] = new byte[] { 1, 2, 3 },
        };
        Assert.Null(TenantPropagation.Extract(headers));

        headers[TenantPropagation.TenantMessageHeader] = "  ";
        Assert.Null(TenantPropagation.Extract(headers));

        headers[TenantPropagation.TenantMessageHeader] = "tenant\ninjection";
        Assert.Null(TenantPropagation.Extract(headers));

        headers[TenantPropagation.TenantMessageHeader] = "tenant-a";
        Assert.Equal("tenant-a", TenantPropagation.Extract(headers));
    }

    [Fact]
    public void MessageHeaders_NullAssignmentRemovesTheHeader()
    {
        var headers = new MessageHeaders { TenantId = "tenant-a" };
        headers.TenantId = null;

        Assert.False(headers.ContainsKey(MessageHeaderNames.TenantId));
    }

    /// <summary>
    /// Implements only the required members so the interface's default <c>TryGetAsync</c>/<c>GetOrCreateAsync</c>
    /// implementation is exercised.
    /// </summary>
    private sealed class MinimalCacheProvider : ICacheProvider
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

        public ValueTask<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(
                _values.TryGetValue(key, out var value) && value is T typed ? typed : default
            );

        public ValueTask SetAsync<T>(
            string key,
            T value,
            TimeSpan? ttl = null,
            TimeSpan? sliding = null,
            CancellationToken cancellationToken = default
        )
        {
            _values[key] = value;
            return ValueTask.CompletedTask;
        }

        public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _values.Remove(key);
            return ValueTask.CompletedTask;
        }

        public ValueTask<int> RemoveByPrefixAsync(
            string keyPrefix,
            CancellationToken cancellationToken = default
        )
        {
            var keys = _values.Keys.Where(k => k.StartsWith(keyPrefix, StringComparison.Ordinal)).ToList();
            foreach (var key in keys)
                _values.Remove(key);
            return ValueTask.FromResult(keys.Count);
        }
    }
}
