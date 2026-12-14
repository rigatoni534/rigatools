using System.Windows;

namespace Rigatools.Desktop;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(argument =>
                argument.Equals("--screenshot", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--screenshot-all", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--screenshot-dashboard", StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var code = ScreenshotService.Run(e.Args);
            // These modes start a short-lived Kestrel server or an offscreen window.
            // Exit directly so a background host cannot keep the process alive.
            Environment.Exit(code);
            return;
        }

        var hidden = e.Args.Any(argument =>
            string.Equals(argument, "--hidden", StringComparison.OrdinalIgnoreCase));
        if (hidden)
        {
            // A hidden launch has no visible window. Keep the process and tray alive.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        var window = new MainWindow();
        MainWindow = window;
        if (hidden)
        {
            window.StartRuntime();
        }
        else
        {
            window.Show();
        }
    }
}
