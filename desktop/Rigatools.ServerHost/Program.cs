using System.Net;
using Microsoft.Extensions.Logging;
using Rigatools.Core.Protocol;
using Rigatools.Core.Server;

var cli = new CliOptions();
var configPath = ServerConfig.DefaultPath;

for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    switch (arg)
    {
        case "--port":
            if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out var port))
            {
                return Fail("--port needs a number.");
            }

            cli.Port = port;
            i++;
            break;

        case "--bind":
            if (i + 1 >= args.Length)
            {
                return Fail("--bind needs an IP address.");
            }

            cli.BindAddress = args[i + 1];
            i++;
            break;

        case "--force-bind":
            cli.ForceBind = true;
            break;

        case "--token":
            if (i + 1 >= args.Length)
            {
                return Fail("--token needs a value.");
            }

            cli.Token = args[i + 1];
            i++;
            break;

        case "--token-dir":
            if (i + 1 >= args.Length)
            {
                return Fail("--token-dir needs a folder.");
            }

            cli.TokenDirectory = args[i + 1];
            i++;
            break;

        case "--config":
            if (i + 1 >= args.Length)
            {
                return Fail("--config needs a file path.");
            }

            configPath = args[i + 1];
            i++;
            break;

        case "--print-token":
            cli.PrintToken = true;
            break;

        case "--help":
        case "-h":
            PrintHelp();
            return 0;

        default:
            return Fail($"Unknown argument '{arg}'. Use --help.");
    }
}

ServerConfig config;
try
{
    config = ServerConfig.Load(configPath);
}
catch (InvalidOperationException ex)
{
    return Fail(ex.Message);
}

var options = new ServerOptions
{
    Port = cli.Port ?? config.Port ?? ProtocolConstants.DefaultPort,
    BindAddress = cli.BindAddress ?? config.BindAddress,
    ForceBind = cli.ForceBind ?? false,
    Token = cli.Token,
    TokenDirectory = cli.TokenDirectory,
};

using var loggerFactory = LoggerFactory.Create(builder => builder
    .AddSimpleConsole(console =>
    {
        console.SingleLine = true;
        console.TimestampFormat = "HH:mm:ss ";
    })
    .SetMinimumLevel(LogLevel.Information));

await using var server = new RigatoolsServer(options, loggerFactory);

try
{
    await server.StartAsync();
}
catch (BindRejectedException ex)
{
    Console.Error.WriteLine($"Cannot start: {ex.Message}");
    return 2;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"Cannot start: {ex.Message}");
    return 2;
}

var bind = server.Bind;
var host = FormatHost(bind.Address);
Console.WriteLine($"Rigatools server {options.Version}");
Console.WriteLine($"  Listen:    http://{host}:{server.BoundPort} ({bind.Kind})");
Console.WriteLine($"  WebSocket: ws://{host}:{server.BoundPort}/ws");
Console.WriteLine($"  Health:    http://{host}:{server.BoundPort}/health");
Console.WriteLine($"  Files:     {server.ReceiveFolder}");
if (server.TokenPath is not null)
{
    Console.WriteLine($"  Token:     {server.TokenPath}");
}

if (cli.PrintToken)
{
    Console.WriteLine($"  Token value: {server.Token}");
}

if (bind.Kind == BindKind.Forced)
{
    Console.WriteLine();
    Console.WriteLine("  ============================================================");
    Console.WriteLine("  WARNING: PLAIN TEXT LINK");
    Console.WriteLine($"  {bind.Warning}");
    Console.WriteLine("  The token is the only protection. Use Tailscale instead.");
    Console.WriteLine("  ============================================================");
    Console.WriteLine();
}
else if (bind.Warning is not null)
{
    Console.WriteLine($"  Note: {bind.Warning}");
}

Console.WriteLine("Press Ctrl+C to stop.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};

try
{
    await Task.Delay(Timeout.InfiniteTimeSpan, stop.Token);
}
catch (OperationCanceledException)
{
    // Normal shutdown.
}

await server.StopAsync();
Console.WriteLine("Stopped.");
return 0;

static string FormatHost(IPAddress address) =>
    address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 2;
}

static void PrintHelp()
{
    Console.WriteLine("""
        Rigatools server (port 6767)

        Usage: Rigatools.ServerHost [options]

          --port <number>     Port to listen on. Default 6767. 0 picks a free port.
          --bind <address>    IP address to bind. Default: the Tailscale interface, else loopback.
          --force-bind        Allow an address that is not loopback and not Tailscale.
                              Command line only. Logs a plain-text warning.
          --token <token>     26-character base32 token. Default: the token file.
          --token-dir <dir>   Folder for the token file. Default: %APPDATA%\Rigatools.
          --config <file>     JSON settings file. Default: %APPDATA%\Rigatools\server.json.
          --print-token       Print the token value on start.
          --help              Show this text.

        Config file keys (camelCase): port, bindAddress.
        A config file cannot enable force-bind. Refusing stays the default.
        """);
}

internal sealed class CliOptions
{
    public int? Port { get; set; }
    public string? BindAddress { get; set; }
    public bool? ForceBind { get; set; }
    public string? Token { get; set; }
    public string? TokenDirectory { get; set; }
    public bool PrintToken { get; set; }
}
