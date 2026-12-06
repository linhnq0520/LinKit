using System;
using Grpc.Net.Client;

namespace LinKit.Grpc;

/// <summary>
/// Tuning for the gRPC client graph: how many channels the provider keeps and how each channel is built.
/// </summary>
/// <remarks>
/// <see cref="ConfigureChannel"/> is the only supported way to supply a custom <c>HttpHandler</c>, message size
/// limits, keep-alive settings, compressors or a <c>ServiceConfig</c>. Without it the channel
/// uses the client defaults (including the 4 MB message ceiling).
/// </remarks>
public sealed class LinKitGrpcOptions
{
    /// <summary>Maximum number of channels cached by the provider; the least recently used one is evicted.</summary>
    public int MaxChannels { get; set; } = DefaultGrpcChannelProvider.DefaultMaxChannels;

    /// <summary>
    /// Callback applied to every <see cref="GrpcChannelOptions"/> the provider creates, for example to set
    /// <c>MaxReceiveMessageSize</c>, a <c>LoggerFactory</c> or a custom <c>HttpHandler</c>.
    /// </summary>
    public Action<GrpcChannelOptions>? ConfigureChannel { get; set; }

    /// <summary>Throws when a value is outside its supported range.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="MaxChannels"/> is not positive.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxChannels);
    }
}
