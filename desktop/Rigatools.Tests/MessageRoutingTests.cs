using Rigatools.Core.Protocol;

namespace Rigatools.Tests;

public sealed class MessageRoutingTests
{
    [Fact]
    public async Task MessageToUnknownPeer_ReturnsNotFoundWithoutAnAck()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        await Ws.SendAsync(socket, MessageTypes.MessageSend, writer =>
        {
            writer.WriteString("text", "anyone?");
            writer.WriteString("to", Guid.NewGuid().ToString("d"));
        });

        var first = await Ws.ReceiveAsync(socket);
        Assert.NotNull(first);
        Assert.Equal(MessageTypes.Error, first!.Value.GetProperty("type").GetString());
        Assert.Equal(ErrorCodes.NotFound, first.Value.GetProperty("payload").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Welcome_AdvertisesOnlyImplementedCapabilities()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);

        var welcome = await Ws.ExpectAsync(socket, MessageTypes.Welcome);
        var capabilities = welcome.GetProperty("payload")
            .GetProperty("server")
            .GetProperty("capabilities")
            .EnumerateArray()
            .Select(element => element.GetString()!)
            .ToArray();

        Assert.Equal(["message", "file"], capabilities);
    }
}
