using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rigatools.Core.Protocol;
using Rigatools.Core.Server;

namespace Rigatools.Tests;

internal sealed class TestLogs : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public ILogger CreateLogger(string categoryName) => new TestLogger(this, categoryName);

    public void Dispose()
    {
    }

    public bool Contains(string text) => Messages.Any(message => message.Contains(text, StringComparison.OrdinalIgnoreCase));

    private sealed class TestLogger(TestLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Messages.Enqueue($"{category}: {formatter(state, exception)}");
    }
}

internal sealed class ServerHarness : IAsyncDisposable
{
    private readonly ILoggerFactory _loggerFactory;

    private ServerHarness()
    {
        _loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(Logs);
        });

        ReceiveFolder = Path.Combine(Path.GetTempPath(), "rigatools-tests", Guid.NewGuid().ToString("n"));

        Server = new RigatoolsServer(
            new ServerOptions
            {
                Port = 0,
                BindAddress = "127.0.0.1",
                Token = Token,
                Version = "test",
                ServerName = "TEST-HOST",
                ReceiveFolder = ReceiveFolder,
            },
            _loggerFactory);
    }

    public TestLogs Logs { get; } = new();
    public string Token { get; } = TokenStore.CreateToken();
    public RigatoolsServer Server { get; }
    public string ReceiveFolder { get; }

    public string WebSocketUrl => $"ws://127.0.0.1:{Server.BoundPort}/ws";
    public string HealthUrl => $"http://127.0.0.1:{Server.BoundPort}/health";
    public string FilesUrl => $"http://127.0.0.1:{Server.BoundPort}/files";

    public static async Task<ServerHarness> StartAsync()
    {
        var harness = new ServerHarness();
        await harness.Server.StartAsync();
        return harness;
    }

    /// <summary>An HTTP client. Without a token it is a caller that should get 401.</summary>
    public HttpClient CreateHttp(bool withToken = true)
    {
        var http = new HttpClient();
        if (withToken)
        {
            http.DefaultRequestHeaders.Add("X-Rigatools-Token", Token);
        }

        return http;
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        _loggerFactory.Dispose();

        try
        {
            if (Directory.Exists(ReceiveFolder))
            {
                Directory.Delete(ReceiveFolder, recursive: true);
            }
        }
        catch (IOException)
        {
            // The temp folder stays and Windows cleans it later.
        }
    }
}

internal static class Ws
{
    public static async Task<ClientWebSocket> ConnectAndHelloAsync(ServerHarness harness, string? token = null, string name = "Test phone", string[]? capabilities = null)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(harness.WebSocketUrl), CancellationToken.None);
        await SendAsync(socket, Hello(token ?? harness.Token, name, capabilities));
        return socket;
    }

    public static string Hello(string token, string name = "Test phone", string[]? capabilities = null) =>
        Envelope.Create(MessageTypes.Hello, writer =>
        {
            writer.WriteString("token", token);
            writer.WritePropertyName("device");
            writer.WriteStartObject();
            writer.WriteString("kind", "android");
            writer.WriteString("name", name);
            writer.WriteString("appVersion", "0.1.0");
            writer.WritePropertyName("capabilities");
            writer.WriteStartArray();
            foreach (var capability in capabilities ?? ["message", "file"])
            {
                writer.WriteStringValue(capability);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });

    public static Task SendAsync(ClientWebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    public static Task SendAsync(ClientWebSocket socket, string type, Action<Utf8JsonWriter> payload) =>
        SendAsync(socket, Envelope.Create(type, payload));

    public static async Task<JsonElement?> ReceiveAsync(ClientWebSocket socket, int timeoutMs = 5000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            stream.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
            {
                continue;
            }

            using var document = JsonDocument.Parse(stream.ToArray());
            return document.RootElement.Clone();
        }
    }

    public static async Task<JsonElement> ExpectAsync(ClientWebSocket socket, string type, int timeoutMs = 5000)
    {
        var message = await ReceiveAsync(socket, timeoutMs);
        Assert.NotNull(message);
        Assert.Equal(type, message!.Value.GetProperty("type").GetString());
        return message.Value;
    }

    public static async Task<bool> WaitForLogAsync(TestLogs logs, string text, int timeoutMs = 2000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (logs.Contains(text))
            {
                return true;
            }

            await Task.Delay(25);
        }

        return logs.Contains(text);
    }
}
