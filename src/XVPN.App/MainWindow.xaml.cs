using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using ServiceLib.Security;
using XVPN.Core;

namespace XVPN.App;

public partial class MainWindow : Window
{
    private const string AppHost = "xvpn.app";
    private const string AppStartUrl = "https://xvpn.app/index.html";
    private const string BrowserHardeningArgs =
        "--disable-background-networking " +
        "--disable-component-update " +
        "--disable-default-apps " +
        "--disable-domain-reliability " +
        "--disable-sync " +
        "--no-first-run " +
        "--disable-client-side-phishing-detection " +
        "--metrics-recording-only";

    private readonly XvpnController _controller;
    private readonly string _runtimeDir;
    private readonly Func<Task> _onRestartAsAdminAsync;

    private bool _isExplicitExit;
    private bool _webInitialized;
    private volatile bool _webReady;
    private Task<XvpnSnapshot>? _loading;
    private XvpnSnapshot? _firstSnapshot;
    private System.Diagnostics.Stopwatch? _launch;
    private long _shownMs, _profilesMs, _browserMs;
    private bool _homePainted;
    private TaskCompletionSource<bool>? _restoreReady;
    private readonly Func<Task> _quitAsync;
    private bool _eventsSubscribed;
    private bool _positionedOnce;
    private bool _placementRestored;
    private string PlacementFile => Path.Combine(_runtimeDir, "window-position.json");

    private void SavePlacement()
    {
        if (_placementRestored)
            WindowPlacement.Save(new WindowInteropHelper(this).Handle, PlacementFile);
    }
    private bool _disposed;

    public MainWindow(
        XvpnController controller,
        string runtimeDir,
        Func<Task> onRestartAsAdminAsync, Func<Task> quitAsync)
    {
        InitializeComponent();

        _controller = controller;
        _quitAsync = quitAsync;
        _runtimeDir = runtimeDir;
        _onRestartAsAdminAsync = onRestartAsAdminAsync;

        Loaded += OnLoadedAsync;
        Closing += OnWindowClosing;
        StateChanged += (_, _) => SyncWindowState();
    }

