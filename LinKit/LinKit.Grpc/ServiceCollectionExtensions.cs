using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LinKit.Grpc;

/// <summary>
/// Registration helpers for the gRPC client graph.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the whole default gRPC client graph: a channel provider that reuses one channel per client type,
    /// plus default interceptor provider, metadata provider and client factory. Register your own
    /// <see cref="IGrpcChannelProvider"/> or <see cref="IGrpcInterceptorProvider"/> afterwards to override a default.
    /// </summary>
    public static IServiceCollection AddLinKitGrpc(
        this IServiceCollection services,
        string baseAddress,
        Action<LinKitGrpcOptions>? configure = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseAddress);

        var options = new LinKitGrpcOptions();
        configure?.Invoke(options);
        options.Validate();

        services.TryAddSingleton(options);
        services.TryAddSingleton<IGrpcInterceptorProvider, DefaultGrpcInterceptorProvider>();
        services.TryAddSingleton<IMetadataProvider, DefaultMetadataProvider>();
        services.TryAddSingleton<IGrpcClientFactory, DefaultGrpcClientFactory>();
        // Registered through a factory so the container tracks and disposes it. A singleton *instance* is never
        // disposed by the built-in container, which would leak the channel provider's SocketsHttpHandler pools.
        services.AddSingleton<IGrpcChannelProvider>(_ => new DefaultGrpcChannelProvider(
            baseAddress,
            options
        ));

        return services;
    }

    /// <summary>
    /// Registers only the channel provider. Prefer <see cref="AddLinKitGrpc"/>, which also supplies the interceptor
    /// provider, metadata provider and client factory defaults.
    /// </summary>
    public static IServiceCollection AddGrpcChannel(
        this IServiceCollection services,
        string baseAddress,
        Action<LinKitGrpcOptions>? configure = null
    )
    {
        var options = new LinKitGrpcOptions();
        configure?.Invoke(options);
        options.Validate();

        services.AddSingleton<IGrpcChannelProvider>(_ => new DefaultGrpcChannelProvider(
            baseAddress,
            options
        ));

        return services;
    }

    /// <summary>Replaces the metadata provider used for outgoing calls.</summary>
    /// <typeparam name="T">Provider implementation; the last registration wins.</typeparam>
    /// <param name="services">Service collection to configure.</param>
    /// <returns>The same collection, to allow call chaining.</returns>
    public static IServiceCollection AddGrpcMetadataProvider<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T
    >(this IServiceCollection services)
        where T : class, IMetadataProvider
    {
        return services.AddSingleton<IMetadataProvider, T>();
    }

    /// <summary>Replaces the interceptor provider used for outgoing calls.</summary>
    /// <typeparam name="T">Provider implementation; the last registration wins.</typeparam>
    /// <param name="services">Service collection to configure.</param>
    /// <returns>The same collection, to allow call chaining.</returns>
    public static IServiceCollection AddGrpcInterceptorProvider<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T
    >(this IServiceCollection services)
        where T : class, IGrpcInterceptorProvider
    {
        return services.AddSingleton<IGrpcInterceptorProvider, T>();
    }

    /// <summary>Replaces the channel provider, for example to point clients at a different address per environment.</summary>
    /// <typeparam name="T">Provider implementation; the last registration wins.</typeparam>
    /// <param name="services">Service collection to configure.</param>
    /// <returns>The same collection, to allow call chaining.</returns>
    public static IServiceCollection AddGrpcChannelProvider<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T
    >(this IServiceCollection services)
        where T : class, IGrpcChannelProvider
    {
        return services.AddSingleton<IGrpcChannelProvider, T>();
    }
}
