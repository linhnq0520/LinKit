using LinKit.Grpc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LinKit.Messaging.Tests;

/// <summary>Covers the gRPC client options surface added around the channel provider.</summary>
public sealed class GrpcOptionsTests
{
    [Fact]
    public void OptionsRejectANonPositiveChannelCeiling()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new LinKitGrpcOptions { MaxChannels = 0 }.Validate()
        );
    }

    [Fact]
    public void AddLinKitGrpcRegistersTheConfiguredProvider()
    {
        bool configured = false;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinKitGrpc(
            "http://localhost:1",
            options =>
            {
                configured = true;
                options.MaxChannels = 5;
            }
        );

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );

        Assert.True(configured);
        var channelProvider = Assert.IsType<DefaultGrpcChannelProvider>(
            provider.GetRequiredService<IGrpcChannelProvider>()
        );
        Assert.Equal(5, channelProvider.MaxChannels);
        Assert.NotNull(provider.GetRequiredService<IGrpcClientFactory>());
    }
}
