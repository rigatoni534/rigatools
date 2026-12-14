using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Rigatools.Desktop.Ai;

public sealed record ClientTransfer(string Name, long Size, string Direction, string CreatedAt);

/// <summary>A small Rigatools client: hello, messages, and the server file list.</summary>
public sealed class DesktopClientService : IAsyncDisposable
{
    private readonly ILogger _log;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _readCancellation;
    private Task? _readTask;
    private string _token = "";

    public DesktopClientService(ILoggerFactory loggerFactory)
    {
        _log = loggerFactory.CreateLogger("Rigatools.DesktopClient");
    }

    public bool IsConnected => _socket?.State == WebSocketState.Open;
    public IReadOnlyList<ClientTransfer> Files { get; private set; } = [];

    public event Action<string>? StatusChanged;
    public event Action<string>? MessageReceived;
    public event Action? FilesChanged;

    public async Task ConnectAsync(string address, string token, string name, CancellationToken cancellationToken = default)
    {
        await DisconnectAsync().ConfigureAwait(false);

        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps &&
             uri.Scheme != "ws" && uri.Scheme != "wss"))
        {
            throw new ArgumentException("Use an address such as http://127.0.0.1:6767.");
        }

        var httpBase = new UriBuilder(uri)
        {
            Scheme = uri.Scheme is "ws" or "wss" ? (uri.Scheme == "wss" ? "https" : "http") : uri.Scheme,
            Path = "/",
            Query = "",
        }.Uri;

        var wsBase = new UriBuilder(httpBase)
        {
            Scheme = httpBase.Scheme == "https" ? "wss" : "ws",
            Path = "/ws",
        }.Uri;

        _token = token;
        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(wsBase, cancellationToken).ConfigureAwait(false);
        await SendJsonAsync(new
        {
            v = 1,
            type = "hello",
            id = Guid.NewGuid().ToString("d"),
            ts = DateTimeOffset.UtcNow.ToString("O"),
            payload = new
            {
                token,
                device = new
                {
                    kind = "desktop",
                    name,
                    appVersion = "0.1.0",
                    capabilities = new[] { "message", "file" },
                },
            },
        }, cancellationToken).ConfigureAwait(false);

        _readCancellation = new CancellationTokenSource();
        _readTask = ReadLoopAsync(_readCancellation.Token);
        StatusChanged?.Invoke("Connected. Waiting for the server greeting.");
        await RefreshFilesAsync(httpBase.ToString(), token, cancellationToken).ConfigureAwait(false);
        _log.LogInformation("Desktop client connected to {Address}", httpBase);
    }

    public async Task SendMessageAsync(string text, CancellationToken cancellationToken = default)
    {
        if (_socket is not { State: WebSocketState.Open })
        {
            throw new InvalidOperationException("Connect to a server first.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        await SendJsonAsync(new
        {
            v = 1,
            type = "message.send",
            id = Guid.NewGuid().ToString("d"),
            ts = DateTimeOffset.UtcNow.ToString("O"),
            payload = new { text, to = (string?)null },
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshFilesAsync(string address, string token, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("Use an address such as http://127.0.0.1:6767.");
        }

        var baseUri = new UriBuilder(uri)
        {
            Scheme = uri.Scheme is "ws" or "wss" ? (uri.Scheme == "wss" ? "https" : "http") : uri.Scheme,
            Path = "/",
            Query = "",
        }.Uri;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.Add("X-Rigatools-Token", token);
        var response = await http.GetAsync(new Uri(baseUri, "files"), cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"The server returned {(int)response.StatusCode} for the file list.");
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        if (document.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            Files = files.EnumerateArray().Select(file => new ClientTransfer(
                file.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                file.TryGetProperty("size", out var s) ? s.GetInt64() : 0,
                file.TryGetProperty("direction", out var d) ? d.GetString() ?? "" : "",
                file.TryGetProperty("createdAt", out var c) ? c.GetString() ?? "" : "")).ToArray();
            FilesChanged?.Invoke();
        }
    }

    public async Task DisconnectAsync()
    {
        _readCancellation?.Cancel();
        try
        {
            if (_socket is { State: WebSocketState.Open })
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (WebSocketException)
        {
            // The socket is already gone.
        }

        if (_readTask is not null)
        {
            try
            {
                await _readTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
        }

        _socket?.Dispose();
        _socket = null;
        _readCancellation?.Dispose();
        _readCancellation = null;
        _readTask = null;
        Files = [];
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);

    private async Task SendJsonAsync(object payload, CancellationToken cancellationToken)
    {
        if (_socket is null)
        {
            throw new InvalidOperationException("The client is not connected.");
        }

        var json = JsonSerializer.Serialize(payload);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var stream = new MemoryStream();
        try
        {
            while (!cancellationToken.IsCancellationRequested && _socket is { State: WebSocketState.Open })
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                stream.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                var json = Encoding.UTF8.GetString(stream.ToArray());
                stream.SetLength(0);
                HandleMessage(json);
            }
        }
        catch (OperationCanceledException)
        {
            // Disconnect.
        }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            StatusChanged?.Invoke($"Disconnected: {ex.Message}");
        }
    }

    private void HandleMessage(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
            var payload = root.TryGetProperty("payload", out var payloadElement) ? payloadElement : default;
            switch (type)
            {
                case "welcome":
                    StatusChanged?.Invoke("Connected and paired.");
                    break;
                case "message.received":
                    var from = payload.TryGetProperty("fromName", out var fromElement) ? fromElement.GetString() : "Server";
                    var text = payload.TryGetProperty("text", out var textElement) ? textElement.GetString() : "";
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        MessageReceived?.Invoke($"{from}: {text}");
                    }
                    break;
                case "ack":
                    StatusChanged?.Invoke("Message accepted by the server.");
                    break;
                case "presence":
                    StatusChanged?.Invoke("Peer presence changed.");
                    break;
                case "error":
                    StatusChanged?.Invoke("Server error: " + payload.GetRawText());
                    break;
            }
        }
        catch (JsonException)
        {
            StatusChanged?.Invoke("The server sent a message that Rigatools did not understand.");
        }
    }
}
