using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rigatools.Core.Protocol;

namespace Rigatools.Core.Server;

/// <summary>
/// The port 6767 server from shared/protocol.md version 1.
/// It implements the handshake, presence, messages, ping/pong, disconnect and file transfer.
/// Voice, screen and input answer with not_implemented until their handlers land.
/// </summary>
public sealed class RigatoolsServer : IAsyncDisposable
{
    private static readonly string DefaultReceiveFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "Rigatools");

    private readonly ServerOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly PeerRegistry _peers = new();
    private readonly ServerActivityLog _activity = new();
    private WebApplication? _app;
    private BindDecision? _bind;
    private int _boundPort;

    public RigatoolsServer(ServerOptions options, ILoggerFactory? loggerFactory = null)
    {
        _options = options;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _log = _loggerFactory.CreateLogger("Rigatools.Server");

        if (options.Token is not null)
        {
            if (!TokenStore.IsWellFormed(options.Token))
            {
                throw new ArgumentException("The token must be 26 lowercase base32 characters.", nameof(options));
            }

            Token = options.Token;
        }
        else
        {
            var store = new TokenStore(options.TokenDirectory);
            Token = store.LoadOrCreate();
            TokenPath = store.FilePath;
        }

        Files = new FileStore(options.ReceiveFolder ?? DefaultReceiveFolder, _log);
    }

    public string Token { get; }

    /// <summary>Path of the token file, or null when the token came from options.</summary>
    public string? TokenPath { get; }

    public int BoundPort => _boundPort;

    public BindDecision Bind => _bind ?? throw new InvalidOperationException("The server has not started.");

    public IReadOnlyList<ConnectedPeer> Peers => _peers.Snapshot();

    public bool IsRunning => _app is not null;

    public string Version => _options.Version;

    public FileStore Files { get; }

    /// <summary>The latest in-memory server events. Nothing here is written to disk.</summary>
    public IReadOnlyList<ServerActivity> RecentActivity => _activity.Snapshot();

    public event EventHandler<FileActivityEventArgs>? FileReceived;
    public event EventHandler<FileActivityEventArgs>? FileDownloaded;
    public event EventHandler<ServerErrorEventArgs>? ServerError;

    /// <summary>Folder that receives uploads. Can change while the server runs.</summary>
    public string ReceiveFolder
    {
        get => Files.ReceiveFolder;
        set => Files.ChangeFolder(value);
    }

    /// <summary>Raised after a client joins or leaves.</summary>
    public event EventHandler? PeersChanged;

    internal string ExpectedToken => Token;
    internal PeerRegistry Registry => _peers;
    internal string ServerName => _options.ServerName;
    internal string ServerVersion => _options.Version;

    internal void NotifyPeersChanged() => PeersChanged?.Invoke(this, EventArgs.Empty);

    internal void RecordActivity(string kind, string summary) => _activity.Add(kind, summary);

    internal void ReportError(string message)
    {
        _activity.Add("error", message);
        ServerError?.Invoke(this, new ServerErrorEventArgs(message));
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_app is not null)
        {
            throw new InvalidOperationException("The server is already running.");
        }

        var decision = BindAddressPolicy.Resolve(_options);
        if (decision.Warning is not null)
        {
            _log.LogWarning("{Warning}", decision.Warning);
        }

        if (decision.Kind == BindKind.Forced)
        {
            _log.LogWarning(
                "PLAIN TEXT on {Address}:{Port}. This address is not Tailscale. Anyone who can reach it can connect and the token is the only protection.",
                decision.Address,
                decision.Port);
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://{FormatHost(decision.Address)}:{decision.Port}");

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        MapRoutes(app);

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw new BindRejectedException($"Cannot listen on {decision.Address}:{decision.Port}. {ex.Message}");
        }

        _app = app;
        _bind = decision;
        _boundPort = app.Urls.Select(url => new Uri(url).Port).FirstOrDefault(port => port > 0);
        if (_boundPort == 0)
        {
            _boundPort = decision.Port;
        }

        _log.LogInformation(
            "Listening on {Address}:{Port} ({Kind}). Files: {Folder}. Token file: {TokenFile}",
            decision.Address,
            _boundPort,
            decision.Kind,
            Files.ReceiveFolder,
            TokenPath ?? "(from options)");

        RecordActivity("server", $"Server started on {decision.Address}:{_boundPort} ({decision.Kind}).");
    }

    public async Task StopAsync()
    {
        if (_app is null)
        {
            return;
        }

        foreach (var peer in _peers.Snapshot())
        {
            await peer.SendDisconnectAndCloseAsync("server_shutdown", CancellationToken.None).ConfigureAwait(false);
        }

        try
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _app.StopAsync(stopTimeout.Token).ConfigureAwait(false);
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
            _log.LogInformation("Server stopped");
            RecordActivity("server", "Server stopped.");
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void MapRoutes(WebApplication app)
    {
        app.MapGet("/health", () => Results.Json(new
        {
            v = ProtocolConstants.Version,
            app = "Rigatools",
            version = _options.Version,
            status = "ok",
        }));

        app.Map("/ws", HandleWebSocketAsync);

        app.MapGet("/files", ListFilesAsync);
        app.MapPut("/files/{transferId}", UploadFileAsync);
        app.MapGet("/files/{transferId}", DownloadFileAsync);
        app.MapDelete("/files/{transferId}", DeleteFileAsync);

        app.MapFallback(() => Results.Json(
            new { v = ProtocolConstants.Version, error = "not_found" },
            statusCode: StatusCodes.Status404NotFound));
    }

    private bool IsAuthorized(HttpContext context)
    {
        var token = context.Request.Headers["X-Rigatools-Token"].ToString();
        if (TokenStore.Matches(Token, token))
        {
            return true;
        }

        var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        _log.LogWarning(
            "Rejected {Method} {Path} from {Remote}: wrong or missing token",
            context.Request.Method,
            context.Request.Path,
            remote);
        RecordActivity("security", $"Rejected {context.Request.Method} {context.Request.Path} from {remote}: wrong token.");
        return false;
    }

    private static Task WriteErrorAsync(HttpContext context, string code, int status)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { v = ProtocolConstants.Version, error = code });
    }

    private async Task ListFilesAsync(HttpContext context)
    {
        if (!IsAuthorized(context))
        {
            await WriteErrorAsync(context, ErrorCodes.AuthFailed, StatusCodes.Status401Unauthorized).ConfigureAwait(false);
            return;
        }

        var entries = Files.List();
        RecordActivity("request", $"{context.Connection.RemoteIpAddress} listed {entries.Count} files.");
        var files = entries.Select(entry => new
        {
            transferId = entry.TransferId,
            name = entry.Name,
            size = entry.Size,
            sha256 = entry.Sha256,
            createdAt = ProtocolConstants.Timestamp(entry.CreatedAt),
            direction = entry.Direction,
        });

        await context.Response.WriteAsJsonAsync(new
        {
            v = ProtocolConstants.Version,
            files,
        }).ConfigureAwait(false);
    }

    private async Task UploadFileAsync(HttpContext context, string transferId)
    {
        if (!IsAuthorized(context))
        {
            await WriteErrorAsync(context, ErrorCodes.AuthFailed, StatusCodes.Status401Unauthorized).ConfigureAwait(false);
            return;
        }

        if (!Guid.TryParse(transferId, out var id) || !Files.TryGetOffer(id, out var pending) || pending is null)
        {
            await WriteErrorAsync(context, ErrorCodes.NotFound, StatusCodes.Status404NotFound).ConfigureAwait(false);
            return;
        }

        if (context.Request.ContentLength is not { } length)
        {
            await WriteErrorAsync(context, ErrorCodes.InvalidField, StatusCodes.Status411LengthRequired).ConfigureAwait(false);
            return;
        }

        if (length != pending.Size)
        {
            await WriteErrorAsync(context, "size_mismatch", StatusCodes.Status400BadRequest).ConfigureAwait(false);
            return;
        }

        if (!Files.TryClaim(id, out pending) || pending is null)
        {
            await WriteErrorAsync(context, ErrorCodes.NotFound, StatusCodes.Status404NotFound).ConfigureAwait(false);
            return;
        }

        var result = await Files.SaveAsync(pending, context.Request.Body, context.RequestAborted).ConfigureAwait(false);
        if (result.Entry is null)
        {
            var error = result.Error ?? "io_error";
            await NotifyFileFailedAsync(pending, error).ConfigureAwait(false);
            var status = error == "limit_exceeded" ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest;
            await WriteErrorAsync(context, error, status).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        await context.Response.WriteAsJsonAsync(new
        {
            v = ProtocolConstants.Version,
            transferId = result.Entry.TransferId,
            name = result.Entry.Name,
            size = result.Entry.Size,
            sha256 = result.Entry.Sha256,
        }).ConfigureAwait(false);

        var peerName = _peers.Get(pending.PeerId)?.Name;
        RecordActivity("upload", $"{peerName ?? "A client"} uploaded {result.Entry.Name} ({result.Entry.Size} bytes).");
        FileReceived?.Invoke(this, new FileActivityEventArgs(result.Entry, peerName));

        await NotifyFileReceivedAsync(pending, result.Entry).ConfigureAwait(false);
        await NotifyAckAsync(pending).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(HttpContext context, string transferId)
    {
        if (!IsAuthorized(context))
        {
            await WriteErrorAsync(context, ErrorCodes.AuthFailed, StatusCodes.Status401Unauthorized).ConfigureAwait(false);
            return;
        }

        var entry = Files.Get(transferId);
        var path = entry is null ? null : Files.PathFor(entry);
        if (entry is null || path is null)
        {
            await WriteErrorAsync(context, ErrorCodes.NotFound, StatusCodes.Status404NotFound).ConfigureAwait(false);
            return;
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous);

        context.Response.ContentType = "application/octet-stream";
        context.Response.Headers["Content-Disposition"] = $"attachment; filename*=UTF-8''{Uri.EscapeDataString(entry.Name)}";

        context.Response.Headers["Accept-Ranges"] = "bytes";
        var rangeHeader = context.Request.Headers.Range.ToString();
        if (!string.IsNullOrWhiteSpace(rangeHeader) && !TryParseRange(rangeHeader, entry.Size, out _, out _))
        {
            context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            context.Response.Headers.ContentRange = $"bytes */{entry.Size}";
            return;
        }

        if (TryParseRange(rangeHeader, entry.Size, out var start, out var end))
        {
            var length = end - start + 1;
            context.Response.StatusCode = StatusCodes.Status206PartialContent;
            context.Response.Headers.ContentRange = $"bytes {start}-{end}/{entry.Size}";
            context.Response.ContentLength = length;
            stream.Seek(start, SeekOrigin.Begin);
            await CopyRangeAsync(stream, context.Response.Body, length, context.RequestAborted).ConfigureAwait(false);
            NotifyDownloaded(entry, context);
            return;
        }

        context.Response.ContentLength = entry.Size;
        await stream.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
        NotifyDownloaded(entry, context);
    }

    private async Task DeleteFileAsync(HttpContext context, string transferId)
    {
        if (!IsAuthorized(context))
        {
            await WriteErrorAsync(context, ErrorCodes.AuthFailed, StatusCodes.Status401Unauthorized).ConfigureAwait(false);
            return;
        }

        if (!Files.Delete(transferId))
        {
            await WriteErrorAsync(context, ErrorCodes.NotFound, StatusCodes.Status404NotFound).ConfigureAwait(false);
            return;
        }

        RecordActivity("request", $"{context.Connection.RemoteIpAddress} deleted file {transferId}.");
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private void NotifyDownloaded(FileEntry entry, HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        RecordActivity("download", $"Downloaded {entry.Name} ({entry.Size} bytes) to {remote}.");
        FileDownloaded?.Invoke(this, new FileActivityEventArgs(entry));
    }

    private async Task NotifyFileReceivedAsync(PendingUpload pending, FileEntry entry)
    {
        await NotifyPeerAsync(pending.PeerId, MessageTypes.FileReceived, pending.OfferId, writer =>
        {
            writer.WriteString("transferId", entry.TransferId);
            writer.WriteString("name", entry.Name);
            writer.WriteNumber("size", entry.Size);
            writer.WriteString("sha256", entry.Sha256);
            writer.WriteString("savedPath", Path.Combine(Files.ReceiveFolder, entry.Name));
            writer.WriteString("fromPeerId", pending.PeerId.ToString("d"));
        }).ConfigureAwait(false);
    }

    private Task NotifyFileFailedAsync(PendingUpload pending, string reason) =>
        NotifyPeerAsync(pending.PeerId, MessageTypes.FileFailed, pending.OfferId,
            writer => writer.WriteString("reason", reason));

    private Task NotifyAckAsync(PendingUpload pending) =>
        NotifyPeerAsync(pending.PeerId, MessageTypes.Ack, pending.OfferId,
            writer => writer.WriteString("status", "ok"));

    private async Task NotifyPeerAsync(Guid peerId, string type, Guid? replyTo, Action<Utf8JsonWriter> write)
    {
        var peer = _peers.Get(peerId);
        if (peer is null)
        {
            return;
        }

        try
        {
            await peer.SendAsync(Envelope.Create(type, write, replyTo), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            // The peer left.
        }
    }

    private static bool TryParseRange(string header, long size, out long start, out long end)
    {
        start = 0;
        end = 0;

        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var value = header["bytes=".Length..].Trim();
        if (value.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        var parts = value.Split('-', 2);
        if (parts.Length != 2 || size <= 0)
        {
            return false;
        }

        if (parts[0].Length == 0)
        {
            if (!long.TryParse(parts[1], out var suffix) || suffix <= 0)
            {
                return false;
            }

            start = Math.Max(0, size - suffix);
            end = size - 1;
            return true;
        }

        if (!long.TryParse(parts[0], out start) || start < 0 || start >= size)
        {
            return false;
        }

        end = size - 1;
        if (parts[1].Length > 0 && (!long.TryParse(parts[1], out end) || end < start))
        {
            return false;
        }

        end = Math.Min(end, size - 1);
        return true;
    }

    private static async Task CopyRangeAsync(Stream source, Stream destination, long length, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        while (length > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            length -= read;
        }
    }

    private async Task HandleWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { v = ProtocolConstants.Version, error = "bad_request" })
                .ConfigureAwait(false);
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var session = new ClientSession(
            this,
            socket,
            remote,
            _loggerFactory.CreateLogger("Rigatools.Session"));

        try
        {
            await session.RunAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Session from {Remote} failed", remote);
            ReportError($"Session from {remote} failed: {ex.Message}");
        }
    }

    private static string FormatHost(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
}
