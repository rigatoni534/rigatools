using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using QRCoder;
using Rigatools.Core.Server;
using Wpf.Ui.Controls;
using Brush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;

namespace Rigatools.Desktop;

public partial class MainWindow : FluentWindow
{
    private static readonly Brush RunningBrush = new SolidColorBrush(MediaColor.FromRgb(0x6C, 0xC0, 0x4A));
    private static readonly Brush StoppedBrush = new SolidColorBrush(MediaColor.FromRgb(0x9A, 0x9A, 0x9A));

    private readonly TokenStore _tokenStore = new();
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Information));
    private readonly NotificationService _notifications;

    private string _token;
    private RigatoolsServer? _server;
    private DashboardHost? _dashboard;
    private TrayIcon? _tray;
    private string _receiveFolder;
    private bool _busy;
    private bool _closing;
    private bool _quitting;
    private bool _firstPeerNotified;

    public MainWindow()
    {
        InitializeComponent();

        _notifications = new NotificationService(_loggerFactory);
        _token = _tokenStore.LoadOrCreate();
        RefreshPairing();

        _receiveFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "Rigatools");
        FolderText.Text = _receiveFolder;
        ShowStopped("Start the server, then pair a phone.");

        _tray = new TrayIcon();
        _tray.ShowRequested += (_, _) => Dispatcher.BeginInvoke(ShowFromTray);
        _tray.CopyAddressRequested += (_, _) => Dispatcher.BeginInvoke(CopyAddressFromTray);
        _tray.CopyTokenRequested += (_, _) => Dispatcher.BeginInvoke(CopyTokenFromTray);
        _tray.RestartServerRequested += (_, _) => Dispatcher.BeginInvoke(RestartServerFromTray);
        _tray.QuitRequested += (_, _) => Dispatcher.BeginInvoke(QuitFromTray);
        UpdateTrayTooltip();

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        if (_dashboard is not null)
        {
            return;
        }

        try
        {
            _dashboard = new DashboardHost(() => _server, () => _token, _loggerFactory);
            await _dashboard.StartAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Dashboard: {ex.Message}";
            _notifications.Show("Dashboard error", ex.Message);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_quitting && _server is not null)
        {
            e.Cancel = true;
            Hide();
            UpdateTrayTooltip("Rigatools · Running in the tray");
            return;
        }

        base.OnClosing(e);
    }

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closing = true;

        if (_server is { } server)
        {
            DetachServerEvents(server);
            await server.DisposeAsync();
            _server = null;
        }

        if (_dashboard is { } dashboard)
        {
            await dashboard.DisposeAsync();
            _dashboard = null;
        }

        _tray?.Dispose();
        _tray = null;
        _loggerFactory.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private async void StartServer_Click(object sender, RoutedEventArgs e) => await StartServerAsync();

    private async Task StartServerAsync()
    {
        if (_server is not null || _busy)
        {
            return;
        }

        SetBusy(true);
        RigatoolsServer? server = null;

        try
        {
            server = new RigatoolsServer(new ServerOptions
            {
                Token = _token,
                ReceiveFolder = _receiveFolder,
            }, _loggerFactory);
            AttachServerEvents(server);

            await server.StartAsync();
            _server = server;
            _firstPeerNotified = false;

            var bind = server.Bind;
            var host = bind.Address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{bind.Address}]"
                : bind.Address.ToString();
            var address = $"http://{host}:{server.BoundPort}";
            AddressText.Text = $"{address}  ·  {bind.Kind}";

            StateText.Text = "Running";
            StatusDot.Fill = RunningBrush;
            StatusText.Text = bind.Kind switch
            {
                BindKind.Tailscale => "Listening on Tailscale. Paired phones can reach it.",
                BindKind.Loopback => "Tailscale not found. Only this PC can connect.",
                _ => "Forced bind on a non-Tailscale address. The link is plain text.",
            };

            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            RefreshPeers();
        }
        catch (Exception ex) when (ex is BindRejectedException or IOException or UnauthorizedAccessException
                                       or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            if (server is not null)
            {
                DetachServerEvents(server);
                await server.DisposeAsync();
            }

            ShowStopped($"Cannot start: {ex.Message}");
            _notifications.Show("Server error", $"Cannot start: {ex.Message}");
        }
        finally
        {
            UpdateTrayTooltip();
            SetBusy(false);
        }
    }

    private async void StopServer_Click(object sender, RoutedEventArgs e) => await StopServerAsync();

    private async Task StopServerAsync()
    {
        if (_server is null || _busy)
        {
            return;
        }

        SetBusy(true);
        var server = _server;
        _server = null;
        DetachServerEvents(server);

        try
        {
            await server.DisposeAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // It is stopped far enough.
        }

        _firstPeerNotified = false;
        ShowStopped("Server stopped.");
        UpdateTrayTooltip();
        SetBusy(false);
    }

    private async void RotateToken_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        var wasRunning = false;

        try
        {
            if (_server is { } running)
            {
                wasRunning = true;
                _server = null;
                DetachServerEvents(running);
                await running.DisposeAsync();
                ShowStopped("Token rotated.");
            }

            _token = _tokenStore.Rotate();
            RefreshPairing();
            _firstPeerNotified = false;
            StatusText.Text = wasRunning
                ? "New token. Clients were disconnected; start the server again."
                : "New token. Pair your phone with it.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusText.Text = $"Cannot rotate the token: {ex.Message}";
        }
        finally
        {
            UpdateTrayTooltip();
            SetBusy(false);
        }
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(_token);
            StatusText.Text = "Token copied. Paste it in the phone app.";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            StatusText.Text = "Could not reach the clipboard. Select the token and copy it.";
        }
    }

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Folder for received files",
            InitialDirectory = Directory.Exists(_receiveFolder) ? _receiveFolder : string.Empty,
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var previous = _receiveFolder;

        if (_server is { } server)
        {
            try
            {
                server.ReceiveFolder = dialog.FolderName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or ArgumentException or NotSupportedException)
            {
                StatusText.Text = $"Cannot use that folder: {ex.Message}";
                return;
            }
        }

        _receiveFolder = dialog.FolderName;
        FolderText.Text = _receiveFolder;
        if (_server is not null && _receiveFolder != previous)
        {
            StatusText.Text = "Files now arrive in the new folder.";
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_receiveFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_receiveFolder}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            StatusText.Text = $"Could not open the folder: {ex.Message}";
        }
    }

    private void AttachServerEvents(RigatoolsServer server)
    {
        server.PeersChanged += Server_PeersChanged;
        server.FileReceived += Server_FileReceived;
        server.FileDownloaded += Server_FileDownloaded;
        server.ServerError += Server_Error;
    }

    private void DetachServerEvents(RigatoolsServer server)
    {
        server.PeersChanged -= Server_PeersChanged;
        server.FileReceived -= Server_FileReceived;
        server.FileDownloaded -= Server_FileDownloaded;
        server.ServerError -= Server_Error;
    }

    private void Server_PeersChanged(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        var peers = _server?.Peers ?? Array.Empty<ConnectedPeer>();
        if (peers.Count > 0 && !_firstPeerNotified)
        {
            _firstPeerNotified = true;
            var peer = peers[0];
            Dispatcher.BeginInvoke(() =>
                _notifications.Show("Device connected", $"{peer.Name} connected to Rigatools."));
        }

        Dispatcher.BeginInvoke(RefreshPeers);
    }

    private void Server_FileReceived(object? sender, FileActivityEventArgs e)
    {
        var name = e.Entry.Name;
        var size = FormatSize(e.Entry.Size);
        Dispatcher.BeginInvoke(() => _notifications.Show("File uploaded", $"{name} · {size}"));
    }

    private void Server_FileDownloaded(object? sender, FileActivityEventArgs e)
    {
        var name = e.Entry.Name;
        var size = FormatSize(e.Entry.Size);
        Dispatcher.BeginInvoke(() => _notifications.Show("File downloaded", $"{name} · {size}"));
    }

    private void Server_Error(object? sender, ServerErrorEventArgs e) =>
        Dispatcher.BeginInvoke(() => _notifications.Show("Server error", e.Message));

    private void RefreshPeers()
    {
        var peers = _server?.Peers ?? Array.Empty<ConnectedPeer>();
        PeerList.ItemsSource = peers
            .Select(peer => new PeerRow(
                peer.Name,
                $"{peer.Kind} · {peer.RemoteAddress} · {peer.ConnectedAt.ToLocalTime():HH:mm}"))
            .ToList();
        NoPeersText.Visibility = peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshPairing()
    {
        TokenBox.Text = _token;
        QrImage.Source = CreateQrImage(_token);
    }

    private void ShowStopped(string status)
    {
        StatusDot.Fill = StoppedBrush;
        StateText.Text = "Stopped";
        AddressText.Text = "Not running";
        StatusText.Text = status;
        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        PeerList.ItemsSource = null;
        NoPeersText.Visibility = Visibility.Visible;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (busy)
        {
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = false;
        }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        UpdateTrayTooltip();
    }

    private void CopyAddressFromTray()
    {
        var url = GetServerUrl() ?? _dashboard?.LocalUrl;
        if (url is null)
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(url);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // The clipboard can be busy; the window button also copies.
        }
    }

    private void CopyTokenFromTray()
    {
        try
        {
            System.Windows.Clipboard.SetText(_token);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // The clipboard can be busy; the window button also copies.
        }
    }

    private async void RestartServerFromTray()
    {
        if (_busy || _quitting)
        {
            return;
        }

        if (_server is not null)
        {
            await StopServerAsync();
        }

        await StartServerAsync();
    }

    private void QuitFromTray()
    {
        _quitting = true;
        Close();
    }

    private string? GetServerUrl()
    {
        if (_server is not { } server)
        {
            return null;
        }

        var bind = server.Bind;
        var host = bind.Address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{bind.Address}]"
            : bind.Address.ToString();
        return $"http://{host}:{server.BoundPort}";
    }

    private void UpdateTrayTooltip(string? text = null)
    {
        if (_tray is null)
        {
            return;
        }

        if (text is not null)
        {
            _tray.SetTooltip(text);
            return;
        }

        var url = GetServerUrl();
        _tray.SetTooltip(url is null ? "Rigatools · Server stopped" : $"Rigatools · Running at {url}");
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }

    private static ImageSource? CreateQrImage(string text)
    {
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8);

            using var stream = new MemoryStream(png);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed record PeerRow(string Name, string Detail);
}
