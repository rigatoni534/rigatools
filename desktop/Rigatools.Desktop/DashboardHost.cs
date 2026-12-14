using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Rigatools.Core.Server;
using Rigatools.Desktop.Ai;

namespace Rigatools.Desktop;

public sealed record DashboardServer(
    bool Running,
    string Version,
    string Status,
    int Port,
    string? BindKind,
    string? Address);

public sealed record DashboardUrls(
    string? FileServer,
    string DashboardLocal,
    string? DashboardTailscale,
    string? TailscaleAddress);

public sealed record DashboardPeer(
    string Name,
    string Kind,
    string RemoteAddress,
    DateTimeOffset ConnectedAt);

public sealed record DashboardFile(
    string Name,
    long Size,
    DateTimeOffset CreatedAt,
    string Direction);

public sealed record DashboardActivity(
    DateTimeOffset At,
    string Kind,
    string Summary);

public sealed record DashboardAiRun(
    DateTimeOffset At,
    string Provider,
    string Kind,
    string Status,
    string Summary);

public sealed record DashboardProcessAction(
    DateTimeOffset At,
    string Process,
    string Action,
    string Effect,
    string Status);

public sealed record DashboardState(
    bool Authenticated,
    DashboardServer Server,
    DashboardUrls Urls,
    string? TokenMasked,
    int PeerCount,
    int FileCount,
    long FileBytes,
    IReadOnlyList<DashboardPeer> Peers,
    IReadOnlyList<DashboardFile> Files,
    IReadOnlyList<DashboardActivity> Activity,
    IReadOnlyList<DashboardAiRun> AiRuns,
    IReadOnlyList<DashboardProcessAction> ProcessActions,
    bool McpEnabled,
    bool McpCommandEnabled);

/// <summary>
/// The read-mostly local dashboard. It binds loopback and the Tailscale address only.
/// The token becomes a short-lived HttpOnly session, or can be sent as X-Rigatools-Token.
/// </summary>
public sealed class DashboardHost : IAsyncDisposable
{
    public const int DefaultPort = 6868;

    /// <summary>The port this host is bound to. Normal app hosts use 6868.</summary>
    public int Port { get; }
    public const int ActivityCapacity = 200;
    private const string CookieName = "rigatools_dashboard";
    private const string TokenHeader = "X-Rigatools-Token";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Func<RigatoolsServer?> _server;
    private readonly Func<string> _token;
    private readonly McpControlService? _mcp;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> _sessions = new();
    private readonly ConcurrentQueue<DashboardAiRun> _aiRuns = new();
    private readonly ConcurrentQueue<DashboardProcessAction> _processActions = new();
    private WebApplication? _app;
    private (IPAddress Address, string Name)? _tailscale;

    public DashboardHost(
        Func<RigatoolsServer?> server,
        Func<string> token,
        ILoggerFactory loggerFactory,
        McpControlService? mcp = null,
        int port = DefaultPort)
    {
        _server = server;
        _token = token;
        _mcp = mcp;
        _log = loggerFactory.CreateLogger("Rigatools.Dashboard");
        Port = port;
    }

    public void RecordAiRun(string provider, string kind, string status, string summary)
    {
        _aiRuns.Enqueue(new DashboardAiRun(DateTimeOffset.UtcNow, provider, kind, status, summary));
        while (_aiRuns.Count > 100 && _aiRuns.TryDequeue(out _))
        {
        }
    }

    public void RecordProcessAction(string process, string action, string effect, string status)
    {
        _processActions.Enqueue(new DashboardProcessAction(DateTimeOffset.UtcNow, process, action, effect, status));
        while (_processActions.Count > 100 && _processActions.TryDequeue(out _))
        {
        }
    }

