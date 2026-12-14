using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Rigatools.Core.Protocol;

namespace Rigatools.Tests;

public sealed class ServerTests
{
    [Fact]
    public async Task CorrectToken_GetsWelcome()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);

        var welcome = await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        Assert.Equal(1, welcome.GetProperty("payload").GetProperty("server").GetProperty("protocol").GetInt32());
        Assert.Equal(harness.Server.BoundPort, welcome.GetProperty("payload").GetProperty("server").GetProperty("port").GetInt32());
        Assert.True(Guid.TryParse(welcome.GetProperty("payload").GetProperty("session").GetProperty("peerId").GetString(), out _));
        Assert.Equal(JsonValueKind.Array, welcome.GetProperty("payload").GetProperty("peers").ValueKind);
    }

    [Fact]
    public async Task WrongToken_IsRejectedAndClosedWith4401()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness, new string('a', 26));

        var reject = await Ws.ExpectAsync(socket, MessageTypes.Reject);
        Assert.Equal(ErrorCodes.AuthFailed, reject.GetProperty("payload").GetProperty("code").GetString());

        Assert.Null(await Ws.ReceiveAsync(socket));
        Assert.Equal(4401, (int)socket.CloseStatus!.Value);
        Assert.True(await Ws.WaitForLogAsync(harness.Logs, "wrong token"));
    }

    [Fact]
    public async Task FirstMessageThatIsNotHello_IsRejectedWith4401()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(harness.WebSocketUrl), CancellationToken.None);

        await Ws.SendAsync(socket, MessageTypes.Ping, writer => writer.WriteString("nonce", "x"));

        var reject = await Ws.ExpectAsync(socket, MessageTypes.Reject);
        Assert.Equal(ErrorCodes.AuthFailed, reject.GetProperty("payload").GetProperty("code").GetString());
        Assert.Null(await Ws.ReceiveAsync(socket));
        Assert.Equal(4401, (int)socket.CloseStatus!.Value);
    }

    [Fact]
    public async Task WrongProtocolVersion_IsRejected()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(harness.WebSocketUrl), CancellationToken.None);

        var hello = Ws.Hello(harness.Token).Replace("\"v\":1", "\"v\":2", StringComparison.Ordinal);
        await Ws.SendAsync(socket, hello);

        var reject = await Ws.ExpectAsync(socket, MessageTypes.Reject);
        Assert.Equal(ErrorCodes.UnsupportedVersion, reject.GetProperty("payload").GetProperty("code").GetString());
        Assert.Null(await Ws.ReceiveAsync(socket));
        Assert.Equal(4400, (int)socket.CloseStatus!.Value);
    }

    [Fact]
    public async Task UnknownType_IsRejectedAndSessionStaysOpen()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        await Ws.SendAsync(socket, Envelope.Create("nope.unknown"));

        var error = await Ws.ExpectAsync(socket, MessageTypes.Error);
        Assert.Equal(ErrorCodes.UnsupportedType, error.GetProperty("payload").GetProperty("code").GetString());

        await Ws.SendAsync(socket, MessageTypes.Ping, writer => writer.WriteString("nonce", "still-here"));
        var pong = await Ws.ExpectAsync(socket, MessageTypes.Pong);
        Assert.Equal("still-here", pong.GetProperty("payload").GetProperty("nonce").GetString());
    }

    [Fact]
    public async Task BadEnvelope_Twice_ClosesWith4400()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        const string broken = """{"v":1,"type":"ping"}""";

        await Ws.SendAsync(socket, broken);
        var first = await Ws.ExpectAsync(socket, MessageTypes.Error);
        Assert.Equal(ErrorCodes.BadMessage, first.GetProperty("payload").GetProperty("code").GetString());

        await Ws.SendAsync(socket, broken);
        await Ws.ExpectAsync(socket, MessageTypes.Error);
        Assert.Null(await Ws.ReceiveAsync(socket));
        Assert.Equal(4400, (int)socket.CloseStatus!.Value);
    }

    [Fact]
    public async Task FeatureType_AnswersNotImplemented()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        await Ws.SendAsync(socket, Envelope.Create(MessageTypes.VoiceOffer));

        var error = await Ws.ExpectAsync(socket, MessageTypes.Error);
        Assert.Equal(ErrorCodes.NotImplemented, error.GetProperty("payload").GetProperty("code").GetString());
    }

    [Fact]
    public async Task MessageSend_ReachesTheOtherPeer()
    {
        await using var harness = await ServerHarness.StartAsync();

        using var first = await Ws.ConnectAndHelloAsync(harness, name: "Phone A");
        await Ws.ExpectAsync(first, MessageTypes.Welcome);

        using var second = await Ws.ConnectAndHelloAsync(harness, name: "Phone B");
        await Ws.ExpectAsync(second, MessageTypes.Welcome);
        var presence = await Ws.ExpectAsync(first, MessageTypes.Presence);
        Assert.Equal("joined", presence.GetProperty("payload").GetProperty("event").GetString());

        await Ws.SendAsync(first, MessageTypes.MessageSend, writer => writer.WriteString("text", "hello from A"));

        var ack = await Ws.ExpectAsync(first, MessageTypes.Ack);
        Assert.Equal("ok", ack.GetProperty("payload").GetProperty("status").GetString());

        var received = await Ws.ExpectAsync(second, MessageTypes.MessageReceived);
        Assert.Equal("hello from A", received.GetProperty("payload").GetProperty("text").GetString());
        Assert.Equal("Phone A", received.GetProperty("payload").GetProperty("fromName").GetString());
    }

    [Fact]
    public async Task Ping_GetsPong()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var socket = await Ws.ConnectAndHelloAsync(harness);
        await Ws.ExpectAsync(socket, MessageTypes.Welcome);

        await Ws.SendAsync(socket, MessageTypes.Ping, writer => writer.WriteString("nonce", "1234"));

        var pong = await Ws.ExpectAsync(socket, MessageTypes.Pong);
        Assert.Equal("1234", pong.GetProperty("payload").GetProperty("nonce").GetString());
    }

    [Fact]
    public async Task Health_ReportsOkWithoutTheToken()
    {
        await using var harness = await ServerHarness.StartAsync();
        using var http = new HttpClient();

        var response = await http.GetAsync(harness.HealthUrl);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.Equal(1, body.GetProperty("v").GetInt32());
        Assert.DoesNotContain(harness.Token, body.ToString(), StringComparison.Ordinal);
    }
}
