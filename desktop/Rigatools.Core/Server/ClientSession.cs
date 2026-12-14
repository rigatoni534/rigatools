using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rigatools.Core.Protocol;

namespace Rigatools.Core.Server;

/// <summary>One WebSocket connection: handshake, then the message router.</summary>
internal sealed partial class ClientSession
{
    private readonly RigatoolsServer _server;
    private readonly WebSocket _socket;
    private readonly string _remote;
    private readonly ILogger _log;
    private ConnectedPeer? _peer;
    private int _badEnvelopes;

    public ClientSession(RigatoolsServer server, WebSocket socket, string remote, ILogger log)
    {
        _server = server;
        _socket = socket;
        _remote = remote;
        _log = log;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var peer = await HandshakeAsync(cancellationToken).ConfigureAwait(false);
        if (peer is null)
        {
            return;
        }

        _peer = peer;
        var registered = false;
        try
        {
            _server.Registry.Add(peer);
            registered = true;
            _server.NotifyPeersChanged();
            _server.RecordActivity("session", $"{peer.Name} ({peer.Kind}) connected from {_remote}.");
            await BroadcastPresenceAsync("joined", peer, cancellationToken).ConfigureAwait(false);
            _log.LogInformation("Client {Name} ({Kind}) from {Remote} is ready", peer.Name, peer.Kind, _remote);
            await LoopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            _log.LogInformation("Connection from {Name} dropped: {Message}", peer.Name, ex.Message);
        }
        catch (OperationCanceledException)
        {
            // The server is stopping.
        }
        finally
        {
            if (registered)
            {
                _server.Registry.Remove(peer.PeerId);
                _server.NotifyPeersChanged();
                await BroadcastPresenceAsync("left", peer, CancellationToken.None).ConfigureAwait(false);
            }

            _log.LogInformation("Client {Name} from {Remote} disconnected", peer.Name, _remote);
            _server.RecordActivity("session", $"{peer.Name} disconnected from {_remote}.");
        }
    }

