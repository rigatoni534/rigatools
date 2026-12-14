using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Rigatools.Desktop.Ai;

public sealed record McpRemoteTool(string Name, string Description);

/// <summary>A small stdio MCP client: initialize, list tools, call one tool.</summary>
public sealed class McpClientService : IAsyncDisposable
{
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private Process? _process;
    private StreamWriter? _input;
    private CancellationTokenSource? _readCancellation;
    private Task? _readTask;
    private int _nextId;

    public McpClientService(ILoggerFactory loggerFactory)
    {
        _log = loggerFactory.CreateLogger("Rigatools.McpClient");
    }

    public bool IsConnected => _process is { HasExited: false };
    public IReadOnlyList<McpRemoteTool> Tools { get; private set; } = [];

    public async Task ConnectAsync(string command, CancellationToken cancellationToken = default)
    {
        await DisconnectAsync().ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = $"/d /s /c \"{command}\"",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.Start();
        _input = _process.StandardInput;
        _input.AutoFlush = true;
        _readCancellation = new CancellationTokenSource();
        _readTask = ReadLoopAsync(_process.StandardOutput, _readCancellation.Token);

        var initialized = await RequestAsync("initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "Rigatools", version = "0.1.0" },
        }, cancellationToken).ConfigureAwait(false);

        await NotifyAsync("notifications/initialized", new { }).ConfigureAwait(false);

        var list = await RequestAsync("tools/list", new { }, cancellationToken).ConfigureAwait(false);
        var tools = new List<McpRemoteTool>();
        if (list.TryGetProperty("result", out var result) &&
            result.TryGetProperty("tools", out var toolArray) &&
            toolArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in toolArray.EnumerateArray())
            {
                if (tool.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    tools.Add(new McpRemoteTool(
                        name.GetString()!,
                        tool.TryGetProperty("description", out var description) ? description.GetString() ?? "" : ""));
                }
            }
        }

        Tools = tools;
        _log.LogInformation("MCP client connected with {Count} tools", tools.Count);
    }

    public async Task<string> CallToolAsync(string name, string argumentsJson, CancellationToken cancellationToken = default)
    {
        JsonElement arguments;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            arguments = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("Tool arguments must be JSON.", ex);
        }

        var response = await RequestAsync("tools/call", new
        {
            name,
            arguments,
        }, cancellationToken).ConfigureAwait(false);

        if (response.TryGetProperty("error", out var error))
        {
            return $"MCP error: {error.GetRawText()}";
        }

        if (response.TryGetProperty("result", out var result) &&
            result.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array)
        {
            var text = string.Join(Environment.NewLine, content.EnumerateArray()
                .Where(item => item.TryGetProperty("text", out _))
                .Select(item => item.GetProperty("text").GetString()));
            return string.IsNullOrWhiteSpace(text) ? result.GetRawText() : text;
        }

        return response.GetRawText();
    }

    public async Task DisconnectAsync()
    {
        _readCancellation?.Cancel();
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // It exited.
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

        _input?.Dispose();
        _process?.Dispose();
        _input = null;
        _process = null;
        _readTask = null;
        _readCancellation?.Dispose();
        _readCancellation = null;
        Tools = [];
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        if (_input is null)
        {
            throw new InvalidOperationException("Connect to an MCP server first.");
        }

        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method,
            @params = parameters,
        });

        await _input.WriteLineAsync(request.AsMemory(), cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task NotifyAsync(string method, object parameters)
    {
        if (_input is null)
        {
            return;
        }

        await _input.WriteLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method,
            @params = parameters,
        })).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(StreamReader output, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await output.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
                {
                    continue;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                using (document)
                {
                    var root = document.RootElement;
                    if (root.TryGetProperty("id", out var id) && id.TryGetInt32(out var number) &&
                        _pending.TryRemove(number, out var completion))
                    {
                        completion.TrySetResult(root.Clone());
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disconnect.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _log.LogWarning("MCP client stream ended: {Message}", ex.Message);
        }

        foreach (var pending in _pending.Values)
        {
            pending.TrySetException(new InvalidOperationException("The MCP server disconnected."));
        }
    }
}
