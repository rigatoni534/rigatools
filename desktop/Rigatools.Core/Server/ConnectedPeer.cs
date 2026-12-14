using System.Net.WebSockets;
using System.Text;
using Rigatools.Core.Protocol;

namespace Rigatools.Core.Server;

/// <summary>One authenticated connection. SendAsync is safe to call from several sessions.</summary>
public sealed class ConnectedPeer
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public ConnectedPeer(WebSocket socket)
    {
        Socket = socket;
    }

    public Guid PeerId { get; } = Guid.NewGuid();
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public required string AppVersion { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public required string RemoteAddress { get; init; }
    public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;

    internal WebSocket Socket { get; }

    internal async Task SendAsync(string json, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    internal async Task SendDisconnectAndCloseAsync(string reason, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(
                Envelope.Create(MessageTypes.Disconnect, writer => writer.WriteString("reason", reason)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // The peer is already gone.
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Socket.CloseOutputAsync((WebSocketCloseStatus)CloseCodes.GoingAway, reason, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The peer is already gone.
        }
    }
}
