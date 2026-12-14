using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rigatools.Core.Protocol;

namespace Rigatools.Core.Server;

/// <summary>
/// The port 6767 server from shared/protocol.md version 1.
/// Version 1 of this class implements the handshake, presence, messages, ping/pong and disconnect.
/// Feature messages answer with not_implemented until their handlers land.
/// </summary>
public sealed class RigatoolsServer : IAsyncDisposable
{
    private readonly ServerOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly PeerRegistry _peers = new();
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
    }

    public string Token { get; }

    /// <summary>Path of the token file, or null when the token came from options.</summary>
    public string? TokenPath { get; }

    public int BoundPort => _boundPort;

    public BindDecision Bind => _bind ?? throw new InvalidOperationException("The server has not started.");

    public IReadOnlyList<ConnectedPeer> Peers => _peers.Snapshot();

    internal string ExpectedToken => Token;
    internal PeerRegistry Registry => _peers;
    internal string ServerName => _options.ServerName;
    internal string ServerVersion => _options.Version;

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
            "Listening on {Address}:{Port} ({Kind}). Token file: {TokenFile}",
            decision.Address,
            _boundPort,
            decision.Kind,
            TokenPath ?? "(from options)");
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

        app.MapGet("/files", () => NotImplementedResult());
        app.MapMethods("/files/{transferId}", ["GET", "PUT", "DELETE"], () => NotImplementedResult());
        app.MapFallback(() => Results.Json(
            new { v = ProtocolConstants.Version, error = "not_found" },
            statusCode: StatusCodes.Status404NotFound));
    }

    private static IResult NotImplementedResult() => Results.Json(
        new { v = ProtocolConstants.Version, error = ErrorCodes.NotImplemented },
        statusCode: StatusCodes.Status501NotImplemented);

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
        }
    }

    private static string FormatHost(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
}
