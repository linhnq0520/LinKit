using System.Collections.Concurrent;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;

namespace LinKit.Grpc;

/// <summary>
/// Default <see cref="IGrpcClientFactory"/> that asks the channel provider for the current channel and reuses one
/// invoker and client per client type while that channel is unchanged.
/// </summary>
/// <remarks>
/// The channel provider owns channel lifetime and may evict (and dispose) a channel when more than its limit of
/// client types is used. The factory therefore never caches a channel itself: it re-reads the provider on every call
/// and rebuilds the invoker and client when the provider hands back a different instance. Caching channels here as well
/// would keep a disposed channel alive and produce <c>ObjectDisposedException</c> with no recovery path.
/// The factory never disposes the injected providers, since the container owns them.
/// </remarks>
public class DefaultGrpcClientFactory(
    IGrpcChannelProvider channelProvider,
    IGrpcInterceptorProvider interceptorProvider,
    IMetadataProvider? metadataProvider = null
) : IGrpcClientFactory, IDisposable
{
    private readonly IGrpcChannelProvider _channelProvider = channelProvider;
    private readonly IGrpcInterceptorProvider _interceptorProvider = interceptorProvider;
    private readonly IMetadataProvider? _metadataProvider = metadataProvider;

    private readonly ConcurrentDictionary<Type, ClientEntry> _entries = new();

    /// <summary>Returns the current channel for <typeparamref name="TClient"/>, delegating ownership to the provider.</summary>
    /// <typeparam name="TClient">Generated gRPC client type.</typeparam>
    public GrpcChannel GetChannelFor<TClient>()
        where TClient : ClientBase => _channelProvider.GetChannelFor<TClient>();

    /// <inheritdoc/>
    public Interceptor[] GetInterceptorsFor<TClient>() =>
        _interceptorProvider.GetInterceptorsFor<TClient>();

    /// <inheritdoc/>
    public Metadata? GetMetadata() => _metadataProvider?.GetMetadata();

    /// <summary>
    /// Returns an invoker for the provider's current channel, rebuilding it when the channel instance changed.
    /// </summary>
    /// <typeparam name="TClient">Generated gRPC client type.</typeparam>
    public CallInvoker GetCallInvokerFor<TClient>()
        where TClient : ClientBase
    {
        var channel = _channelProvider.GetChannelFor<TClient>();
        var entry = _entries.GetOrAdd(typeof(TClient), static _ => new ClientEntry());

        lock (entry)
        {
            if (!ReferenceEquals(entry.Channel, channel) || entry.Invoker is null)
            {
                var invoker = channel.CreateCallInvoker();
                var interceptors = GetInterceptorsFor<TClient>();
                if (interceptors is { Length: > 0 })
                {
                    invoker = invoker.Intercept(interceptors);
                }

                entry.Channel = channel;
                entry.Invoker = invoker;
                entry.Client = null;
            }

            return entry.Invoker;
        }
    }

    /// <summary>Returns the cached client for <typeparamref name="TClient"/>, creating it through the generated activator.</summary>
    /// <typeparam name="TClient">Generated gRPC client type.</typeparam>
    /// <exception cref="InvalidOperationException">No generated activation path exists for <typeparamref name="TClient"/>.</exception>
    public TClient GetClient<TClient>()
        where TClient : ClientBase
    {
        var invoker = GetCallInvokerFor<TClient>();
        var entry = _entries.GetOrAdd(typeof(TClient), static _ => new ClientEntry());

        lock (entry)
        {
            if (entry.Client is null || !ReferenceEquals(entry.Invoker, invoker))
            {
                // The source generator emits a module initializer that registers a reflection-free
                // `new TClient(invoker)` delegate. Without it there is no trim/AOT-safe way to build the
                // client, so fail loudly instead of silently falling back to Activator.CreateInstance.
                var factory =
                    GrpcClientActivator<TClient>.Factory
                    ?? throw new InvalidOperationException(
                        $"No generated activation path is registered for gRPC client '{typeof(TClient).FullName}'. "
                            + "Reference the project that declares the [GrpcClient] request (or the assembly containing "
                            + $"LinKit.Grpc.Generator output) so the generated {nameof(GrpcClientActivator<TClient>)} registration "
                            + "is compiled in, or construct the client yourself with new TClient(factory.GetCallInvokerFor<TClient>())."
                    );

                entry.Client = factory(invoker);
            }

            return (TClient)entry.Client;
        }
    }

    /// <summary>Drops the cached invokers and clients without disposing the injected providers.</summary>
    public void Dispose()
    {
        // Providers are injected (typically owned by the DI container), so the factory must not dispose them. Channels
        // are owned by the provider, which is why no channel is held here.
        _entries.Clear();
        GC.SuppressFinalize(this);
    }

    private sealed class ClientEntry
    {
        public GrpcChannel? Channel;
        public CallInvoker? Invoker;
        public ClientBase? Client;
    }
}
