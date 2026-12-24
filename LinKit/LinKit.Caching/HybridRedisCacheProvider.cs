using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using LinKit.Core.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinKit.Caching;

/// <summary>
/// Two-level (L1 In-Memory + L2 Redis) cache provider that is 100% Native AOT compatible.
/// Uses <see cref="LinKitMessageJson"/> source-generated type info for L2 Redis serialization.
/// Lookups are found-based: cached 0, false, Guid.Empty and null are hits, not misses.
/// L2 values are wrapped in a small binary envelope carrying the absolute expiry so an L1
/// backfill never outlives the Redis TTL (no extra round-trip per get).
/// </summary>
public sealed class HybridRedisCacheProvider : ICacheProvider, IDisposable
{
    // Envelope: [0x01 marker][8 bytes big-endian absolute expiry, Unix ms][JSON payload].
    // The marker byte cannot start a JSON/UTF-8 payload written by LinKitMessageJson, so legacy
    // (pre-envelope) values remain readable; they are returned but never backfilled into L1
    // because their remaining TTL is unknown.
    private const byte EnvelopeMarker = 0x01;
    private const int EnvelopeHeaderSize = 1 + 8;
    private const long NoExpiry = long.MaxValue;

    /// <summary>A factory that never completes must not pin its key in the flight table forever.</summary>
    private static readonly TimeSpan DefaultFlightMaxLifetime = TimeSpan.FromSeconds(30);

    private readonly InMemoryCacheProvider _l1;
    private readonly Resp2RedisClient? _redis;
    private readonly LinKitRedisOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SingleFlight<string> _flight = new(DefaultFlightMaxLifetime);

    // Writes to the same key (Set/Remove/Publish) are serialized through a striped gate. A publish that already
    // passed the invalidation check can otherwise overwrite a newer Set or resurrect a key after Remove.
    private const int WriteGateCount = 64;
    private readonly SemaphoreSlim[] _writeGates = CreateWriteGates();

    // A flight captures the generation before it starts. Set/Remove/prefix increment it after mutating the cache;
    // a flight that began before that mutation therefore cannot publish afterwards even if it registered after the
    // invalidation step.
    private readonly long[] _generations = new long[WriteGateCount];

    private static SemaphoreSlim[] CreateWriteGates()
    {
        var gates = new SemaphoreSlim[WriteGateCount];
        for (int index = 0; index < gates.Length; index++)
            gates[index] = new SemaphoreSlim(1, 1);
        return gates;
    }