    private void SyncWindowState()
    {
        if (WindowState == WindowState.Minimized) return;
        var maximized = WindowState == WindowState.Maximized;
        WebView.Margin = new Thickness(maximized ? 0 : 6);
        Grip.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        PostJson(new { type = "windowState", maximized, version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3), maxLocalPort = XvpnController.MaxLocalPort });
    }

    public void PositionBottomRight()
    {
        var workArea = SystemParameters.WorkArea;
        var w = Math.Min(ActualWidth > 0 ? ActualWidth : Width, Math.Max(MinWidth, workArea.Width - 16));
        var h = Math.Min(ActualHeight > 0 ? ActualHeight : Height, Math.Max(MinHeight, workArea.Height - 16));

        Width = w;
        Height = h;
        Left = Math.Max(workArea.Left + 8, workArea.Right - w - 12);
        Top = Math.Max(workArea.Top + 8, workArea.Bottom - h - 12);
    }

    private double _expandedBy;
    private double _expandedWidth;
    private double _shiftedLeft;

    private void SetActivityPanelWidth(bool open)
    {
        if (WindowState != WindowState.Normal) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        var work = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
        var room = (work.Right - PointToScreen(new System.Windows.Point()).X) / dpi;
        if (!open)
        {
            if (_expandedBy > 0 && Math.Abs(ActualWidth - _expandedWidth) < 2)
            {
                var restoredWidth = ActualWidth - _expandedBy;
                Width = restoredWidth;
                Left += Math.Clamp(room - restoredWidth, 0, _shiftedLeft);
            }
            _expandedBy = 0;
            return;
        }
        if (ActualWidth >= 680) return;
        var width = Math.Min(ActualWidth + 300, work.Width / dpi);
        if (width < 680) return; // On narrow screens the panel overlays the list.
        _expandedBy = width - ActualWidth;
        _expandedWidth = width;
        // The panel grows to the right. Move the client only when the screen edge requires it.
        _shiftedLeft = Math.Max(0, width - room);
        Left -= _shiftedLeft;
        Width = width;
    }

    internal async Task<XvpnSnapshot> ShowWhileLoadingAsync(Task<XvpnSnapshot> loading, System.Diagnostics.Stopwatch launch, bool restoring = false)
    {
        if (restoring) _restoreReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _loading = loading;
        _launch = launch;
        if (ShowActivated) ShowAndActivate();
        else Show();
        _shownMs = launch.ElapsedMilliseconds;
        var snapshot = await loading;
        _profilesMs = launch.ElapsedMilliseconds;
        if (!_disposed)
        {
            _firstSnapshot ??= snapshot;
            SubscribeControllerEvents();
        }
        // Keep rollback data until the restored configuration is usable in WebView2.
        if (_restoreReady != null)
        {
            try
            {
                if (!await _restoreReady.Task.WaitAsync(TimeSpan.FromSeconds(45)) || _disposed)
                    throw new InvalidOperationException("Home could not open. Restart XVPN to recover your previous configuration.");
            }
            catch (TimeoutException)
            {
                throw new TimeoutException("Home did not finish loading. Restart XVPN to recover your previous configuration.");
            }
        }
        return snapshot;
    }

    private async Task RecordLaunchAsync()
    {
        if (_homePainted || _launch == null) return;
        _homePainted = true;
        var line = $"{DateTimeOffset.Now:O} v{typeof(MainWindow).Assembly.GetName().Version} " +
            $"elapsed_ms window={_shownMs} profiles={_profilesMs} webview={_browserMs} home={_launch.ElapsedMilliseconds}";
        try
        {
            await File.WriteAllTextAsync(Path.Combine(_runtimeDir, "guiLogs", "xvpn-startup.txt"), line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void ShowAndActivate()
    {
        if (_disposed)
        {
            return;
        }

        if (!_positionedOnce)
        {
            PositionBottomRight();
            _positionedOnce = true;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32WindowHelper.BringToForeground(hwnd);
    }

    public void ToggleVisibility()
    {
        if (IsVisible && IsActive && WindowState != WindowState.Minimized)
        {
            SavePlacement();
            Hide();
        }
        else
        {
            ShowAndActivate();
        }
    }

    public void PrepareForExit()
    {
        if (_disposed)
        {
            return;
        }

        SavePlacement();
        _isExplicitExit = true;
        _disposed = true;
        _restoreReady?.TrySetResult(false);
        _webReady = false;
        UnsubscribeControllerEvents();

        try
        {
            if (WebView.CoreWebView2 != null)
            {
                WebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                WebView.CoreWebView2.NavigationStarting -= OnNavigationStarting;
                WebView.CoreWebView2.FrameNavigationStarting -= OnFrameNavigationStarting;
                WebView.CoreWebView2.NewWindowRequested -= OnNewWindowRequested;
                WebView.CoreWebView2.PermissionRequested -= OnPermissionRequested;
                WebView.CoreWebView2.WebResourceRequested -= OnWebResourceRequested;
            }
            WebView.Dispose();
        }
        catch { }

        try
        {
            Close();
        }
        catch { }
    }

    public void PushToast(string message, string? level = null)
    {
        level ??= XvpnRpcParser.InferToastLevel(message);
        if (level == "error")
        {
            message = XvpnDiagnosticsFormatter.RedactError(message);
            _controller.ReportError("Application", message);
        }
        PostToast(message, level);
    }

    private void PostToast(string message, string level)
    {
        if (!_webReady || _disposed)
        {
            return;
        }

        PostJson(new
        {
            type = "toast",
            message,
            level,
        });
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit)
        {
            e.Cancel = true;
            SavePlacement();
            Hide();
        }
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        if (!_positionedOnce)
        {
            PositionBottomRight();
            _positionedOnce = true;
        }

        if (_webInitialized || _disposed)
        {
            return;
        }

        _placementRestored = true;
        WindowPlacement.Restore(new WindowInteropHelper(this).Handle, PlacementFile);
        _webInitialized = true;
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            var wwwrootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (!Directory.Exists(wwwrootPath))
            {
                throw new DirectoryNotFoundException($"UI directory not found: {wwwrootPath}");
            }

            var userDataFolder = Path.Combine(_runtimeDir, "webview2_data");
            Directory.CreateDirectory(userDataFolder);

            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = BrowserHardeningArgs,
            };

            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder,
                options: options);

            if (_disposed) return;
            await WebView.EnsureCoreWebView2Async(environment);
            _browserMs = _launch?.ElapsedMilliseconds ?? 0;
            if (_loading != null)
            {
                try { _firstSnapshot ??= await _loading; }
                catch { return; } // App.OnStartup reports the failure and shuts down.
                _loading = null;
            }
            if (_disposed) return;

            var core = WebView.CoreWebView2;
            var settings = core.Settings;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsBuiltInErrorPageEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsSwipeNavigationEnabled = false;
            settings.IsPinchZoomEnabled = false;

            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnFrameNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.PermissionRequested += OnPermissionRequested;
            core.WebMessageReceived += OnWebMessageReceived;

            core.SetVirtualHostNameToFolderMapping(
                AppHost,
                wwwrootPath,
                CoreWebView2HostResourceAccessKind.DenyCors);

            SubscribeControllerEvents();
            core.Navigate(AppStartUrl);
        }
        catch (Exception ex)
        {
            if (_restoreReady?.TrySetResult(false) == true) return;
            System.Windows.MessageBox.Show(
                $"Failed to initialize WebView2 UI:\n{ex.Message}",
                "XVPN",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void SubscribeControllerEvents()
    {
        if (_eventsSubscribed)
        {
            return;
        }

        _controller.SnapshotChanged += OnSnapshotChanged;
        _controller.SpeedTick += OnSpeedTick;
        _controller.JobProgress += OnJobProgress;
        _controller.ServerMetric += OnServerMetric;
        _controller.TrafficReceived += OnTrafficReceived;
        _controller.Toast += OnControllerToast;
        _eventsSubscribed = true;
    }

    private void UnsubscribeControllerEvents()
    {
        if (!_eventsSubscribed)
        {
            return;
        }

        _controller.SnapshotChanged -= OnSnapshotChanged;
        _controller.SpeedTick -= OnSpeedTick;
        _controller.JobProgress -= OnJobProgress;
        _controller.ServerMetric -= OnServerMetric;
        _controller.TrafficReceived -= OnTrafficReceived;
        _controller.Toast -= OnControllerToast;
        _eventsSubscribed = false;
    }

    private void OnSnapshotChanged(XvpnSnapshot snapshot)
    {
        if (_disposed) return;
        if (!_webReady)
        {
            // A tray or automatic connection can change state before the page signals ready.
            Dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                if (_webReady) PostJson(new { type = "snapshot", data = snapshot });
                else _firstSnapshot = snapshot;
            });
            return;
        }
        PostJson(new { type = "snapshot", data = snapshot });
    }

    private void OnSpeedTick(double dlMBps, double ulMBps, long sessionSeconds)
    {
        if (!_webReady || _disposed)
        {
            return;
        }

        PostJson(new
        {
            type = "speedTick",
            connected = _controller.IsConnected,
            connecting = _controller.IsConnecting,
            sessionSeconds,
            dlMBps,
            ulMBps,
            blockedEgressCount = EgressGuard.BlockedCount,
            proxyKiB = _controller.ProxyKiB,
            directKiB = _controller.DirectKiB,
        });
    }

    private void OnJobProgress(bool active, string label, int percent)
    {
        if (!_webReady || _disposed)
        {
            return;
        }

        if (active)
        {
            PostJson(new
            {
                type = "jobProgress",
                active,
                label,
                percent,
            });
        }
        else
        {
            PostJson(new
            {
                type = "jobProgress",
                active,
                label,
                percent,
                report = _controller.LastReport,
            });
        }
    }

    private void OnServerMetric(ServerMetricMessage metric)
    {
        if (!_webReady || _disposed)
        {
            return;
        }

        try
        {
            PostJson(metric);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            _controller.ReportError("Server metrics", ex.Message, ex);
        }
    }

    private void OnTrafficReceived(TrafficEvent ev)
    {
        if (!_webReady || _disposed)
        {
            return;
        }

        PostJson(new { type = "traffic", @event = ev });
    }

    private void OnControllerToast(string message)
    {
        PostToast(message, XvpnRpcParser.InferToastLevel(message));
    }

    private void PostJson(object payload)
    {
        if (_disposed)
        {
            return;
        }

        var json = JsonSerializer.Serialize(payload, XvpnJson.CamelCaseCompact);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_disposed || !_webReady)
            {
                return;
            }

            try
            {
                WebView.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch { }
        });
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (XvpnRpcParser.IsAllowedAppUri(e.Request.Uri))
        {
            return;
        }

        var core = WebView.CoreWebView2;
        if (core != null)
        {
            e.Response = core.Environment.CreateWebResourceResponse(
                null,
                403,
                "Forbidden",
                "Content-Type: text/plain");
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!XvpnRpcParser.IsAllowedAppUri(e.Uri))
        {
            e.Cancel = true;
        }
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!XvpnRpcParser.IsAllowedAppUri(e.Uri))
        {
            e.Cancel = true;
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        // Keep navigation inside WebView blocked. Only a user click on the About link opens a browser.
        const string repository = "https://github.com/xenOIvan/XVPN";
        if (!e.IsUserInitiated || e.Uri != repository || _disposed) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(repository) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            PushToast("Could not open your browser. Copy the GitHub address from About.", "warn");
        }
    }

    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        e.State = CoreWebView2PermissionState.Deny;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed || !XvpnRpcParser.IsAllowedAppUri(e.Source))
        {
            return;
        }

        string rawJson;
        try
        {
            rawJson = e.WebMessageAsJson;
        }
        catch
        {
            return;
        }

        if (!XvpnRpcParser.TryParseCommand(rawJson, out var cmd))
        {
            return;
        }

        _ = HandleRpcCommandAsync(cmd);
    }

    private string DisplayFile => Path.Combine(_runtimeDir, "guiConfigs", "xvpn-settings.json");

    private void SendDisplayOptions()
    {
        try
        {
            if (File.Exists(DisplayFile) && JsonSerializer.Deserialize<XvpnDisplayOptions>(
                    File.ReadAllText(DisplayFile), XvpnJson.CamelCaseCompact) is { IsValid: true } options)
            {
                PostJson(new { type = "displayOptions", options });
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            PushToast("Could not read display preferences. Using local defaults.", "warn");
        }
        // Migrate the previous version's browser-only appearance preferences.
        PostJson(new { type = "displayOptions", options = (object?)null });
    }

    private void SaveDisplayOptions(XvpnDisplayOptions options)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DisplayFile)!);
        var temp = DisplayFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(options, XvpnJson.CamelCaseCompact));
        File.Move(temp, DisplayFile, true);
    }

    private async Task RunSourceCommandAsync(XvpnRpcCommand cmd)
    {
        try
        {
            await (cmd.Cmd switch
            {
                "importLinks" => _controller.ImportLinksAsync(cmd.Text!),
                "refreshSource" => _controller.RefreshSourceAsync(cmd.IdValue!),
                "removeSource" => _controller.RemoveSourceAsync(cmd.IdValue!),
                "renameSource" => _controller.RenameSourceAsync(cmd.IdValue!, cmd.Text!),
                _ => throw new InvalidOperationException()
            });
        }
        catch (Exception)
        {
            // Provider exceptions can contain private subscription URLs.
            PushToast("Could not update sources. Check the link or retry after testing finishes.", "error");
        }
        finally
        {
            PostJson(new { type = "sourcesReady" });
        }
    }

    private async Task HandleRpcCommandAsync(XvpnRpcCommand cmd)
    {
        try
        {
            switch (cmd.Cmd)
            {
                case "ready":
                    _webReady = true;
                    SendDisplayOptions();
                    SyncWindowState();
                    var snapshot = _firstSnapshot ?? await _controller.GetSnapshotAsync();
                    _firstSnapshot = null;
                    PostJson(new { type = "snapshot", data = snapshot });
                    Loading.Visibility = Visibility.Collapsed;
                    WebView.Visibility = Visibility.Visible;
                    break;
                case "homePainted":
                    if (!_webReady || _disposed) break;
                    _restoreReady?.TrySetResult(true);
                    await RecordLaunchAsync();
                    break;

                case "setDisplayOptions":
                    SaveDisplayOptions(cmd.Display!);
                    break;
                case "setTestOptions":
                    await _controller.SetTestOptionsAsync(cmd.Tests!);
                    break;
                case "setLocalPort":
                    await _controller.SetLocalPortAsync(cmd.Port!.Value);
                    break;
                case "saveConfig":
                    await SaveConfigurationAsync();
                    break;
                case "loadConfig":
                    await LoadConfigurationAsync();
                    break;
                case "importLinks":
                case "renameSource":
                case "removeSource":
                case "refreshSource":
                    await RunSourceCommandAsync(cmd);
                    break;

                case "connect":
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _controller.ConnectAsync();
                        }
                        catch (Exception ex)
                        {
                            PushToast($"Connect error: {ex.Message}", "error");
                        }
                    });
                    break;

                case "disconnect":
                    _controller.CancelPendingConnect();
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _controller.DisconnectAsync();
                        }
                        catch (Exception ex)
                        {
                            PushToast($"Disconnect error: {ex.Message}", "error");
                        }
                    });
                    break;

                case "quit":
                    await _quitAsync();
                    break;

                case "hideToTray":
                    await Dispatcher.InvokeAsync(Hide);
                    break;

                case "resetWindow":
                    WindowState = WindowState.Normal;
                    _expandedBy = _shiftedLeft = 0;
                    var area = SystemParameters.WorkArea;
                    Width = Math.Min(908, area.Width);
                    Height = Math.Min(760, area.Height);
                    Left = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width));
                    Top = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
                    SavePlacement();
                    break;

                case "toggleMaximize":
                    WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    break;

                case "dragWindow":
                    await Dispatcher.InvokeAsync(() =>
                    {
                        var hwnd = new WindowInteropHelper(this).Handle;
                        Win32WindowHelper.BeginWindowDrag(hwnd);
                    });
                    break;

                case "takeOverLegacy":
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _controller.TakeOverFromLegacyV2rayNAsync();
                        }
                        catch (Exception ex)
                        {
                            PushToast($"Takeover error: {ex.Message}", "error");
                        }
                    });
                    break;

                case "restartAsAdmin":
                    await _onRestartAsAdminAsync();
                    break;

                case "setAutoBest":
                    await _controller.SetAutoBestAsync(cmd.BoolValue!.Value);
                    break;

                case "setActivityPanel":
                    SetActivityPanelWidth(cmd.BoolValue!.Value);
                    break;

                case "setTunMode":
                    await _controller.SetTunModeAsync(cmd.BoolValue!.Value);
                    break;

                case "setSysProxy":
                    await _controller.SetSysProxyAsync(cmd.BoolValue!.Value);
                    break;

                case "refreshCachedRanking":
                    await _controller.RefreshCachedRankingAsync();
                    break;

                case "runUpdateAndScore":
                    await _controller.RunUpdateTestAndScoreAsync();
                    break;

                case "cancelJob":
                    _controller.CancelJob();
                    break;

                case "selectServer":
                    await _controller.ConnectToServerAsync(cmd.IdValue!);
                    break;

                case "deleteServer":
                    await _controller.DeleteServerAsync(cmd.IdValue!);
                    break;

                case "undoDelete":
                    await _controller.UndoDeleteAsync();
                    break;

                case "retestServer":
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _controller.RetestServerAsync(cmd.IdValue!);
                        }
                        catch (Exception ex)
                        {
                            PushToast($"Retest error: {ex.Message}", "error");
                        }
                    });
                    break;

                case "toggleFavorite":
                    await _controller.ToggleFavoriteAsync(cmd.IdValue!);
                    break;

                case "clearTraffic":
                    _controller.ClearTraffic();
                    break;

                case "addTrafficOverride":
                    await _controller.AddTrafficOverrideAsync(cmd.Host!, cmd.Target!);
                    break;

                case "removeTrafficOverride":
                    await _controller.RemoveTrafficOverrideAsync(cmd.Host!);
                    break;

                case "setRoutingProfile":
                    await _controller.SetRoutingProfileAsync(cmd.IdValue!);
                    break;

                case "setHideNoTls":
                    await _controller.SetHideNoTlsAsync(cmd.BoolValue!.Value);
                    break;
            }
        }
        catch (Exception ex)
        {
            if (cmd.Cmd is "setTestOptions" or "setLocalPort")
                PostJson(new { type = "snapshot", data = await _controller.GetSnapshotAsync() });
            PushToast($"Command '{cmd.Cmd}' error: {ex.Message}", "error");
        }
    }
}
