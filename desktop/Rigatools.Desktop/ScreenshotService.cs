using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Rigatools.Core.Server;
using Wpf.Ui.Appearance;

namespace Rigatools.Desktop;

/// <summary>Renders pages offscreen. It never activates a window and never starts the phone server.</summary>
public static class ScreenshotService
{
    private static readonly (string Name, string Title)[] Pages =
    [
        ("home", "Home"),
        ("fix", "Fix issue"),
        ("speed", "Speed up"),
        ("control", "Control computer"),
        ("client", "Client"),
        ("settings", "Settings"),
    ];

    public static int Run(string[] args)
    {
        if (args.Length == 0)
        {
            return -1;
        }

        var allIndex = Array.FindIndex(args, value => value.Equals("--screenshot-all", StringComparison.OrdinalIgnoreCase));
        var dashboardIndex = Array.FindIndex(args, value => value.Equals("--screenshot-dashboard", StringComparison.OrdinalIgnoreCase));
        var pageIndex = Array.FindIndex(args, value => value.Equals("--screenshot", StringComparison.OrdinalIgnoreCase));

        if (dashboardIndex >= 0)
        {
            var output = PositionalsAfter(args, dashboardIndex).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(output))
            {
                Console.Error.WriteLine("--screenshot-dashboard needs an output PNG path.");
                return 2;
            }

            return ScreenshotDashboard(Path.GetFullPath(output));
        }

        if (allIndex < 0 && pageIndex < 0)
        {
            return -1;
        }

        var light = string.Equals(ValueFor(args, "--theme") ?? "dark", "light", StringComparison.OrdinalIgnoreCase);
        ApplicationThemeManager.Apply(light ? ApplicationTheme.Light : ApplicationTheme.Dark);

