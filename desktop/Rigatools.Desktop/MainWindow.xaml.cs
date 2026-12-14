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

namespace Rigatools.Desktop;

public partial class MainWindow : FluentWindow
{
    private static readonly Brush RunningBrush = new SolidColorBrush(Color.FromRgb(0x6C, 0xC0, 0x4A));
    private static readonly Brush StoppedBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

    private readonly TokenStore _tokenStore = new();
    private readonly string _token;
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Information));

    private RigatoolsServer? _server;
    private string _receiveFolder;
    private string _address = string.Empty;
    private bool _busy;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();

        _token = _tokenStore.LoadOrCreate();
        TokenBox.Text = _token;
        QrImage.Source = CreateQrImage(_token);

        _receiveFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "Rigatools");
        FolderText.Text = _receiveFolder;
        StatusText.Text = "Start the server, then pair a phone.";
    }

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closing = true;

        if (_server is { } server)
        {
            server.PeersChanged -= Server_PeersChanged;
            await server.StopAsync();
            await server.DisposeAsync();
            _server = null;
        }

        _loggerFactory.Dispose();
    }

    private async void StartServer_Click(object sender, RoutedEventArgs e)
    {
        if (_server is not null || _busy)
        {
            return;
        }

        SetBusy(true);
        var server = new RigatoolsServer(new ServerOptions
        {
            Token = _token,
            ReceiveFolder = _receiveFolder,
            Version = "0.2.0",
        }, _loggerFactory);

        server.PeersChanged += Server_PeersChanged;

        try
        {
            await server.StartAsync();
            _server = server;

            var bind = server.Bind;
            var host = bind.Address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{bind.Address}]"
                : bind.Address.ToString();
            _address = $"http://{host}:{server.BoundPort}";
            AddressText.Text = $"{_address}  ·  {bind.Kind}";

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
        catch (Exception ex) when (ex is BindRejectedException or IOException or InvalidOperationException)
        {
            server.PeersChanged -= Server_PeersChanged;
            await server.DisposeAsync();
            StatusText.Text = ex.Message;
            StartButton.IsEnabled = true;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void StopServer_Click(object sender, RoutedEventArgs e)
    {
        if (_server is null || _busy)
        {
            return;
        }

        SetBusy(true);
        var server = _server;
        _server = null;
        server.PeersChanged -= Server_PeersChanged;

        await server.StopAsync();
        await server.DisposeAsync();

        _address = string.Empty;
        StateText.Text = "Stopped";
        StatusDot.Fill = StoppedBrush;
        AddressText.Text = "Not running";
        StatusText.Text = "Server stopped.";
        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        PeerList.ItemsSource = null;
        NoPeersText.Visibility = Visibility.Visible;
        SetBusy(false);
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_token);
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

        _receiveFolder = dialog.FolderName;
        FolderText.Text = _receiveFolder;

        if (_server is { } server)
        {
            server.ReceiveFolder = _receiveFolder;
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
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            StatusText.Text = $"Could not open the folder: {ex.Message}";
        }
    }

    private void Server_PeersChanged(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        Dispatcher.BeginInvoke(RefreshPeers);
    }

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

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (busy)
        {
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = false;
        }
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