    private async Task<ConnectedPeer?> HandshakeAsync(CancellationToken cancellationToken)
    {
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeTimeout.CancelAfter(ProtocolConstants.HandshakeTimeoutMs);

        ReceivedFrame frame;
        try
        {
            frame = await ReceiveAsync(handshakeTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _log.LogWarning("Rejected client {Remote}: hello did not arrive in time", _remote);
            await RejectAsync(ErrorCodes.AuthFailed, "The hello message did not arrive in time.", CloseCodes.AuthFailed, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (frame.Kind == FrameKind.Closed)
        {
            return null;
        }

        ProtocolError? error = null;
        if (frame.Kind != FrameKind.Text || !Envelope.TryParse(frame.Text!, out var envelope, out error))
        {
            var code = error?.Code ?? ErrorCodes.BadMessage;
            var message = error?.Message ?? "The first message must be hello.";
            _log.LogWarning("Rejected client {Remote}: {Reason}", _remote, message);
            if (code == ErrorCodes.UnsupportedVersion)
            {
                await RejectAsync(ErrorCodes.UnsupportedVersion, message, CloseCodes.BadMessage, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RejectAsync(ErrorCodes.AuthFailed, "The first message must be a valid hello.", CloseCodes.AuthFailed, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }

        using (envelope)
        {
            if (envelope!.Type != MessageTypes.Hello)
            {
                _log.LogWarning("Rejected client {Remote}: first message was {Type}, not hello", _remote, envelope.Type);
                await RejectAsync(ErrorCodes.AuthFailed, "The first message must be hello.", CloseCodes.AuthFailed, cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (!envelope.Payload.TryGetProperty("token", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String)
            {
                _log.LogWarning("Rejected client {Remote}: hello has no token", _remote);
                await RejectAsync(ErrorCodes.AuthFailed, "The token is missing.", CloseCodes.AuthFailed, cancellationToken).ConfigureAwait(false);
                return null;
            }

            var token = tokenElement.GetString();
            if (!TokenStore.Matches(_server.ExpectedToken, token))
            {
                _log.LogWarning("Rejected client {Remote}: wrong token", _remote);
                _server.RecordActivity("security", $"Rejected a connection from {_remote}: wrong token.");
                await RejectAsync(ErrorCodes.AuthFailed, "The token was not accepted. Check the token on the desktop.", CloseCodes.AuthFailed, cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (!DeviceInfo.TryRead(envelope.Payload, out var device) || device is null)
            {
                _log.LogWarning("Rejected client {Remote}: invalid device object", _remote);
                await SendErrorAsync(ErrorCodes.InvalidField, "The device object is not valid.", null, cancellationToken).ConfigureAwait(false);
                await CloseQuietlyAsync(CloseCodes.BadMessage, "invalid_device").ConfigureAwait(false);
                return null;
            }

            var peer = new ConnectedPeer(_socket)
            {
                Name = device.Name,
                Kind = device.Kind,
                AppVersion = device.AppVersion,
                Capabilities = device.Capabilities,
                RemoteAddress = _remote,
            };

            await SendWelcomeAsync(peer, cancellationToken).ConfigureAwait(false);
            return peer;
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (_socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idleTimeout.CancelAfter(ProtocolConstants.IdleTimeoutMs);

            ReceivedFrame frame;
            try
            {
                frame = await ReceiveAsync(idleTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _log.LogInformation("Client {Name} idle for {Seconds} s", _peer!.Name, ProtocolConstants.IdleTimeoutMs / 1000);
                await SendDisconnectAsync("idle_timeout", 30_000, cancellationToken).ConfigureAwait(false);
                await CloseQuietlyAsync(CloseCodes.IdleTimeout, "idle_timeout").ConfigureAwait(false);
                return;
            }

            if (frame.Kind == FrameKind.Closed)
            {
                return;
            }

            if (frame.Kind == FrameKind.Binary)
            {
                await SendErrorAsync(ErrorCodes.BadMessage, "Binary frames are reserved in version 1.", null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!Envelope.TryParse(frame.Text!, out var envelope, out var error))
            {
                if (error!.Code == ErrorCodes.UnsupportedVersion)
                {
                    _log.LogWarning("Client {Name} uses a wrong protocol version", _peer!.Name);
                    await RejectAsync(ErrorCodes.UnsupportedVersion, error.Message, CloseCodes.BadMessage, cancellationToken).ConfigureAwait(false);
                    return;
                }

                _badEnvelopes++;
                _log.LogWarning("Bad envelope from {Name}: {Reason}", _peer!.Name, error.Message);
                await SendErrorAsync(error.Code, error.Message, null, cancellationToken).ConfigureAwait(false);
                if (_badEnvelopes >= 2)
                {
                    await CloseQuietlyAsync(CloseCodes.BadMessage, "bad_message").ConfigureAwait(false);
                    return;
                }

                continue;
            }

            using (envelope)
            {
                var keepGoing = await RouteAsync(envelope!, cancellationToken).ConfigureAwait(false);
                if (!keepGoing)
                {
                    return;
                }
            }
        }
    }

    private async Task<bool> RouteAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        switch (envelope.Type)
        {
            case MessageTypes.Hello:
                await SendErrorAsync(ErrorCodes.BadMessage, "hello was already received on this connection.", envelope.Id, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.Ping:
                await HandlePingAsync(envelope, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.Pong:
            case MessageTypes.Ack:
                return true;

            case MessageTypes.Error:
                _log.LogWarning("Client {Name} reported an error: {Message}", _peer!.Name, ReadShortString(envelope.Payload, "message"));
                return true;

            case MessageTypes.FileOffer:
                await HandleFileOfferAsync(envelope, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.MessageSend:
                await HandleMessageSendAsync(envelope, cancellationToken).ConfigureAwait(false);
                return true;

            case MessageTypes.Disconnect:
                await SendDisconnectAsync("client_close", null, cancellationToken).ConfigureAwait(false);
                await CloseQuietlyAsync(CloseCodes.Normal, "client_close").ConfigureAwait(false);
                return false;
        }

        if (MessageTypes.IsStubbed(envelope.Type))
        {
            _log.LogInformation("Type {Type} from {Name} is not implemented yet", envelope.Type, _peer!.Name);
            await SendErrorAsync(ErrorCodes.NotImplemented, $"{envelope.Type} is not implemented in this server build.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (MessageTypes.IsServerOnly(envelope.Type))
        {
            await SendErrorAsync(ErrorCodes.NotAllowed, $"{envelope.Type} is a server-to-client message.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return true;
        }

        _log.LogWarning("Unknown type {Type} from {Name}", envelope.Type, _peer!.Name);
        await SendErrorAsync(ErrorCodes.UnsupportedType, $"Unknown message type '{envelope.Type}'.", envelope.Id, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task HandlePingAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        if (!envelope.Payload.TryGetProperty("nonce", out var nonceElement) || nonceElement.ValueKind != JsonValueKind.String)
        {
            await SendErrorAsync(ErrorCodes.InvalidField, "ping needs a nonce string.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        var nonce = nonceElement.GetString()!;
        if (nonce.Length is < 1 or > 32)
        {
            await SendErrorAsync(ErrorCodes.InvalidField, "The nonce must be 1 to 32 characters.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SendAsync(MessageTypes.Pong, writer => writer.WriteString("nonce", nonce), envelope.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleMessageSendAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        if (!envelope.Payload.TryGetProperty("text", out var textElement) || textElement.ValueKind != JsonValueKind.String)
        {
            await SendErrorAsync(ErrorCodes.InvalidField, "message.send needs a text string.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        var text = textElement.GetString()!.Trim();
        if (text.Length is < 1 or > ProtocolConstants.MaxMessageTextLength)
        {
            await SendErrorAsync(ErrorCodes.LimitExceeded, $"The text must be 1 to {ProtocolConstants.MaxMessageTextLength} characters.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        Guid? target = null;
        if (envelope.Payload.TryGetProperty("to", out var toElement) && toElement.ValueKind != JsonValueKind.Null)
        {
            if (toElement.ValueKind != JsonValueKind.String || !Guid.TryParse(toElement.GetString(), out var parsed))
            {
                await SendErrorAsync(ErrorCodes.InvalidField, "Field 'to' must be a peer UUID or null.", envelope.Id, cancellationToken).ConfigureAwait(false);
                return;
            }

            target = parsed;
        }

        var sender = _peer!;

        ConnectedPeer? receiver = null;
        if (target is { } peerId)
        {
            receiver = _server.Registry.Get(peerId);
            if (receiver is null)
            {
                await SendErrorAsync(ErrorCodes.NotFound, "The target peer is not connected.", envelope.Id, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await SendAsync(MessageTypes.Ack, writer => writer.WriteString("status", "ok"), envelope.Id, cancellationToken).ConfigureAwait(false);
        var preview = text.Length > 160 ? text[..157] + "..." : text;
        _server.RecordActivity("prompt", $"{sender.Name}: {preview}");

        var sentAt = ProtocolConstants.Timestamp(DateTimeOffset.UtcNow);
        var payload = Envelope.Create(MessageTypes.MessageReceived, writer =>
        {
            writer.WriteString("messageId", envelope.Id.ToString("d"));
            writer.WriteString("fromPeerId", sender.PeerId.ToString("d"));
            writer.WriteString("fromName", sender.Name);
            writer.WriteString("text", text);
            writer.WriteString("sentAt", sentAt);
        });

        if (receiver is not null)
        {
            await receiver.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var peer in _server.Registry.Snapshot())
        {
            if (peer.PeerId == sender.PeerId)
            {
                continue;
            }

            try
            {
                await peer.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // The peer left while we were sending.
            }
        }
    }

    private async Task SendWelcomeAsync(ConnectedPeer peer, CancellationToken cancellationToken)
    {
        var peers = _server.Registry.Snapshot();
        await SendAsync(MessageTypes.Welcome, writer =>
        {
            writer.WritePropertyName("server");
            writer.WriteStartObject();
            writer.WriteString("name", _server.ServerName);
            writer.WriteString("version", _server.ServerVersion);
            writer.WriteNumber("protocol", ProtocolConstants.Version);
            writer.WriteNumber("port", _server.BoundPort);
            writer.WritePropertyName("capabilities");
            writer.WriteStartArray();
            foreach (var capability in new[] { "message", "file" })
            {
                writer.WriteStringValue(capability);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WritePropertyName("session");
            writer.WriteStartObject();
            writer.WriteString("sessionId", Guid.NewGuid().ToString("d"));
            writer.WriteString("peerId", peer.PeerId.ToString("d"));
            writer.WriteEndObject();

            writer.WritePropertyName("peers");
            writer.WriteStartArray();
            foreach (var other in peers)
            {
                WritePeer(writer, other);
            }

            writer.WriteEndArray();

            writer.WritePropertyName("limits");
            writer.WriteStartObject();
            writer.WriteNumber("maxFileBytes", ProtocolConstants.MaxFileBytes);
            writer.WriteNumber("maxControlBytes", ProtocolConstants.MaxControlBytes);
            writer.WriteNumber("maxFrameBytes", ProtocolConstants.MaxFrameBytes);
            writer.WriteNumber("voiceFrameMs", ProtocolConstants.VoiceFrameMs);
            writer.WriteNumber("screenMaxFps", ProtocolConstants.ScreenMaxFps);
            writer.WriteEndObject();
        }, envelopeReplyTo: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task BroadcastPresenceAsync(string eventName, ConnectedPeer subject, CancellationToken cancellationToken)
    {
        var peers = _server.Registry.Snapshot();
        if (peers.Count == 0)
        {
            return;
        }

        var json = Envelope.Create(MessageTypes.Presence, writer =>
        {
            writer.WriteString("event", eventName);
            writer.WritePropertyName("peer");
            WritePeer(writer, subject);
            writer.WritePropertyName("peers");
            writer.WriteStartArray();
            foreach (var peer in peers)
            {
                WritePeer(writer, peer);
            }

            writer.WriteEndArray();
        });

        foreach (var peer in peers)
        {
            if (peer.PeerId == subject.PeerId)
            {
                continue;
            }

            try
            {
                await peer.SendAsync(json, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
            {
                // The peer left while we were sending.
            }
        }
    }

    private static void WritePeer(Utf8JsonWriter writer, ConnectedPeer peer)
    {
        writer.WriteStartObject();
        writer.WriteString("peerId", peer.PeerId.ToString("d"));
        writer.WritePropertyName("device");
        writer.WriteStartObject();
        writer.WriteString("kind", peer.Kind);
        writer.WriteString("name", peer.Name);
        writer.WriteString("appVersion", peer.AppVersion);
        writer.WritePropertyName("capabilities");
        writer.WriteStartArray();
        foreach (var capability in peer.Capabilities)
        {
            writer.WriteStringValue(capability);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteString("connectedAt", ProtocolConstants.Timestamp(peer.ConnectedAt));
        writer.WriteString("remoteAddress", peer.RemoteAddress);
        writer.WriteEndObject();
    }

    private Task SendAsync(string type, Action<Utf8JsonWriter>? payload, Guid? envelopeReplyTo, CancellationToken cancellationToken)
    {
        var json = Envelope.Create(type, payload, envelopeReplyTo);
        return _peer is not null
            ? _peer.SendAsync(json, cancellationToken)
            : SendDirectAsync(json, cancellationToken);
    }

    private async Task SendDirectAsync(string json, CancellationToken cancellationToken)
    {
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            // The peer is already gone.
        }
    }

    private Task SendErrorAsync(string code, string message, Guid? of, CancellationToken cancellationToken) =>
        SendAsync(MessageTypes.Error, writer =>
        {
            writer.WriteString("code", code);
            writer.WriteString("message", message);
        }, of, cancellationToken);

    private Task SendDisconnectAsync(string reason, int? reconnectAfterMs, CancellationToken cancellationToken) =>
        SendAsync(MessageTypes.Disconnect, writer =>
        {
            writer.WriteString("reason", reason);
            if (reconnectAfterMs is { } delay)
            {
                writer.WriteNumber("reconnectAfterMs", delay);
            }
        }, null, cancellationToken);

    private async Task RejectAsync(string code, string message, int closeCode, CancellationToken cancellationToken)
    {
        await SendDirectAsync(Envelope.Create(MessageTypes.Reject, writer =>
        {
            writer.WriteString("code", code);
            writer.WriteString("message", message);
        }), cancellationToken).ConfigureAwait(false);
        await CloseQuietlyAsync(closeCode, code).ConfigureAwait(false);
    }

    private async Task CloseQuietlyAsync(int closeCode, string reason)
    {
        if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _socket.CloseAsync((WebSocketCloseStatus)closeCode, reason, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The peer is already gone.
        }
    }

    private async Task<ReceivedFrame> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[8 * 1024];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return new ReceivedFrame(FrameKind.Closed, null);
            }

            stream.Write(buffer, 0, result.Count);
            if (stream.Length > ProtocolConstants.MaxControlBytes)
            {
                await SendErrorAsync(ErrorCodes.LimitExceeded, "The message is larger than the 64 KiB control limit.", null, cancellationToken).ConfigureAwait(false);
                await CloseQuietlyAsync(CloseCodes.BadMessage, "limit_exceeded").ConfigureAwait(false);
                return new ReceivedFrame(FrameKind.Closed, null);
            }

            if (!result.EndOfMessage)
            {
                continue;
            }

            return result.MessageType == WebSocketMessageType.Binary
                ? new ReceivedFrame(FrameKind.Binary, null)
                : new ReceivedFrame(FrameKind.Text, Encoding.UTF8.GetString(stream.ToArray()));
        }
    }

    private static string ReadShortString(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? string.Empty
            : string.Empty;

    private enum FrameKind
    {
        Text,
        Binary,
        Closed,
    }

    private readonly record struct ReceivedFrame(FrameKind Kind, string? Text);
}