        var width = ParseWidth(ValueFor(args, "--width"));
        var window = new MainWindow(screenshotMode: true)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            Width = width,
            Height = 860,
            ShowActivated = false,
            ShowInTaskbar = false,
        };

        try
        {
            if (window.Content is System.Windows.Controls.Grid grid)
            {
                grid.Background = new SolidColorBrush(light
                    ? System.Windows.Media.Color.FromRgb(0xF4, 0xF4, 0xF4)
                    : System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20));
            }

            window.Show();
            Settle(window, 4);

            if (allIndex >= 0)
            {
                var folder = PositionalsAfter(args, allIndex).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(folder))
                {
                    Console.Error.WriteLine("--screenshot-all needs an output folder.");
                    return 2;
                }

                Directory.CreateDirectory(folder);
                foreach (var page in Pages)
                {
                    var path = Path.Combine(folder, $"{page.Name}.png");
                    RenderPage(window, page.Name, path, width);
                    Console.WriteLine(path);
                }

                return 0;
            }

            var positionals = PositionalsAfter(args, pageIndex);
            var pageName = positionals.ElementAtOrDefault(0);
            var outputPath = positionals.ElementAtOrDefault(1);
            if (string.IsNullOrWhiteSpace(pageName) || string.IsNullOrWhiteSpace(outputPath))
            {
                Console.Error.WriteLine("--screenshot needs a page and an output PNG path.");
                return 2;
            }

            if (!Pages.Any(page => page.Name.Equals(pageName, StringComparison.OrdinalIgnoreCase)))
            {
                Console.Error.WriteLine($"Unknown page '{pageName}'. Use {string.Join(", ", Pages.Select(page => page.Name))}.");
                return 2;
            }

            var full = Path.GetFullPath(outputPath);
            RenderPage(window, pageName, full, width);
            Console.WriteLine(full);
            return 0;
        }
        finally
        {
            window.Close();
        }
    }

    private static void RenderPage(MainWindow window, string pageName, string outputPath, int width)
    {
        window.PrepareScreenshotPage(pageName);
        Settle(window, 3);

        var content = window.Content as FrameworkElement;
        if (content is null)
        {
            throw new InvalidOperationException("The window has no content to render.");
        }

        var pixelWidth = (int)Math.Round(Math.Max(content.ActualWidth, width));
        var pixelHeight = (int)Math.Round(Math.Max(content.ActualHeight, 400));
        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        using var stream = File.Create(outputPath);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }

    private static int ScreenshotDashboard(string outputPath)
    {
        // A short-lived token is enough to show the authenticated dashboard. Never put
        // the owner's real token in a screenshot URL or process command line.
        var token = TokenStore.CreateToken();
        using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Warning));
        var mcp = new Ai.McpControlService(loggerFactory);
        var port = FindDashboardPort();
        var dashboard = new DashboardHost(() => null, () => token, loggerFactory, mcp, port);
        var profile = Path.Combine(Path.GetTempPath(), "rigatools-dashboard-" + Guid.NewGuid().ToString("N"));
        try
        {
            try
            {
                dashboard.StartAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or SocketException)
            {
                Console.Error.WriteLine($"The temporary dashboard could not start: {ex.Message}");
                return 3;
            }

            // The dashboard state and script get one short interval to settle.
            Thread.Sleep(1200);

            var edge = FindEdge();
            if (edge is null)
            {
                Console.Error.WriteLine("Microsoft Edge is not installed; the dashboard screenshot needs Edge or another page-to-image path.");
                return 3;
            }

            Directory.CreateDirectory(profile);
            var url = $"http://127.0.0.1:{port}/?token={Uri.EscapeDataString(token)}";
            var psi = new ProcessStartInfo
            {
                FileName = edge,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList =
                {
                    "--headless=new",
                    "--disable-gpu",
                    "--hide-scrollbars",
                    "--no-first-run",
                    "--window-size=1440,1400",
                    "--virtual-time-budget=5000",
                    "--user-data-dir=" + profile,
                    "--screenshot=" + outputPath,
                    url,
                },
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return 3;
            }

            if (!process.WaitForExit(45_000))
            {
                process.Kill(entireProcessTree: true);
                Console.Error.WriteLine("The headless browser did not finish the dashboard screenshot.");
                return 3;
            }

            Console.WriteLine(Path.GetFullPath(outputPath));
            return File.Exists(outputPath) ? 0 : 3;
        }
        finally
        {
            try
            {
                if (Directory.Exists(profile))
                {
                    Directory.Delete(profile, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Edge can hold a file briefly. The OS temp folder cleans up later.
            }

            // The CLI exits directly after this method. Do not block on Kestrel shutdown.
            _ = dashboard.DisposeAsync();
        }
    }

    private static void Settle(Window window, int frames)
    {
        for (var index = 0; index < frames; index++)
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Thread.Sleep(120);
        }
    }

    private static string? FindEdge()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "Application", "msedge.exe"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? ValueFor(string[] args, string name)
    {
        var index = Array.FindIndex(args, value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? ValueAfter(args, index) : null;
    }

    private static string? ValueAfter(string[] args, int index) =>
        index + 1 < args.Length ? args[index + 1] : null;

    /// <summary>Values after a command, skipping named options and their values.</summary>
    private static List<string> PositionalsAfter(string[] args, int index)
    {
        var result = new List<string>();
        for (var cursor = index + 1; cursor < args.Length; cursor++)
        {
            var value = args[cursor];
            if (value.Equals("--width", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("--theme", StringComparison.OrdinalIgnoreCase))
            {
                cursor++;
                continue;
            }

            if (value.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            result.Add(value);
        }

        return result;
    }

    /// <summary>Use 6868 when it is free, otherwise a free loopback port for the fixture.</summary>
    private static int FindDashboardPort()
    {
        if (IsPortFree(DashboardHost.DefaultPort))
        {
            return DashboardHost.DefaultPort;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool IsPortFree(int port)
    {
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            listener?.Stop();
        }
    }

    private static int ParseWidth(string? value) =>
        int.TryParse(value, out var width) ? Math.Clamp(width, 600, 2400) : 1120;
}
