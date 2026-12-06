using CommerceSample.BuildingBlocks.Json;
using CommerceSample.Modules.Orders.Contracts;
using LinKit.Core.Messaging;
using Xunit;

namespace CommerceSample.Tests;

/// <summary>
/// The broker contract is only safe when the producer and the generated consumer share one wire format. This test
/// pins the round-trip so a casing or context-registration regression fails before the Docker-based suite runs.
/// </summary>
public sealed class MessageRoundTripTests
{
    [Fact]
    public void OrderPlacedMessageRoundTripsThroughTheMessagingSerializer()
    {
        LinKitMessageJson.AddContext(CommerceJsonContext.Default);

        var message = new OrderPlacedMessage(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            200m,
            "buyer@example.com",
            "demo"
        );

        byte[] payload = LinKitMessageJson.SerializeToUtf8Bytes(message);
        OrderPlacedMessage? roundTripped = LinKitMessageJson.Deserialize<OrderPlacedMessage>(payload);

        Assert.NotNull(roundTripped);
        Assert.Equal(message, roundTripped);
    }
}