    private int GateIndex(string key) =>
        (int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)WriteGateCount);

    private SemaphoreSlim WriteGate(string key) => _writeGates[GateIndex(key)];

    private long GenerationOf(string key) => Volatile.Read(ref _generations[GateIndex(key)]);

    private void IncrementGeneration(string key) =>
        Interlocked.Increment(ref _generations[GateIndex(key)]);

    /// <summary>Creates the provider and, when <see cref="LinKitRedisOptions.Enabled"/> is set, its Redis connection pool.</summary>
    /// <param name="options">Redis settings; defaults are used when omitted.</param>
    /// <param name="timeProvider">Clock used for expiry checks; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="loggerFactory">Optional logger factory for transient-failure warnings.</param>
    /// <exception cref="ArgumentOutOfRangeException">The supplied options are structurally invalid.</exception>
    public HybridRedisCacheProvider(
        LinKitRedisOptions? options = null,
        TimeProvider? timeProvider = null,
        ILoggerFactory? loggerFactory = null
    )
    {
        _options = options ?? new LinKitRedisOptions();
        _time = timeProvider ?? TimeProvider.System;
        _logger =
            loggerFactory?.CreateLogger<HybridRedisCacheProvider>()
            ?? (ILogger)NullLogger<HybridRedisCacheProvider>.Instance;
        _l1 = new InMemoryCacheProvider(10_000, _time);
        if (_options.Enabled)
        {
            _redis = new Resp2RedisClient(
                _options,
                loggerFactory?.CreateLogger<Resp2RedisClient>()
            );
        }
    }

    private long NowUnixMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private void InvalidateFlight(string key) => _flight.Invalidate(key);

    /// <inheritdoc/>
    public async ValueTask<T?> GetAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        (bool found, T? value) = await TryGetFoundAsync<T>(key, cancellationToken)
            .ConfigureAwait(false);
        return found ? value : default;
    }

    /// <inheritdoc/>
    public ValueTask<(bool Found, T? Value)> TryGetAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    ) => TryGetFoundAsync<T>(key, cancellationToken);

    /// <summary>Hit/miss lookup that does not depend on default(T): 0, false, Guid.Empty and cached null are hits.</summary>
    private async ValueTask<(bool Found, T? Value)> TryGetFoundAsync<T>(
        string key,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 1. Check L1 In-Memory (found-based, mirrors InMemoryCacheProvider semantics).
        var (l1Found, l1Value) = await _l1.TryGetAsync<T>(key, cancellationToken)
            .ConfigureAwait(false);
        if (l1Found)
        {
            return (true, l1Value);
        }

        // 2. Check L2 Redis. A nil reply (null bytes) is a miss; any non-null payload —
        // including a serialized 0/false/Guid.Empty — is a hit.
        if (_redis is null)
        {
            return (false, default);
        }

        // Serialize the L2 read with Set/Remove/Publish for this key. Otherwise a read could fetch an old L2 value
        // while a newer write is in progress and backfill it into L1 after the write completed.
        SemaphoreSlim gate = WriteGate(key);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[]? bytes = await _redis
                .GetBytesAsync(key, cancellationToken)
                .ConfigureAwait(false);
            if (bytes is null)
            {
                return (false, default);
            }

            long nowMs = NowUnixMs;
            int payloadOffset = 0;
            TimeSpan? backfillTtl = null;
            bool canBackfill = false;

            if (bytes.Length >= EnvelopeHeaderSize && bytes[0] == EnvelopeMarker)
            {
                long expiresAtMs = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1, 8));
                if (expiresAtMs != NoExpiry)
                {
                    long remainingMs = expiresAtMs - nowMs;
                    if (remainingMs <= 0)
                    {
                        return (false, default); // expired in L2; never resurrect into L1
                    }
                    backfillTtl = TimeSpan.FromMilliseconds(remainingMs);
                }
                payloadOffset = EnvelopeHeaderSize;
                canBackfill = true;
            }

            if (bytes.Length == payloadOffset)
            {
                return (false, default);
            }

            T? value = DeserializeFromBytes<T>(bytes.AsSpan(payloadOffset));
            if (canBackfill)
            {
                // L1 must never outlive L2: backfill with the REMAINING envelope TTL, not DefaultTtl. The gate keeps
                // this write ordered after any Set/Remove for the same key.
                await _l1.SetAsync(key, value, backfillTtl, null, cancellationToken)
                    .ConfigureAwait(false);
            }
            return (true, value);
        }
        catch (RedisServerException)
        {
            // Server-side misconfiguration (e.g. WRONGTYPE) must be visible, not a silent perpetual miss.
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Graceful fallback to L1 on serialization errors or transient Redis problems.
            _logger.LogWarning(
                ex,
                "Redis L2 read for key '{Key}' failed; falling back to a cache miss.",
                key
            );
            return (false, default);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Writes L1 first, then L2. When no TTL is supplied, <see cref="LinKitRedisOptions.DefaultTtl"/> is applied to both
    /// layers. An L2 failure is logged and ignored so a Redis outage degrades to a local-only cache instead of
    /// failing the caller.
    /// </remarks>
    public async ValueTask SetAsync<T>(
        string key,
        T value,
        TimeSpan? ttl = null,
        TimeSpan? sliding = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        SemaphoreSlim gate = WriteGate(key);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InvalidateFlight(key);
            await SetCoreAsync(key, value, ttl, sliding, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            IncrementGeneration(key);
            gate.Release();
        }
    }

    private async ValueTask SetCoreAsync<T>(
        string key,
        T value,
        TimeSpan? ttl,
        TimeSpan? sliding,
        CancellationToken cancellationToken
    )
    {
        TimeSpan effectiveTtl = ttl ?? _options.DefaultTtl;
        await _l1.SetAsync(key, value, effectiveTtl, sliding, cancellationToken)
            .ConfigureAwait(false);

        if (_redis is null)
        {
            return;
        }

        await TrySetRedisAsync(key, value, effectiveTtl, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask TrySetRedisAsync<T>(
        string key,
        T value,
        TimeSpan effectiveTtl,
        CancellationToken cancellationToken
    )
    {
        try
        {
            byte[] payload = SerializeToBytes(value);
            long expiresAtMs =
                effectiveTtl > TimeSpan.Zero
                    ? NowUnixMs + (long)effectiveTtl.TotalMilliseconds
                    : NoExpiry;
            byte[] envelope = new byte[EnvelopeHeaderSize + payload.Length];
            envelope[0] = EnvelopeMarker;
            BinaryPrimitives.WriteInt64BigEndian(envelope.AsSpan(1, 8), expiresAtMs);
            payload.CopyTo(envelope, EnvelopeHeaderSize);
            await _redis!
                .SetBytesAsync(key, envelope, effectiveTtl, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RedisServerException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Ignore Redis L2 write errors if the type is not registered or Redis is temporarily unreachable.
            _logger.LogWarning(
                ex,
                "Redis L2 write for key '{Key}' failed; value is cached in L1 only.",
                key
            );
        }
    }

    /// <inheritdoc/>
    /// <remarks>Removes the entry from both layers so a later read cannot resurrect it from L2.</remarks>
    public async ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        SemaphoreSlim gate = WriteGate(key);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InvalidateFlight(key);
            await _l1.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            if (_redis is not null)
            {
                await _redis.DeleteKeyAsync(key, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            IncrementGeneration(key);
            gate.Release();
        }
    }

    /// <summary>
    /// Invalidates a cache namespace: drops every L1 entry and every L2 entry whose key starts with
    /// <paramref name="keyPrefix"/>. L2 uses SCAN + batched DEL, so Redis is never blocked by a KEYS command.
    /// Values written by another process between SCAN batches may survive; this is best-effort by design.
    /// </summary>
    public async ValueTask<int> RemoveByPrefixAsync(
        string keyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(keyPrefix);

        // Prefix invalidation is rare, so taking every stripe gives the L1 side a consistent view: no publish can
        // write between the flight invalidation and the L1 deletion. Redis SCAN/DEL runs after the gates are released
        // so a slow network round-trip does not freeze every cache write in the process.
        int acquired = 0;
        int removed;
        try
        {
            for (; acquired < _writeGates.Length; acquired++)
                await _writeGates[acquired].WaitAsync(cancellationToken).ConfigureAwait(false);

            _flight.InvalidateWhere(key =>
                keyPrefix.Length == 0 || key.StartsWith(keyPrefix, StringComparison.Ordinal)
            );

            removed = await _l1.RemoveByPrefixAsync(keyPrefix, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            for (int index = 0; index < _generations.Length; index++)
                Interlocked.Increment(ref _generations[index]);
            for (int index = acquired - 1; index >= 0; index--)
                _writeGates[index].Release();
        }

        if (_redis is not null)
        {
            removed += await _redis
                .DeleteByPrefixAsync(keyPrefix, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        return removed;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Concurrent misses for the same key are single-flighted across both layers: after the flight starts, L2 is
    /// re-checked so a value written by another process is reused instead of recomputed. A result produced after a
    /// concurrent invalidation is not cached.
    /// </remarks>
    public ValueTask<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The fast path stays synchronous; the flight dovetails the L2 re-check with the factory so a value
        // another process just wrote is returned without a second cache round-trip.
        return GetOrCreateCoreAsync(key, factory, ttl, cancellationToken);

        async ValueTask<T> GetOrCreateCoreAsync(
            string cacheKey,
            Func<CancellationToken, Task<T>> create,
            TimeSpan? requestedTtl,
            CancellationToken token
        )
        {
            // Only L1 is checked outside the flight. L2 is checked once inside the flight, so a miss does not pay for
            // two Redis GETs while still reusing a value another process wrote.
            var (l1Found, l1Value) = await _l1.TryGetAsync<T>(cacheKey, token)
                .ConfigureAwait(false);
            if (l1Found)
            {
                return l1Value!;
            }

            long generation = GenerationOf(cacheKey);
            var fromL2 = false;
            return await _flight
                .RunAsync<T>(
                    cacheKey,
                    async flightToken =>
                    {
                        // Re-check L2 under the flight: another process may have filled the key meanwhile.
                        (bool recheckedFound, T? rechecked) = await TryGetFoundAsync<T>(
                                cacheKey,
                                flightToken
                            )
                            .ConfigureAwait(false);
                        if (recheckedFound)
                        {
                            fromL2 = true; // already in L1 with its remaining L2 TTL, do not overwrite it below
                            return rechecked!;
                        }
                        return await create(flightToken).ConfigureAwait(false);
                    },
                    (flight, created) => PublishAsync(flight, created),
                    token
                )
                .ConfigureAwait(false);

            async ValueTask PublishAsync(SingleFlight<string>.Flight current, T created)
            {
                if (requestedTtl.HasValue && requestedTtl.Value <= TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(nameof(ttl), "TTL must be positive.");
                }
                if (fromL2)
                {
                    return;
                }

                TimeSpan effectiveTtl = requestedTtl ?? _options.DefaultTtl;

                // The publish holds the same per-key gate as Set/Remove, so the invalidation check and the writes
                // cannot be interleaved by a newer write or a deletion.
                SemaphoreSlim gate = WriteGate(cacheKey);
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (current.Invalidated || GenerationOf(cacheKey) != generation)
                        return;

                    await _l1.SetAsync(
                            cacheKey,
                            created,
                            effectiveTtl,
                            null,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    if (!current.Invalidated && _redis is not null)
                    {
                        await TrySetRedisAsync(
                                cacheKey,
                                created,
                                effectiveTtl,
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }
        }
    }

    private static byte[] SerializeToBytes<T>(T value)
    {
        if (value is null)
        {
            return "null"u8.ToArray();
        }
        return LinKitMessageJson.SerializeToUtf8Bytes(value);
    }

    private static T? DeserializeFromBytes<T>(ReadOnlySpan<byte> bytes)
    {
        if (bytes.SequenceEqual("null"u8))
        {
            return default;
        }
        if (typeof(T) == typeof(string) && bytes.Length > 0 && bytes[0] != (byte)'"')
        {
            return (T)(object)System.Text.Encoding.UTF8.GetString(bytes);
        }
        return LinKitMessageJson.Deserialize<T>(bytes);
    }

    /// <summary>Disposes the Redis connection pool. The L1 layer holds no unmanaged resources.</summary>
    public void Dispose()
    {
        _redis?.Dispose();
    }
}
