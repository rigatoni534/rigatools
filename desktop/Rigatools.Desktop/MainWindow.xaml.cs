using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using QRCoder;
using Rigatools.Core.Server;
using Rigatools.Desktop.Ai;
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
    private readonly AiSettings _aiSettings = AiSettings.Load();
    private readonly AiProviderService _ai;
    private readonly ProcessControlService _processes = new();
    private readonly McpControlService _mcp;
    private readonly McpClientService _mcpClient;
    private readonly DesktopClientService _desktopClient;
    private readonly DispatcherTimer _processTimer;
    private readonly List<ProcessRow> _processRows = [];
    private readonly List<string> _clientMessages = [];
    private readonly List<ChatTurn> _fixTurns = [];
    private readonly bool _screenshotMode;

    private string _token;
    private RigatoolsServer? _server;
    private DashboardHost? _dashboard;
    private TrayIcon? _tray;
    private string _receiveFolder;
    private bool _busy;
    private bool _closing;
    private bool _quitting;
    private bool _firstPeerNotified;
    private bool _uiReady;
    private bool _runtimeStarted;
    private bool _processRefreshBusy;
    private bool _fixBusy;
    private bool _fixFirstTurn;
    private bool _fixHasDiagnosis;
    private bool _fixApproved;
    private string _fixIssue = "";
    private string _fixDiagnosis = "";
    private CancellationTokenSource? _fixCancellation;
    private ProviderDetection? _claudeDetection;
    private ProviderDetection? _freebuffDetection;
    private ProcessRow? _selectedProcess;
    private Guid? _lastProcessAction;

    public MainWindow(bool screenshotMode = false)
    {
        _screenshotMode = screenshotMode;
        InitializeComponent();

        _notifications = new NotificationService(_loggerFactory);
        _ai = new AiProviderService(_loggerFactory);
        _mcp = new McpControlService(_loggerFactory);
        _mcpClient = new McpClientService(_loggerFactory);
        _desktopClient = new DesktopClientService(_loggerFactory);
        _processTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _processTimer.Tick += (_, _) => RefreshProcessList();

        _desktopClient.StatusChanged += message => Dispatcher.BeginInvoke(() => ClientStatusText.Text = message);
        _desktopClient.MessageReceived += message => Dispatcher.BeginInvoke(() => AddClientMessage(message));
        _desktopClient.FilesChanged += () => Dispatcher.BeginInvoke(RefreshClientTransfers);

        _token = _tokenStore.LoadOrCreate();
        RefreshPairing();

        _receiveFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "Rigatools");
        FolderText.Text = _receiveFolder;
        ShowStopped("Start the server, then pair a phone.");

        if (!screenshotMode)
        {
            _tray = new TrayIcon();
            _tray.ShowRequested += (_, _) => Dispatcher.BeginInvoke(ShowFromTray);
            _tray.CopyAddressRequested += (_, _) => Dispatcher.BeginInvoke(CopyAddressFromTray);
            _tray.CopyTokenRequested += (_, _) => Dispatcher.BeginInvoke(CopyTokenFromTray);
            _tray.RestartServerRequested += (_, _) => Dispatcher.BeginInvoke(RestartServerFromTray);
            _tray.QuitRequested += (_, _) => Dispatcher.BeginInvoke(QuitFromTray);
            UpdateTrayTooltip();
        }

        ClientTokenBox.Text = _token;
        WorkingDirectoryBox.Text = _aiSettings.WorkingDirectory;
        FreebuffCliPathBox.Text = CustomPath(AiProviderKind.Freebuff);
        McpServerEnabledCheck.IsChecked = _mcp.Settings.ServerEnabled;
        McpCommandEnabledCheck.IsChecked = _mcp.Settings.CommandEnabled;
        _uiReady = true;
        ProviderCombo.SelectedIndex = _aiSettings.SelectedKind == AiProviderKind.Claude ? 1 : 0;
        ProviderPathBox.Text = CustomPath(SelectedKind);
        ProviderChoiceText.Text = $"{AiProviderService.DisplayName(SelectedKind)} · checking…";
        RefreshProviderSummary();
        RefreshMcpUi();

        if (screenshotMode)
        {
            ShowInTaskbar = false;
            // Never put the owner's real pairing token in a committed screenshot.
            _token = "aaaaaaaaaaaaaaaaaaaaaaaaaa";
            RefreshPairing();
            ClientTokenBox.Text = _token;
            ProviderChoiceText.Text = "Freebuff · unavailable";
            FreebuffStatusText.Text = "Freebuff: CLI installed · not signed in. Sign in in a terminal.";
            ClaudeStatusText.Text = "Claude Code: unavailable on this machine. The paid access is in Claude Desktop.";
            FreebuffSetupText.Text = "Freebuff CLI 0.2.39 is installed at %USERPROFILE%\\.bun\\bin\\freebuff.exe. It is not signed in. Run `freebuff login` in a terminal, finish the browser sign-in, then Detect again.";
            FreebuffPlanModeText.Text = "Plan mode: on for each diagnosis turn (/plan). Off for confirmed change turns.";
            FreebuffCliPathBox.Text = CustomPath(AiProviderKind.Freebuff);
            McpServerStatusText.Text = "Enabled. The endpoint requires the Rigatools token.";
            McpEndpointText.Text = "http://127.0.0.1:6868/mcp";
            return;
        }

        _ = DetectProvidersAsync();
        Loaded += MainWindow_Loaded;
    }

    /// <summary>Selects a page and fills safe sample state for an offscreen screenshot.</summary>
    public void PrepareScreenshotPage(string page)
    {
        MainTabs.SelectedIndex = page.ToLowerInvariant() switch
        {
            "fix" => 1,
            "speed" => 2,
            "control" => 3,
            "client" => 4,
            "settings" => 5,
            _ => 0,
        };

        if (page.Equals("speed", StringComparison.OrdinalIgnoreCase))
        {
            RefreshProcessList();
        }
        else if (page.Equals("fix", StringComparison.OrdinalIgnoreCase))
        {
            FixIssueBox.Text = "My clock shows the wrong time after the PC wakes from sleep. Please diagnose only.";
            FixStatusText.Text = "Freebuff CLI is installed but not signed in. Sign in to use Fix issue.";
        }
        else if (page.Equals("control", StringComparison.OrdinalIgnoreCase))
        {
            McpClientStatusText.Text = "Not connected.";
        }
        else if (page.Equals("client", StringComparison.OrdinalIgnoreCase))
        {
            ClientStatusText.Text = "Not connected. Voice call and screen share are not built yet.";
        }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        StartRuntime();
    }

    /// <summary>Starts the dashboard and process list without showing the window.</summary>
    public async void StartRuntime()
    {
        if (_runtimeStarted)
        {
            return;
        }

        _runtimeStarted = true;
        if (_dashboard is not null)
        {
            return;
        }

        try
        {
            _dashboard = new DashboardHost(() => _server, () => _token, _loggerFactory, _mcp);
            await _dashboard.StartAsync();
            RefreshMcpUi();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Dashboard: {ex.Message}";
            _notifications.Show("Dashboard error", ex.Message);
        }

        RefreshProcessList();
        _processTimer.Start();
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
        _processTimer.Stop();
        _fixCancellation?.Cancel();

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

        await _mcpClient.DisposeAsync();
        await _desktopClient.DisposeAsync();
        _tray?.Dispose();
        _tray = null;
        _loggerFactory.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    // ---------- Home / server ----------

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
            RefreshMcpUi();
            RefreshPairing();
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
        RefreshMcpUi();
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
            ClientTokenBox.Text = _token;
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

        // The QR carries the address the phone must use. A stopped server or a loopback bind
        // has no address a phone can reach, so the code then holds the port and the token only.
        var server = _server;
        var host = server is { IsRunning: true } &&
                   server.Bind.Address.AddressFamily == AddressFamily.InterNetwork
            ? server.Bind.Address.ToString()
            : null;
        var port = server?.BoundPort ?? PairingPayload.DefaultPort;

        QrImage.Source = CreateQrImage(PairingPayload.Build(host, port, _token));
        PairingNoteText.Text = host is null
            ? "Start the server, then scan this in the phone app. The code gets the address when the server runs."
            : $"Scan this in the phone app. It holds {host}:{port} and the token.";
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
        RefreshPairing();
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

    // ---------- AI provider ----------

    private AiProviderKind SelectedKind =>
        (ProviderCombo.SelectedItem as ComboBoxItem)?.Tag as string == "freebuff"
            ? AiProviderKind.Freebuff
            : AiProviderKind.Claude;

    private string CustomPath(AiProviderKind kind) =>
        _aiSettings.CustomPaths.TryGetValue(kind == AiProviderKind.Claude ? "claude" : "freebuff", out var path)
            ? path
            : "";

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady)
        {
            return;
        }

        ProviderPathBox.Text = CustomPath(SelectedKind);
        RefreshProviderSummary();
        _ = DetectProvidersAsync();
    }

    private void ProviderBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Choose the {AiProviderService.DisplayName(SelectedKind)} executable",
            Filter = "Executable files (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All files (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) == true)
        {
            ProviderPathBox.Text = dialog.FileName;
        }
    }

    private async void ProviderApply_Click(object sender, RoutedEventArgs e)
    {
        var working = WorkingDirectoryBox.Text.Trim();
        if (working.Length == 0 || !Directory.Exists(working))
        {
            ProviderChoiceText.Text = "Working directory does not exist.";
            return;
        }

        _aiSettings.Provider = SelectedKind == AiProviderKind.Claude ? "claude" : "freebuff";
        _aiSettings.WorkingDirectory = working;
        var custom = ProviderPathBox.Text.Trim();
        if (custom.Length == 0)
        {
            _aiSettings.CustomPaths.Remove(KeyFor(SelectedKind));
        }
        else if (File.Exists(custom))
        {
            _aiSettings.CustomPaths[KeyFor(SelectedKind)] = custom;
        }
        else
        {
            ProviderChoiceText.Text = "That custom path does not exist.";
            return;
        }

        _aiSettings.Save();
        await DetectProvidersAsync();
        ProviderChoiceText.Text = $"{AiProviderService.DisplayName(SelectedKind)} · saved";
    }

    private async void SaveAiSettings_Click(object sender, RoutedEventArgs e)
    {
        var working = WorkingDirectoryBox.Text.Trim();
        if (!Directory.Exists(working))
        {
            ProviderChoiceText.Text = "Working directory does not exist.";
            return;
        }

        _aiSettings.WorkingDirectory = working;
        _aiSettings.Save();
        await DetectProvidersAsync();
        ProviderChoiceText.Text = "Provider settings saved.";
    }

    private async void RefreshDetection_Click(object sender, RoutedEventArgs e) => await DetectProvidersAsync();

    private void FreebuffUsePath_Click(object sender, RoutedEventArgs e)
    {
        var path = FreebuffCliPathBox.Text.Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            FreebuffSetupText.Text = "That Freebuff CLI path does not exist.";
            return;
        }

        _aiSettings.CustomPaths[KeyFor(AiProviderKind.Freebuff)] = path;
        _aiSettings.Provider = "freebuff";
        _aiSettings.Save();
        ProviderCombo.SelectedIndex = 0;
        ProviderPathBox.Text = path;
        FreebuffSetupText.Text = "Path saved. Detecting the CLI…";
        _ = DetectProvidersAsync();
    }

    private void FreebuffInstall_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText("npm install -g freebuff");
            FreebuffSetupText.Text = "Install command copied. Run it in a terminal, then click Detect again.";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            FreebuffSetupText.Text = "Install command: npm install -g freebuff";
        }
    }

    private void FreebuffSignIn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText("freebuff login");
            FreebuffSetupText.Text = "Sign-in command copied. Run `freebuff login` in a terminal and finish the browser sign-in.";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            FreebuffSetupText.Text = "Sign-in command: freebuff login";
        }
    }

    private async Task DetectProvidersAsync()
    {
        try
        {
            ClaudeStatusText.Text = "Claude Code: checking…";
            FreebuffStatusText.Text = "Freebuff: checking…";
            var claudeTask = _ai.DetectAsync(AiProviderKind.Claude, CustomPath(AiProviderKind.Claude));
            var freebuffTask = _ai.DetectAsync(AiProviderKind.Freebuff, CustomPath(AiProviderKind.Freebuff));
            var detections = await Task.WhenAll(claudeTask, freebuffTask);
            _claudeDetection = detections[0];
            _freebuffDetection = detections[1];
            ClaudeStatusText.Text = $"Claude Code: {_claudeDetection.Detail}";
            FreebuffStatusText.Text = $"Freebuff: {_freebuffDetection.Detail}";
            FreebuffSetupText.Text = _freebuffDetection.Detail;
            FreebuffCliPathBox.Text = CustomPath(AiProviderKind.Freebuff);
            RefreshProviderSummary();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            ProviderChoiceText.Text = $"Provider check failed: {ex.Message}";
        }
    }

    private void RefreshProviderSummary()
    {
        if (!_uiReady)
        {
            return;
        }

        FreebuffPlanModeText.Text = SelectedKind == AiProviderKind.Freebuff
            ? "Plan mode: on for each diagnosis turn (/plan). Off for confirmed change turns."
            : "Plan mode: Claude Code uses its plan permission for diagnosis; confirmed changes use acceptEdits.";
        var detection = SelectedKind == AiProviderKind.Claude ? _claudeDetection : _freebuffDetection;
        if (detection is null)
        {
            ProviderChoiceText.Text = $"{AiProviderService.DisplayName(SelectedKind)} · checking…";
            return;
        }

        var name = AiProviderService.DisplayName(SelectedKind);
        if (!detection.Found)
        {
            ProviderChoiceText.Text = $"{name} · not installed";
        }
        else if (!detection.Verified)
        {
            ProviderChoiceText.Text = $"{name} · unavailable";
        }
        else
        {
            ProviderChoiceText.Text = $"{name} · ready";
        }
    }

    private static string KeyFor(AiProviderKind kind) => kind == AiProviderKind.Claude ? "claude" : "freebuff";

    private string WorkingDirectory =>
        Directory.Exists(WorkingDirectoryBox.Text.Trim())
            ? WorkingDirectoryBox.Text.Trim()
            : _aiSettings.WorkingDirectory;

    private async Task<ProviderTurnResult?> RunProviderTurnAsync(string prompt, bool allowChanges, string kind)
    {
        var detection = SelectedKind == AiProviderKind.Claude ? _claudeDetection : _freebuffDetection;
        if (detection is null || !detection.Found || !detection.Runnable || detection.Executable is null)
        {
            FixStatusText.Text = detection is null
                ? "Provider is still being checked."
                : $"{AiProviderService.DisplayName(SelectedKind)} is not runnable. {detection.Detail}";
            return null;
        }

        if (!detection.Verified)
        {
            FixStatusText.Text = detection.Kind == AiProviderKind.Claude
                ? "Claude Code is unavailable on this machine. The paid access is in Claude Desktop; use Freebuff."
                : "Freebuff CLI is not signed in. Open Settings, copy the sign-in command, run it in a terminal, then detect again.";
            return null;
        }

        var working = WorkingDirectory;
        if (!Directory.Exists(working))
        {
            FixStatusText.Text = "The working directory does not exist.";
            return null;
        }

        _fixBusy = true;
        FixSendButton.IsEnabled = false;
        FixConfirmButton.IsEnabled = false;
        FixCancelButton.IsEnabled = true;
        FixOutputBox.Clear();
        FreebuffPlanModeText.Text = detection.Kind == AiProviderKind.Freebuff
            ? allowChanges
                ? "Plan mode: OFF for this confirmed change turn."
                : "Plan mode: ON for this diagnosis turn (/plan)."
            : allowChanges
                ? "Claude permission mode: acceptEdits for this confirmed change turn."
                : "Claude permission mode: plan for this diagnosis turn.";
        FixStatusText.Text = detection.Kind == AiProviderKind.Freebuff && !allowChanges
            ? $"Running {detection.DisplayName} in plan mode in {working}…"
            : $"Running {detection.DisplayName} in {working}…";
        _fixCancellation = new CancellationTokenSource();

        try
        {
            var result = await _ai.RunAsync(
                SelectedKind,
                detection.Executable,
                working,
                prompt,
                allowChanges,
                line => Dispatcher.BeginInvoke(() =>
                {
                    FixOutputBox.AppendText(line + Environment.NewLine);
                    FixOutputBox.ScrollToEnd();
                }),
                _fixCancellation.Token);
            _dashboard?.RecordAiRun(
                detection.DisplayName,
                kind,
                result.Cancelled ? "cancelled" : result.Error is null && result.ExitCode == 0 ? "completed" : "failed",
                MakeSummary(result.Output, result.Error));
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            FixStatusText.Text = $"Provider error: {ex.Message}";
            _dashboard?.RecordAiRun(detection.DisplayName, kind, "failed", ex.Message);
            return null;
        }
        finally
        {
            _fixBusy = false;
            _fixCancellation?.Dispose();
            _fixCancellation = null;
            FixSendButton.IsEnabled = true;
            FixCancelButton.IsEnabled = false;
            FixConfirmButton.IsEnabled = _fixHasDiagnosis && !_fixApproved;
            RefreshProviderSummary();
        }
    }

    private async void FixSend_Click(object sender, RoutedEventArgs e)
    {
        if (_fixBusy)
        {
            return;
        }

        var first = !_fixFirstTurn;
        var text = first ? FixIssueBox.Text.Trim() : FixReplyBox.Text.Trim();
        if (text.Length == 0)
        {
            FixStatusText.Text = first ? "Describe the issue first." : "Type a reply first.";
            return;
        }

        if (first)
        {
            _fixIssue = text;
            _fixFirstTurn = true;
            FixIssueBox.IsReadOnly = true;
            AppendTranscript("You", text);
        }
        else
        {
            AppendTranscript("You", text);
            FixReplyBox.Clear();
        }

        _fixTurns.Add(new ChatTurn("User", text));
        var prompt = BuildFixPrompt(text, first, approved: false);
        var result = await RunProviderTurnAsync(prompt, allowChanges: false, "diagnosis");
        if (result is null)
        {
            return;
        }

        if (result.Cancelled)
        {
            FixStatusText.Text = "Cancelled.";
            return;
        }

        if (result.Error is not null || result.ExitCode != 0)
        {
            FixStatusText.Text = $"Provider failed: {result.Error ?? $"exit code {result.ExitCode}"}";
            return;
        }

        var output = result.Output.Trim();
        _fixTurns.Add(new ChatTurn("Assistant", output));
        AppendTranscript("Assistant", output);
        _fixHasDiagnosis = true;
        _fixDiagnosis = output;
        FixConfirmButton.IsEnabled = !_fixApproved;
        FreebuffPlanModeText.Text = result.Notice is null
            ? "Plan mode: the diagnosis turn used /plan and ended. Confirm changes starts a new Build turn with plan mode off."
            : "Plan mode: the CLI did not show its Plan label; the /plan command fallback was used.";
        FixStatusText.Text = result.Notice is null
            ? "Plan-mode diagnosis complete. Review it, then confirm changes only if you want the provider to edit files."
            : $"Diagnosis complete. {result.Notice}";
    }

    private async void FixConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_fixBusy || !_fixHasDiagnosis)
        {
            return;
        }

        var prompt = BuildFixPrompt(
            "I confirm that the provider may make the smallest safe machine changes for this issue.",
            first: false,
            approved: true);
        AppendTranscript("You", "I confirm machine changes.");
        _fixTurns.Add(new ChatTurn("User", "I confirm machine changes."));
        FreebuffPlanModeText.Text = SelectedKind == AiProviderKind.Freebuff
            ? "Plan mode: OFF. This is the confirmed Build turn."
            : "Claude permission mode: acceptEdits for this confirmed change turn.";
        FixStatusText.Text = $"Confirmed. The provider may edit files in {WorkingDirectory}. No shell command approval is offered by this page.";
        var result = await RunProviderTurnAsync(prompt, allowChanges: true, "fix");
        if (result is null)
        {
            return;
        }

        if (result.Cancelled)
        {
            FixStatusText.Text = "Change run cancelled.";
            return;
        }

        if (result.Error is not null || result.ExitCode != 0)
        {
            FixStatusText.Text = $"Change run failed: {result.Error ?? $"exit code {result.ExitCode}"}";
            return;
        }

        var output = result.Output.Trim();
        _fixTurns.Add(new ChatTurn("Assistant", output));
        AppendTranscript("Assistant", output);
        _fixApproved = true;
        FixConfirmButton.IsEnabled = false;
        FreebuffPlanModeText.Text = SelectedKind == AiProviderKind.Freebuff
            ? "Plan mode: OFF. The confirmed Build turn finished."
            : "Claude permission mode: acceptEdits. The confirmed change turn finished.";
        FixStatusText.Text = "Change run finished. Review the transcript above.";
    }

    private void FixCancel_Click(object sender, RoutedEventArgs e)
    {
        _fixCancellation?.Cancel();
        FixStatusText.Text = "Cancelling…";
    }

    private string BuildFixPrompt(string text, bool first, bool approved)
    {
        var builder = new StringBuilder();
        builder.AppendLine("You are helping the owner of a Windows computer through Rigatools.");
        builder.AppendLine($"Issue: {_fixIssue}");
        if (!first && _fixTurns.Count > 0)
        {
            builder.AppendLine("Conversation so far:");
            foreach (var turn in _fixTurns)
            {
                builder.AppendLine($"{turn.Role}: {turn.Text}");
            }
        }

        builder.AppendLine(first ? "The owner says:" : "The owner replies:");
        builder.AppendLine(text);
        if (approved)
        {
            builder.AppendLine("The owner explicitly confirmed machine changes, and plan mode is off for this Build turn. Make the smallest safe file edits or configuration changes. State exactly which files or settings you touch. Do not install software, change Windows services, delete data, or run destructive commands.");
        }
        else
        {
            builder.AppendLine("This is a plan-mode diagnosis (/plan): file writes and changing commands are refused. Explain the likely cause and safe next steps. Mark any step that would change the machine with the word CHANGE.");
        }

        return builder.ToString();
    }

    private void AppendTranscript(string role, string text)
    {
        FixTranscriptBox.AppendText($"{role}: {text}{Environment.NewLine}{Environment.NewLine}");
        FixTranscriptBox.ScrollToEnd();
    }

    private static string MakeSummary(string output, string? error)
    {
        var text = error ?? output.ReplaceLineEndings(" ").Trim();
        return text.Length <= 180 ? text : text[..180] + "…";
    }

    // ---------- Speed up ----------

    private void RefreshProcesses_Click(object sender, RoutedEventArgs e) => RefreshProcessList();

    private void RefreshProcessList()
    {
        if (!_uiReady || _processRefreshBusy || _closing)
        {
            return;
        }

        _processRefreshBusy = true;
        var selectedPid = _selectedProcess?.Sample.Pid;
        var selectedStart = _selectedProcess?.Sample.StartTime;
        try
        {
            _processRows.Clear();
            _processRows.AddRange(_processes.Snapshot()
                .OrderByDescending(process => process.WorkingSet)
                .Select(process => new ProcessRow(process)));
            ProcessGrid.ItemsSource = null;
            ProcessGrid.ItemsSource = _processRows;

            if (selectedPid is { } pid)
            {
                var row = _processRows.FirstOrDefault(candidate =>
                    candidate.Sample.Pid == pid && candidate.Sample.StartTime == selectedStart);
                ProcessGrid.SelectedItem = row;
            }
        }
        finally
        {
            _processRefreshBusy = false;
        }
    }

    private void ProcessGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedProcess = ProcessGrid.SelectedItem as ProcessRow;
        var row = _selectedProcess;
        if (row is null)
        {
            SpeedSelectedText.Text = "Select a process to act on it.";
            SetProcessButtons(false);
            return;
        }

        SpeedSelectedText.Text = $"{row.Sample.Name} · PID {row.Sample.Pid} · {row.Description} · {row.Sample.Path}";
        SetProcessButtons(!row.Sample.Protected);
    }

    private void SetProcessButtons(bool enabled)
    {
        EfficiencyButton.IsEnabled = enabled;
        BelowNormalButton.IsEnabled = enabled;
        IdleButton.IsEnabled = enabled;
        CloseProcessButton.IsEnabled = enabled;
        UndoProcessButton.IsEnabled = _lastProcessAction is not null;
    }

    private void Efficiency_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProcess is not { } row)
        {
            return;
        }

        ApplyProcessAction(row, _processes.ApplyEfficiency(row.Sample.Pid, row.Sample.StartTime));
    }

    private void BelowNormal_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProcess is not { } row)
        {
            return;
        }

        ApplyProcessAction(row, _processes.ApplyPriority(row.Sample.Pid, row.Sample.StartTime, ProcessPriority.BelowNormal));
    }

    private void Idle_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProcess is not { } row)
        {
            return;
        }

        ApplyProcessAction(row, _processes.ApplyPriority(row.Sample.Pid, row.Sample.StartTime, ProcessPriority.Idle));
    }

    private void CloseProcess_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProcess is not { } row || row.Sample.Protected)
        {
            return;
        }

        if (System.Windows.MessageBox.Show(
                this,
                $"Ask {row.Sample.Name} (PID {row.Sample.Pid}) to close? Windows may ask the app to save work.",
                "Close process",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes)
        {
            return;
        }

        ApplyProcessAction(row, _processes.Close(row.Sample.Pid, row.Sample.StartTime));
    }

    private async void UndoProcess_Click(object sender, RoutedEventArgs e)
    {
        if (_lastProcessAction is not { } id)
        {
            return;
        }

        var result = _processes.Undo(id);
        _lastProcessAction = null;
        UndoProcessButton.IsEnabled = false;
        SpeedEffectText.Text = result.Message;
        SpeedLogBox.AppendText($"{DateTime.Now:HH:mm:ss} Undo: {result.Message}{Environment.NewLine}");
        SpeedLogBox.ScrollToEnd();
        _dashboard?.RecordProcessAction(result.Name, "Undo", result.After, result.CanUndo ? "applied" : "rejected");
        await MeasureEffectAsync(result);
    }

    private void ApplyProcessAction(ProcessRow row, ProcessActionResult result)
    {
        SpeedLogBox.AppendText($"{DateTime.Now:HH:mm:ss} {result.Action} · {row.Sample.Name}: {result.Message}{Environment.NewLine}");
        SpeedLogBox.ScrollToEnd();
        SpeedEffectText.Text = $"Applied: {result.Message} Measuring the change in 3 seconds…";
        _lastProcessAction = result.CanUndo ? result.Id : null;
        UndoProcessButton.IsEnabled = _lastProcessAction is not null;
        _dashboard?.RecordProcessAction(
            row.Sample.Name,
            result.Action,
            $"{result.Before} → {result.After}",
            result.CanUndo ? "applied" : "info");
        _ = MeasureEffectAsync(result, row.Sample);
    }

    private async Task MeasureEffectAsync(ProcessActionResult result, ProcessSample? before = null)
    {
        await Task.Delay(3000);
        if (_closing)
        {
            return;
        }

        var after = _processes.Snapshot()
            .FirstOrDefault(process => process.Pid == result.Pid &&
                                       (before is null || process.StartTime == before.StartTime));
        var text = after is null
            ? $"{result.Message} Measured after 3 s: the process exited."
            : before is null
                ? $"{result.Message} Measured after 3 s: CPU {after.CpuPercent:0.0}%, memory {FormatSize(after.WorkingSet)}."
                : $"{result.Message} Measured after 3 s: CPU {before.CpuPercent:0.0}% → {after.CpuPercent:0.0}%, memory {FormatSize(before.WorkingSet)} → {FormatSize(after.WorkingSet)}.";
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => SpeedEffectText.Text = text);
        }
        else
        {
            SpeedEffectText.Text = text;
        }

        _dashboard?.RecordProcessAction(result.Name, result.Action, text, "measured");
    }

    // ---------- MCP ----------

    private void RefreshMcpUi()
    {
        var serverPossible = _dashboard is not null;
        McpServerStatusText.Text = !serverPossible
            ? "Dashboard is not running. Start the app again."
            : _mcp.Settings.ServerEnabled
                ? "Enabled. The endpoint requires the Rigatools token."
                : "Disabled in Settings.";
        McpEndpointText.Text = _dashboard?.LocalUrl is { } url
            ? $"{url.TrimEnd('/')}/mcp"
            : "http://127.0.0.1:6868/mcp";
        McpServerEnabledCheck.IsChecked = _mcp.Settings.ServerEnabled;
        McpCommandEnabledCheck.IsChecked = _mcp.Settings.CommandEnabled;

        var lines = _mcp.Tools.Select(tool =>
        {
            var enabled = tool.Name != "run_command" || _mcp.Settings.CommandEnabled;
            return $"{tool.Name}: {(enabled ? "enabled" : "disabled")} — {tool.Description}";
        });
        var text = string.Join(Environment.NewLine, lines);
        McpToolsText.Text = text;
        McpSettingsListText.Text = text;
    }

    private void SaveMcpSettings_Click(object sender, RoutedEventArgs e)
    {
        _mcp.Settings.ServerEnabled = McpServerEnabledCheck.IsChecked == true;
        _mcp.Settings.CommandEnabled = McpCommandEnabledCheck.IsChecked == true;
        _mcp.Settings.Save();
        RefreshMcpUi();
        McpServerStatusText.Text = _mcp.Settings.ServerEnabled
            ? "Saved. /mcp accepts the same token as the file server."
            : "Saved. /mcp will refuse requests until re-enabled.";
    }

    private async void McpConnect_Click(object sender, RoutedEventArgs e)
    {
        var command = McpCommandBox.Text.Trim();
        if (command.Length == 0)
        {
            McpClientStatusText.Text = "Enter an MCP server command first. No server is bundled.";
            return;
        }

        McpConnectButton.IsEnabled = false;
        McpClientStatusText.Text = "Starting the MCP server command…";
        try
        {
            await _mcpClient.ConnectAsync(command);
            McpToolCombo.ItemsSource = _mcpClient.Tools.Select(tool => tool.Name).ToList();
            McpClientStatusText.Text = $"Connected. {_mcpClient.Tools.Count} tools available.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            McpClientStatusText.Text = $"MCP client error: {ex.Message}";
        }
        finally
        {
            McpConnectButton.IsEnabled = true;
        }
    }

    private async void McpDisconnect_Click(object sender, RoutedEventArgs e)
    {
        await _mcpClient.DisconnectAsync();
        McpToolCombo.ItemsSource = null;
        McpClientStatusText.Text = "Disconnected.";
    }

    private async void McpCall_Click(object sender, RoutedEventArgs e)
    {
        if (!_mcpClient.IsConnected || McpToolCombo.SelectedItem is not string name)
        {
            McpClientStatusText.Text = "Connect and choose a tool first.";
            return;
        }

        McpResultBox.Text = "Calling…";
        try
        {
            McpResultBox.Text = await _mcpClient.CallToolAsync(name, McpArgsBox.Text);
            McpClientStatusText.Text = $"Called {name}.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            McpResultBox.Text = ex.Message;
            McpClientStatusText.Text = "The tool call failed.";
        }
    }

    // ---------- Desktop client ----------

    private async void ClientConnect_Click(object sender, RoutedEventArgs e)
    {
        ClientConnectButton.IsEnabled = false;
        ClientStatusText.Text = "Connecting…";
        try
        {
            await _desktopClient.ConnectAsync(
                ClientAddressBox.Text.Trim(),
                ClientTokenBox.Text.Trim(),
                ClientNameBox.Text.Trim());
            ClientStatusText.Text = "Connected. Send a message or view the file list.";
            RefreshClientTransfers();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException
                                       or UnauthorizedAccessException or System.Net.WebSockets.WebSocketException
                                       or System.Net.Http.HttpRequestException)
        {
            ClientStatusText.Text = $"Client error: {ex.Message}";
        }
        finally
        {
            ClientConnectButton.IsEnabled = true;
        }
    }

    private async void ClientDisconnect_Click(object sender, RoutedEventArgs e)
    {
        await _desktopClient.DisconnectAsync();
        ClientStatusText.Text = "Disconnected.";
        ClientTransfersList.ItemsSource = null;
    }

    private async void ClientSend_Click(object sender, RoutedEventArgs e)
    {
        var text = ClientMessageBox.Text.Trim();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            await _desktopClient.SendMessageAsync(text);
            AddClientMessage($"You: {text}");
            ClientMessageBox.Clear();
            ClientStatusText.Text = "Message sent.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException
                                       or System.Net.WebSockets.WebSocketException)
        {
            ClientStatusText.Text = $"Send failed: {ex.Message}";
        }
    }

    private void AddClientMessage(string message)
    {
        _clientMessages.Add($"{DateTime.Now:HH:mm:ss}  {message}");
        ClientMessagesList.ItemsSource = null;
        ClientMessagesList.ItemsSource = _clientMessages;
    }

    private void RefreshClientTransfers()
    {
        ClientTransfersList.ItemsSource = _desktopClient.Files
            .Select(file => $"{file.Direction} · {file.Name} · {FormatSize(file.Size)}")
            .ToList();
    }

    private sealed record ChatTurn(string Role, string Text);

    private sealed record ProcessRow(ProcessSample Sample)
    {
        public string Name => Sample.Name;
        public string Description => string.IsNullOrWhiteSpace(Sample.Description) ? Sample.Name : Sample.Description;
        public string CpuText => $"{Sample.CpuPercent:0.0}%";
        public string MemoryText => FormatSize(Sample.WorkingSet);
        public string SafetyText => Sample.Protected ? Sample.ProtectionReason : "User app";
    }

    private sealed record PeerRow(string Name, string Detail);
}