    public string LocalUrl => $"http://localhost:{Port}";
    public string? TailscaleUrl => _tailscale is { } tail
        ? $"http://{FormatHost(tail.Address)}:{Port}"
        : null;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_app is not null)
        {
            return;
        }

        _tailscale = BindAddressPolicy.FindTailscale();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, Port);
            if (_tailscale is { } tail)
            {
                options.Listen(tail.Address, Port);
            }
        });

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            var queryToken = context.Request.Query["token"].ToString();
            if (TokenStore.Matches(_token(), queryToken))
            {
                var id = CreateSession();
                context.Response.Cookies.Append(CookieName, id, CookieOptions());
                if (context.Request.Path == "/" && context.Request.Query.ContainsKey("token"))
                {
                    context.Response.Redirect("/");
                    return;
                }
            }

            await next();
        });

        app.MapGet("/", (HttpContext context) => SendAsset(context, "index.html", "text/html; charset=utf-8", false));
        app.MapGet("/assets/{name}", (string name, HttpContext context) =>
        {
            var asset = name switch
            {
                "mdui.css" => ("mdui.css", "text/css; charset=utf-8"),
                "mdui.global.js" => ("mdui.global.js", "text/javascript; charset=utf-8"),
                "dashboard.css" => ("dashboard.css", "text/css; charset=utf-8"),
                "dashboard.js" => ("dashboard.js", "text/javascript; charset=utf-8"),
                "favicon.png" => ("favicon.png", "image/png"),
                _ => (null, null),
            };

            return asset.Item1 is null || asset.Item2 is null
                ? Results.NotFound()
                : SendAsset(context, asset.Item1, asset.Item2, true);
        });

        app.MapGet("/api/state", (HttpContext context) =>
            Results.Json(BuildState(IsAuthorized(context)), JsonOptions));

        app.MapGet("/api/token", (HttpContext context) =>
            IsAuthorized(context)
                ? Results.Json(new { token = _token() }, JsonOptions)
                : Results.Json(new { error = "auth_failed" }, JsonOptions, statusCode: StatusCodes.Status401Unauthorized));

        app.MapPost("/mcp", HandleMcpAsync);

        app.MapPost("/api/login", async (HttpContext context) =>
        {
            string? token = null;
            try
            {
                using var document = await JsonDocument.ParseAsync(context.Request.Body);
                if (document.RootElement.TryGetProperty("token", out var value) && value.ValueKind == JsonValueKind.String)
                {
                    token = value.GetString();
                }
            }
            catch (JsonException)
            {
                // Bad input is the same as a bad token.
            }

            if (!TokenStore.Matches(_token(), token))
            {
                return Results.Json(new { error = "auth_failed" }, JsonOptions, statusCode: StatusCodes.Status401Unauthorized);
            }

            context.Response.Cookies.Append(CookieName, CreateSession(), CookieOptions());
            return Results.NoContent();
        });

        app.MapFallback(() => Results.Json(new { error = "not_found" }, JsonOptions,
            statusCode: StatusCodes.Status404NotFound));

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Cannot listen on port {Port}. {ex.Message}", ex);
        }

        _app = app;
        _log.LogInformation("Dashboard on {Local} and {Tailscale}", LocalUrl, TailscaleUrl ?? "(loopback only)");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _app.StopAsync(timeout.Token).ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        _app = null;
    }

    private DashboardState BuildState(bool authenticated)
    {
        var server = _server();
        var running = server?.IsRunning == true;
        BindDecision? bind = running ? server!.Bind : null;
        var tail = _tailscale?.Address;
        var serverUrl = running
            ? $"http://{FormatHost(bind!.Address)}:{server!.BoundPort}"
            : null;

        var peers = authenticated && running
            ? server!.Peers.Select(peer => new DashboardPeer(
                peer.Name,
                peer.Kind,
                peer.RemoteAddress,
                peer.ConnectedAt)).ToArray()
            : [];

        var files = authenticated && running
            ? server!.Files.List().Select(file => new DashboardFile(
                file.Name,
                file.Size,
                file.CreatedAt,
                file.Direction)).ToArray()
            : [];

        var activity = authenticated && running
            ? server!.RecentActivity.Select(item => new DashboardActivity(
                item.At,
                item.Kind,
                item.Summary)).ToArray()
            : [];

        var token = _token();
        var masked = authenticated
            ? $"{token[..4]}…{token[^4..]}"
            : null;
        var aiRuns = authenticated ? _aiRuns.ToArray() : [];
        var processActions = authenticated ? _processActions.ToArray() : [];
        var mcp = _mcp;
        var mcpEnabled = mcp is not null && mcp.Settings.ServerEnabled;
        var mcpCommandEnabled = mcp?.Settings.CommandEnabled == true;

        return new DashboardState(
            authenticated,
            new DashboardServer(
                running,
                running ? server!.Version : "0.1.0",
                running ? "running" : "stopped",
                running ? server!.BoundPort : 6767,
                running ? bind!.Kind.ToString() : null,
                running ? bind!.Address.ToString() : null),
            new DashboardUrls(
                serverUrl,
                LocalUrl,
                TailscaleUrl,
                tail is null ? null : tail.ToString()),
            masked,
            peers.Length,
            files.Length,
            files.Sum(file => file.Size),
            peers,
            files,
            activity,
            aiRuns,
            processActions,
            mcpEnabled,
            mcpCommandEnabled);
    }

    private async Task HandleMcpAsync(HttpContext context)
    {
        var supplied = context.Request.Headers[TokenHeader].ToString();
        if (string.IsNullOrWhiteSpace(supplied))
        {
            var authorization = context.Request.Headers.Authorization.ToString();
            supplied = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? authorization[7..].Trim()
                : "";
        }

        if (!TokenStore.Matches(_token(), supplied))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "auth_failed" });
            return;
        }

        if (_mcp is null || !_mcp.Settings.ServerEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = "mcp_disabled" });
            return;
        }

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "invalid_json" });
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (!root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
            {
                await WriteMcpErrorAsync(context, null, -32600, "Invalid Request");
                return;
            }

            JsonNode? id = root.TryGetProperty("id", out var idElement) ? JsonNode.Parse(idElement.GetRawText()) : null;
            var method = methodElement.GetString();

            if (method == "initialize")
            {
                var response = McpResponse(id, new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "Rigatools",
                        ["version"] = _server()?.Version ?? "0.1.0",
                    },
                });
                await WriteMcpAsync(context, response);
                return;
            }

            if (method == "notifications/initialized")
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            if (method == "tools/list")
            {
                await WriteMcpAsync(context, McpResponse(id, _mcp.ToolsList()));
                return;
            }

            if (method == "tools/call")
            {
                if (!root.TryGetProperty("params", out var parameters) ||
                    !parameters.TryGetProperty("name", out var nameElement) ||
                    nameElement.ValueKind != JsonValueKind.String)
                {
                    await WriteMcpErrorAsync(context, id, -32602, "Invalid params");
                    return;
                }

                var arguments = parameters.TryGetProperty("arguments", out var argumentsElement)
                    ? argumentsElement.Clone()
                    : default;
                var result = await _mcp.InvokeAsync(nameElement.GetString()!, arguments, context.RequestAborted);
                var content = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = result.Text },
                };
                if (result.ImageBase64 is not null)
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["mimeType"] = "image/png",
                        ["data"] = result.ImageBase64,
                    });
                }

                await WriteMcpAsync(context, McpResponse(id, new JsonObject
                {
                    ["content"] = content,
                    ["isError"] = result.IsError,
                }));
                return;
            }

            await WriteMcpErrorAsync(context, id, -32601, "Method not found");
        }
    }

    private static JsonObject McpResponse(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static async Task WriteMcpErrorAsync(HttpContext context, JsonNode? id, int code, string message)
    {
        await WriteMcpAsync(context, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        });
    }

    private static async Task WriteMcpAsync(HttpContext context, JsonObject response)
    {
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(response.ToJsonString());
    }

    private bool IsAuthorized(HttpContext context)
    {
        if (TokenStore.Matches(_token(), context.Request.Headers[TokenHeader].ToString()))
        {
            return true;
        }

        if (!context.Request.Cookies.TryGetValue(CookieName, out var id) ||
            !_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        if (session.Expires < DateTimeOffset.UtcNow || !TokenStore.Matches(session.Token, _token()))
        {
            _sessions.TryRemove(id, out _);
            return false;
        }

        return true;
    }

    private string CreateSession()
    {
        CleanupSessions();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _sessions[id] = (_token(), DateTimeOffset.UtcNow + SessionLifetime);
        return id;
    }

    private void CleanupSessions()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in _sessions.Where(pair => pair.Value.Expires < now).ToArray())
        {
            _sessions.TryRemove(item.Key, out _);
        }
    }

    private static CookieOptions CookieOptions() => new()
    {
        HttpOnly = true,
        IsEssential = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = SessionLifetime,
    };

    private static IResult SendAsset(HttpContext context, string name, string contentType, bool cache)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var stream = assembly.GetManifestResourceStream($"Rigatools.Desktop.Dashboard.{name}");
        if (stream is null)
        {
            return Results.NotFound();
        }

        context.Response.Headers.CacheControl = cache ? "public, max-age=3600" : "no-store";
        return Results.Stream(stream, contentType);
    }

    private static string FormatHost(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{address}]"
            : address.ToString();
}
