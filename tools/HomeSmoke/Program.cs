using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using Microsoft.Web.WebView2.Wpf;
using ServiceLib.Enums;
using ServiceLib.Handler;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Helper;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Entities;
using XVPN.App;
using XVPN.Core;

internal static class Program
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    private static void CheckResizeHandles(Window window)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        var width = window.ActualWidth;
        var height = window.ActualHeight;
        foreach (var (x, y, expected) in new[] {
            (2d, height / 2, 10), (width - 2, height / 2, 11), (width / 2, 2d, 12),
            (width / 2, height - 2, 15), (width - 2, height - 2, 17) })
        {
            var p = window.PointToScreen(new Point(x, y));
            var hit = SendMessage(handle, 0x84 /* WM_NCHITTEST */, 0, ((int)p.Y << 16) | ((int)p.X & 0xffff));
            if (hit != expected) throw new Exception($"Resize hit {hit}, expected {expected}");
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--check-subscriptions"]) return ProfileCheck.RunAsync(checkSubscriptions: true).GetAwaiter().GetResult();
        if (args is ["--check-xray"]) return ProfileCheck.RunAsync(checkXray: true).GetAwaiter().GetResult();
        if (args is ["--profiles"]) return ProfileCheck.RunAsync().GetAwaiter().GetResult();
        // The WebView2 runtime may hold BrowserMetrics files until the WPF host exits.
        if (args.Length == 0 || args is ["--startup"])
        {
            var workspace = Directory.CreateTempSubdirectory("xvpn-home-").FullName;
            try
            {
                var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(Program).Assembly.Location);
                start.ArgumentList.Add(args.Length == 0 ? "--child" : "--startup-child");
                start.Environment["XVPN_SMOKE_TEMP"] = workspace;
                using var child = System.Diagnostics.Process.Start(start)!;
                if (!child.WaitForExit(90000))
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit();
                    throw new TimeoutException("Smoke host did not exit.");
                }
                return child.ExitCode;
            }
            finally
            {
                // WebView2 can hold the metrics file briefly after the child exits.
                for (var i = 0; ; i++)
                {
                    try { Directory.Delete(workspace, recursive: true); break; }
                    catch (IOException) when (i < 240) { Thread.Sleep(250); }
                    catch (UnauthorizedAccessException) when (i < 240) { Thread.Sleep(250); }
                }
            }
        }
        if (args is not (["--child"] or ["--startup-child"])) return 2;
        var parent = Environment.GetEnvironmentVariable("XVPN_SMOKE_TEMP")!;
        if (string.IsNullOrEmpty(parent)) return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                var root = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
                if (args is ["--startup-child"]) await MeasureStartupAsync(root);
                else await VerifyAsync(root);
                Console.WriteLine("HOME_SMOKE=OK");
                app.Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                app.Shutdown(1);
            }
        };
        return app.Run();
    }

    // A cold WebView profile and synthetic SQLite data. No provider, proxy or TUN access.
    private static async Task MeasureStartupAsync(string root)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var controller = new XvpnController(new NoSystemProxy());
        MainWindow? window = null;
        try
        {
            var loading = Task.Run(async () =>
            {
                await controller.InitializeAsync(false, root, root);
                await SQLiteHelper.Instance.RunInTransactionAsync(db =>
                {
                    for (int i = 0; i < 252; i++)
                        db.Insert(new ProfileItem
                        {
                            IndexId = $"sample-{i}", ConfigType = EConfigType.SOCKS,
                            CoreType = ECoreType.Xray, Address = "127.0.0.1",
                            Port = 20000 + i, Remarks = $"Local sample {i}"
                        });
                });
                ProfileExManager.Instance.RecordMeasurement("sample-203", 23, 16.4m, null);
                ProfileExManager.Instance.RecordMeasurement("sample-94", 98, 1.4m, null);
                ProfileExManager.Instance.RecordMeasurement("sample-3", -1, 0, null);
                await ProfileExManager.Instance.SaveTo(throwOnFailure: true);
                await ProfileExManager.Instance.Init();
                return await controller.GetSnapshotAsync();
            });
            window = new MainWindow(controller, root, () => throw new InvalidOperationException(),
                () => Task.CompletedTask) { ShowInTaskbar = false, ShowActivated = false };
            var readyTask = window.ShowWhileLoadingAsync(loading, clock, restoring: true);
            window.Left = -10000;
            var shown = clock.ElapsedMilliseconds;
            await readyTask;
            var browser = (WebView2)window.FindName("WebView");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (browser.CoreWebView2 == null) await Task.Delay(20, timeout.Token);
            while (await browser.ExecuteScriptAsync("document.querySelector('#app.god #activeName')?.textContent === 'Local sample 203' && document.querySelector('#dailyDelay').textContent === '23 ms' && document.querySelector('#rankingAge').textContent.includes('2 working')").WaitAsync(timeout.Token) != "true")
                await Task.Delay(20, timeout.Token);
            var ready = clock.ElapsedMilliseconds;
            if (await browser.ExecuteScriptAsync("!document.querySelector('.daily-picks') && !!document.querySelector('.hero-meta #dailyChoices') && document.querySelector('#dailyAutoBest').getAttribute('aria-checked') === 'true' && document.querySelectorAll('.daily-choice').length === 2 && document.querySelector('.daily-choice').dataset.id === 'sample-203' && document.querySelector('.daily-choice').textContent === ''") != "true")
                throw new Exception("Missing cached quick choices or auto-switch default");
            if (controller.IsConnected || (await controller.GetSnapshotAsync()).JobActive) throw new Exception("Startup made an unsolicited connection or test");
            await browser.ExecuteScriptAsync("document.querySelector('[data-mode=simple]').click()");
            while (await browser.ExecuteScriptAsync("document.querySelectorAll('.srv-row').length >= 252 && document.querySelector('.srv-name')?.textContent === 'Local sample 203' && document.querySelector('.m-sp')?.textContent.includes('16.4')").WaitAsync(timeout.Token) != "true")
                await Task.Delay(20, timeout.Token);
            Console.WriteLine("Cached startup, best eligible selection and saved speed ranking OK");
            var logPath = Path.Combine(root, "guiLogs", "xvpn-startup.txt");
            for (int i = 0; i < 100 && !File.Exists(logPath); i++) await Task.Delay(20);
            if (!File.Exists(logPath)) throw new Exception("Startup timing log not written");
            Console.WriteLine(await File.ReadAllTextAsync(logPath));
            Console.WriteLine($"XVPN {typeof(MainWindow).Assembly.GetName().Version} window={shown} total={ready} ms");
        }
        finally
        {
            window?.PrepareForExit();
            await controller.ShutdownAsync();
            await SQLiteHelper.Instance.DisposeDbConnectionAsync();
        }
    }

    private static void CheckPlacement(string root)
    {
        var path = Path.Combine(root, "placement-test.json");
        var work = SystemParameters.WorkArea;
        var window = new Window
        {
            Left = work.Left + 24, Top = work.Top + 32, Width = 400, Height = 410,
            ShowActivated = false, Opacity = 0, ShowInTaskbar = false
        };
        try
        {
            window.Show();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            WindowPlacement.Save(hwnd, path);
            var first = File.ReadAllText(path);
            window.Left += 72;
            window.Top += 50;
            window.Width += 30;
            if (!WindowPlacement.Restore(hwnd, path)) throw new Exception("Could not restore placement");
            WindowPlacement.Save(hwnd, path);
            if (first != File.ReadAllText(path)) throw new Exception("Window placement did not round-trip");
            foreach (var invalid in new[] { "{", """{"Left":99999,"Top":99999,"Right":100419,"Bottom":100759}""" })
            {
                File.WriteAllText(path, invalid);
                if (WindowPlacement.Restore(hwnd, path)) throw new Exception("Invalid or disconnected display accepted");
            }
            Console.WriteLine("WINDOW_PLACEMENT=OK");
        }
        finally { window.Close(); }
    }

    private static async Task CheckProxyFailureAsync(Config config, TcpListener provider)
    {
        // The configured port is closed after disconnect. A direct retry would reach the provider.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string? message = null;
        var summary = await SubscriptionHandler.UpdateProcessWithSummaryAsync(config, "smoke", true,
            (_, _) => Task.CompletedTask, timeout.Token, (_, _, reason, _) => message = reason);
        if (provider.Pending() || summary != (1, 0, 1) || message?.Contains("VPN") != true)
            throw new Exception("Unavailable proxy did not stop the subscription refresh");

        // A proxy that accepts the SOCKS greeting but refuses the actual connection must also fail closed.
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var original = config.Inbound[0].LocalPort;
        config.Inbound[0].LocalPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        var attempts = 0;
        var refuse = Task.Run(async () =>
        {
            try
            {
                while (!timeout.IsCancellationRequested)
                {
                    using var client = await proxy.AcceptTcpClientAsync(timeout.Token);
                    var stream = client.GetStream();
                    var hello = new byte[3];
                    await stream.ReadExactlyAsync(hello, timeout.Token);
                    await stream.WriteAsync(new byte[] { 5, 0 }, timeout.Token);
                    attempts++;
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        });
        try
        {
            summary = await SubscriptionHandler.UpdateProcessWithSummaryAsync(config, "smoke", true,
                (_, _) => Task.CompletedTask, timeout.Token);
            if (provider.Pending() || attempts < 2 || summary != (1, 0, 1))
                throw new Exception("Failed proxy download fell back to a direct request");
        }
        finally
        {
            config.Inbound[0].LocalPort = original;
            timeout.Cancel();
            await refuse;
        }
        Console.WriteLine("No direct provider request after either proxy failure OK");
    }

    private static async Task VerifyAsync(string root)
    {
        CheckPlacement(root);
        foreach (var name in new[] { "Disconnected", "Connecting", "Connected", "Cleanup" })
        {
            using var icon = TrayIconManager.LoadIcon(name);
            if (icon.Handle == IntPtr.Zero || icon.Width < 16) throw new Exception($"Invalid tray icon: {name}");
        }
        Console.WriteLine("Four embedded tray icons OK");
        var controller = new XvpnController(new NoSystemProxy());
        MainWindow? window = null;
        try
        {
            // Only executable assets are copied. All profiles and preferences are synthetic.
            var runtime = XvpnBootstrapService.PeekRuntimeDirectoryPath();
            foreach (var asset in new[] { "bin/xray/xray.exe", "bin/geoip.dat", "bin/geosite.dat" })
            {
                var dest = Path.Combine(root, asset);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(runtime, asset), dest);
            }

            await controller.InitializeAsync(false, root, root);
            var config = AppManager.Instance.Config;
            config.SystemProxyItem = new() { SysProxyType = ESysProxyType.ForcedClear };
            config.TunModeItem.EnableTun = false;
            using var upstream = new TcpListener(IPAddress.Loopback, 0);
            upstream.Start();
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            config.Inbound = [new InItem { Protocol = "socks", LocalPort = port, SniffingEnabled = false }];
            var profile = new ProfileItem
            {
                CoreType = ECoreType.Xray, Address = "127.0.0.1",
                Port = ((IPEndPoint)upstream.LocalEndpoint).Port, Remarks = "Local smoke"
            };
            await ConfigHandler.AddSocksServer(config, profile);
            var other = new ProfileItem
            {
                CoreType = ECoreType.Xray, Address = "127.0.0.1",
                Port = profile.Port, Remarks = "Other smoke"
            };
            await ConfigHandler.AddSocksServer(config, other);
            await ConfigHandler.SetDefaultServerIndex(config, profile.IndexId);
            controller.Toast += msg => Console.WriteLine("Smoke: " + msg);
            var quitRequested = false;
            window = new MainWindow(controller, root, () => throw new InvalidOperationException(),
                () => { quitRequested = true; return Task.CompletedTask; })
            {
                ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000
            };
            window.Show();
            window.Left = -10000;
            var browser = (WebView2)window.FindName("WebView");
            async Task Until(string expression)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!timeout.IsCancellationRequested)
                {
                    if (browser.CoreWebView2 != null &&
                        await browser.ExecuteScriptAsync(expression).WaitAsync(timeout.Token) == "true") return;
                    await Task.Delay(100);
                }
                throw new TimeoutException(expression);
            }
            await Until("document.querySelector('#app.god #activeName')?.textContent === 'Local smoke' && document.querySelector('#dailyChart').clientHeight > 30 && !document.querySelector('#srvList').offsetWidth");
            await Until("document.querySelector('[data-mode=god]')?.textContent === 'Quick' && !!document.querySelector('#dailyReload') && document.querySelector('#tunSwitch b')?.textContent === 'Tunnel Entire System'");
            await Until("document.querySelector('#tunSwitch').offsetWidth > 0 && document.querySelector('#proxySwitch').offsetWidth > 0 && !document.querySelector('#activity').offsetWidth");
            await browser.ExecuteScriptAsync("document.querySelector('[data-mode=simple]').click()");
            await Until("document.querySelector('.active-srv .srv-name')?.textContent === 'Local smoke'");
            if (window.Icon == null) throw new Exception("Missing taskbar icon");
            await Until("document.querySelectorAll('.rate-group svg').length === 2 && document.querySelector('#statusMark')?.getAttribute('d')?.length > 0");
            var idleMark = await browser.ExecuteScriptAsync("document.querySelector('#statusMark').getAttribute('d')");
            await Until("document.querySelector('#appVersion').textContent === 'v" + typeof(MainWindow).Assembly.GetName().Version!.ToString(3) + "'");
            await Until("document.querySelector('#app.simple') && !document.querySelector('#srvSearch').offsetWidth && !document.querySelector('.srv-proto').offsetWidth && document.querySelector('.m-ms').offsetWidth > 0 && document.querySelector('.m-sp').offsetWidth > 0");
            await Until("document.querySelector('#autoBest').getAttribute('aria-checked') === 'true' && document.querySelector('#updateAllBtn').offsetHeight >= 40");
            await browser.ExecuteScriptAsync("document.querySelector('.srv-row:not(.active-srv) .srv-pick').click()");
            await Until("document.querySelector('.selected-srv .srv-name')?.textContent === 'Other smoke'");
            if (controller.IsConnected || config.IndexId != profile.IndexId) throw new Exception("Click activated a connection");
            await browser.ExecuteScriptAsync("document.querySelector('#srvSearch').dispatchEvent(new KeyboardEvent('keydown',{key:'Delete',bubbles:true}))");
            await Until("document.querySelectorAll('.srv-row').length === 2");
            await browser.ExecuteScriptAsync("document.dispatchEvent(new KeyboardEvent('keydown',{key:'Delete'}))");
            await Until("document.querySelectorAll('.srv-row').length === 1");
            if (await AppManager.Instance.GetProfileItem(other.IndexId) != null) throw new Exception("Deletion not persisted");
            await browser.ExecuteScriptAsync("document.dispatchEvent(new KeyboardEvent('keydown',{key:'z',ctrlKey:true}))");
            await Until("document.querySelectorAll('.srv-row').length === 2");
            if ((await AppManager.Instance.GetProfileItem(other.IndexId))?.Port != profile.Port)
                throw new Exception("Undo lost profile fields");
            Console.WriteLine("Version, selection, Delete and Ctrl+Z OK");

            // Deliver deterministic successful results through the native WebView bridge, without external probes.
            void Send(object message) => browser.CoreWebView2.PostWebMessageAsJson(
                System.Text.Json.JsonSerializer.Serialize(message, XvpnJson.CamelCaseCompact));
            Send(new { type = "jobProgress", active = true, label = "Latency 0/2", percent = 20 });
            await Until("document.querySelectorAll('.pending-result').length === 2 && document.querySelector('#jobWorking')?.textContent === '0 working'");
            Send(new ServerMetricMessage(other.IndexId, 50, null, 65));
            await Until("document.querySelector('#jobWorking')?.textContent === '1 working' && document.querySelector('#jobBest').textContent.endsWith('Other smoke') && document.querySelector('.srv-name').textContent === 'Other smoke' && document.querySelectorAll('.pending-result').length === 1");
            var older = (await controller.GetSnapshotAsync()) with { JobActive = true, TestedIds = [], JobLabel = "Earlier snapshot" };
            Send(new { type = "snapshot", data = older });
            await Until("document.querySelector('#jobLabel')?.textContent === 'Earlier snapshot' && document.querySelector('#jobWorking').textContent === '1 working' && document.querySelectorAll('.pending-result').length === 1");
            Send(new { type = "jobProgress", active = false, report = "Test cancelled. 1 new result kept." });
            await Until("document.querySelectorAll('.previous-result').length === 1 && !document.querySelector('.pending-result')");
            Send(new { type = "jobProgress", active = true, label = "Latency 0/2", percent = 20 });
            await Until("document.querySelectorAll('.pending-result').length === 1 && document.querySelector('.previous-result') && document.querySelector('#jobBest')?.textContent === 'Waiting for results'");
            Send(new ServerMetricMessage(other.IndexId, 50, null, 65));
            Send(new ServerMetricMessage(profile.IndexId, 25, null, 80));
            await Until("document.querySelector('#jobWorking')?.textContent === '2 working' && document.querySelector('.srv-name').textContent === 'Local smoke'");
            Send(new ServerMetricMessage(other.IndexId, 50, 25, 99));
            await Until("document.querySelector('#jobWorking')?.textContent === '2 working' && document.querySelector('.srv-name').textContent === 'Other smoke' && document.querySelector('#jobBest').textContent.endsWith('Other smoke')");
            Send(new { type = "snapshot", data = await controller.GetSnapshotAsync() });
            await Until("!document.querySelector('#jobWorking') && !document.querySelector('.previous-result')");
            Console.WriteLine("Incremental ranking, speed update, pending and previous results OK");
            await browser.ExecuteScriptAsync("document.querySelector('[data-mode=advanced]').click()");
            await Until("document.querySelector('#srvSearch').offsetWidth > 0 && document.querySelector('.srv-proto').offsetWidth > 0");
            await Until("getComputedStyle(document.querySelector('.add-links')).borderTopWidth === '0px' && getComputedStyle(document.querySelector('.add-links')).backgroundColor === 'rgba(0, 0, 0, 0)'");
            if (window.ActualWidth > 680)
            {
                await Until("document.querySelector('#activity').offsetWidth > 0");
                await browser.ExecuteScriptAsync("document.querySelector('#hideActivity').click()");
            }
            CheckResizeHandles(window);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await Until("innerWidth <= 380 && innerHeight <= 580 && document.querySelector('.traffic-bar').scrollWidth <= innerWidth");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=maximize]').click()");
            await Until("document.querySelector('[data-action=maximize]').title === 'Restore'");
            if (window.WindowState != WindowState.Maximized || browser.Margin.Left != 0)
                throw new Exception("Window did not maximize");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=open-settings]').click()");
            await Until("!!document.querySelector('[data-action=close-settings]')");
            await Until("document.querySelector('[data-action=maximize]').title === 'Restore'");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=maximize]').click()");
            await Until("document.querySelector('[data-action=maximize]').title === 'Maximize'");
            if (window.WindowState != WindowState.Normal || browser.Margin.Left < 5)
                throw new Exception("Window did not restore");
            CheckResizeHandles(window);
            await browser.ExecuteScriptAsync("""
              window.appearance = function(size,spacing) {
                for (const [id,val] of [['fontSize',size],['spacing',spacing]]) {
                  const input = document.getElementById(id);
                  input.value = val;
                  input.dispatchEvent(new Event('change',{bubbles:true}));
                }
              };
              window.appearance('150','roomy');
              """);
            await Until("getComputedStyle(document.documentElement).fontSize === '15px' && localStorage.getItem('xvpn.spacing') === 'roomy'");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=close-settings]').click()");
            await Until("parseFloat(getComputedStyle(document.querySelector('.srv-pick')).paddingTop) >= 12 && document.querySelector('#app').scrollWidth <= innerWidth");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=open-settings]').click()");
            await Until("document.querySelector('#fontSize').value === '150' && document.querySelector('#spacing').value === 'roomy'");
            await browser.ExecuteScriptAsync("window.appearance('115','comfortable')");
            Console.WriteLine("Native resizing, maximize, restore, font size and spacing OK");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=close-settings]').click()");
            await Until("document.querySelector('#powerBtn')?.getAttribute('aria-label') === 'Connect'");
            Console.WriteLine("WebView2, snapshot, active row and settings OK");
            var blocked = await controller.GetSnapshotAsync();
            if (!blocked.LegacyDetected || XvpnResumeState.Target(blocked with { BestIndexId = other.IndexId }, true, false) != null)
                throw new Exception("Occupied port allowed automatic resume");
            reservation.Stop();
            await browser.ExecuteScriptAsync("""
                const pick = document.querySelector('.srv-row:not(.active-srv) .srv-pick');
                pick.click(); pick.click(); pick.dispatchEvent(new MouseEvent('dblclick',{bubbles:true}));
                """);
            await Until("document.querySelector('.active-srv .srv-name')?.textContent === 'Other smoke'");
            await Until("document.querySelector('#powerBtn')?.getAttribute('aria-label') === 'Disconnect'");
            if (await browser.ExecuteScriptAsync("document.querySelector('#statusMark').getAttribute('d')") == idleMark)
                throw new Exception("Connection status graphic did not change");
            if (controller.NextAutoTestUnixMs <= DateTimeOffset.UtcNow.AddMinutes(9).ToUnixTimeMilliseconds())
                throw new Exception("Missing ten minute schedule while connected");
            if (!controller.IsConnected || CoreManager.Instance.MainProcessId == null)
                throw new Exception("Missing Xray process");
            if (Directory.EnumerateFiles(Path.Combine(root, "binConfigs"), "*.json").Any())
                throw new Exception("Xray launch wrote a config to disk");
            await browser.ExecuteScriptAsync("document.querySelector('.srv-row:not(.active-srv) .srv-pick').click()");
            await Until("document.querySelector('.selected-srv .srv-name')?.textContent === 'Local smoke'");
            if (config.IndexId != other.IndexId) throw new Exception("Connected single click switched server");
            await controller.DeleteServerAsync(other.IndexId);
            if (await AppManager.Instance.GetProfileItem(other.IndexId) == null) throw new Exception("Removed live connection");
            await CheckLocalTrafficAsync(upstream, port).WaitAsync(TimeSpan.FromSeconds(6));
            await Until("document.querySelector('#logFeed .log-host')?.textContent === '127.0.0.1'");
            var initialLeft = window.Left;
            await browser.ExecuteScriptAsync("document.querySelector('#panelToggle').click()");
            await Until("document.querySelector('#activity').offsetWidth > 0 && document.querySelector('.dest-top b')?.textContent === '127.0.0.1' && document.querySelector('.route0 b')?.textContent === '1'");
            await CheckLocalTrafficAsync(upstream, port).WaitAsync(TimeSpan.FromSeconds(6));
            await Until("document.querySelectorAll('.dest').length === 1 && document.querySelector('.dest-top span').textContent === '2 hits'");
            await Until("innerWidth > 655 && document.querySelector('#activity').getBoundingClientRect().left >= document.querySelector('#client').getBoundingClientRect().right && !!document.querySelector('#activity #windowActions [data-action=maximize]')");
            if (Math.Abs(window.Left - initialLeft) > 2) throw new Exception("Unexpected move while expanding to the right");
            await browser.ExecuteScriptAsync("document.querySelector('[data-route=\"1\"]').click()");
            await Until("document.querySelectorAll('.dest').length === 0");
            await browser.ExecuteScriptAsync("document.querySelector('#hideActivity').click()");
            await Until("!document.querySelector('#activity').offsetWidth && innerWidth <= 380");
            await Until("!!document.querySelector('.hero-actions #windowActions [data-action=maximize]') && document.querySelectorAll('[data-action=quit]').length === 1");
            Console.WriteLine("Activity right-side expansion, window controls, grouping and route filters OK");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=toggle-full-log]').click()");
            await Until("document.querySelector('.full-log-switch').getAttribute('aria-checked') === 'true' && document.querySelector('#logFeed.full-log').textContent.includes('accepted tcp:127.0.0.1:')");
            await Until("document.querySelector('#logFeed').scrollWidth <= document.querySelector('#logFeed').clientWidth && document.querySelector('#appFooter').getBoundingClientRect().bottom <= innerHeight + 1");
            await browser.ExecuteScriptAsync("document.querySelector('.expand-log').click()");
            await Until("document.querySelector('#logFeed').clientHeight > innerHeight / 2 && !document.querySelector('#srvList').offsetHeight && document.querySelector('.log-back').offsetHeight > 0");
            await browser.ExecuteScriptAsync("document.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape'}))");
            await Until("document.querySelector('#srvList').offsetHeight > 0 && !!document.querySelector('#logFeed.full-log')");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=toggle-full-log]').click()");
            await Until("!!document.querySelector('#logFeed .log-host')");
            window.Width = 600;
            window.Height = 800;
            Console.WriteLine("Full Xray traffic and compact view OK");
            var resumable = controller.CanResumeOnQuit;
            if (!resumable) throw new Exception("Local Xray session was not eligible for resume");
            await browser.ExecuteScriptAsync("document.querySelector('#powerBtn').click()");
            await Until("document.querySelector('#powerBtn')?.getAttribute('aria-label') === 'Connect'");
            if (controller.IsConnected || CoreManager.Instance.MainProcessId != null)
                throw new Exception("Core still running");
            if (controller.CanResumeOnQuit) throw new Exception("Disconnected session remained eligible for resume");
            if (controller.NextAutoTestUnixMs != 0) throw new Exception("Disconnect left an automatic test scheduled");
            Console.WriteLine("Xray local traffic and disconnect OK");

            // Replay the connected quit decision and resume the cached server on the local Xray peer.
            var resume = new XvpnResumeState(root, "smoke");
            resume.RecordExit(resumable, true);
            ProfileExManager.Instance.RecordMeasurement(other.IndexId, 20, 2, null);
            await ProfileExManager.Instance.SaveTo(throwOnFailure: true);
            await ProfileExManager.Instance.Init();
            var target = XvpnResumeState.Target(await controller.GetSnapshotAsync(), resume.Consume(), false);
            if (target != other.IndexId || resume.Consume() || !await controller.ConnectToServerAsync(target!))
                throw new Exception("Could not resume cached loopback profile");
            await CheckLocalTrafficAsync(upstream, port).WaitAsync(TimeSpan.FromSeconds(6));
            await controller.DisconnectAsync();
            Console.WriteLine("Occupied port guard and one-time reconnect through local Xray OK");

            // Drop the tunnel between choosing Refresh and issuing the HTTP request.
            using (var provider = new TcpListener(IPAddress.Loopback, 0))
            {
                provider.Start();
                var source = new SubItem { Id = "race", Remarks = "Loopback", Enabled = true,
                    Url = $"http://127.0.0.1:{((IPEndPoint)provider.LocalEndpoint).Port}/source" };
                await SQLiteHelper.Instance.InsertAsync(source);
                if (!await controller.ConnectAsync()) throw new Exception("Test reconnect failed");
                void DisconnectBeforeRequest(string message)
                {
                    if (message == "Refreshing subscription…")
                        controller.DisconnectAsync().GetAwaiter().GetResult();
                }
                controller.Toast += DisconnectBeforeRequest;
                try
                {
                    await Task.Run(() => controller.RefreshSourceAsync(source.Id)).WaitAsync(TimeSpan.FromSeconds(15));
                    if (controller.IsConnected || provider.Pending()) throw new Exception("Disconnect downgraded a VPN refresh");
                    Console.WriteLine("Disconnect during subscription refresh kept the proxy requirement OK");
                }
                finally
                {
                    controller.Toast -= DisconnectBeforeRequest;
                    await SQLiteHelper.Instance.DeleteAsync(source);
                }
            }

            // Exercise the real update button and message bridge. An unsupported profile
            // emits a failed metric without starting an external latency or speed probe.
            await controller.DeleteServerAsync(other.IndexId);
            if (!string.IsNullOrEmpty(config.IndexId)) throw new Exception("Stale active server after deletion");
            await controller.UndoDeleteAsync();
            if (config.IndexId != other.IndexId) throw new Exception("Default lost after undo");
            await controller.DeleteServerAsync(other.IndexId);
            profile.ConfigType = EConfigType.Custom;
            profile.CoreType = ECoreType.sing_box;
            await SQLiteHelper.Instance.UpdateAsync(profile);
            using var feed = new TcpListener(IPAddress.Loopback, 0);
            feed.Start();
            var feedPort = ((IPEndPoint)feed.LocalEndpoint).Port;
            await SQLiteHelper.Instance.InsertAsync(new SubItem
            {
                Id = "smoke", Remarks = "Loopback", Url = $"http://127.0.0.1:{feedPort}/private-subscription",
                MoreUrl = "", Enabled = true
            });
            await CheckProxyFailureAsync(config, feed);
            await browser.ExecuteScriptAsync("""
                window.chrome.webview.addEventListener('message', ({data}) => {
                    if (data.type === 'serverMetric' && data.indexId &&
                        Object.hasOwn(data, 'speedMBps') && data.delayMs === 0)
                        window.receivedMetric = true;
                });
                """);
            await browser.ExecuteScriptAsync("document.querySelector('[data-mode=simple]').click(); document.querySelector('#autoBest').click()");
            await Until("document.querySelector('#autoBest').getAttribute('aria-checked') === 'false'");
            await browser.ExecuteScriptAsync("document.querySelector('#autoBest').click()");
            await Until("document.querySelector('#autoBest').getAttribute('aria-checked') === 'true'");
            if (controller.NextAutoTestUnixMs != 0 || feed.Pending() || (await controller.GetSnapshotAsync()).JobActive)
                throw new Exception("Offline auto-switch started a test");
            await browser.ExecuteScriptAsync("document.querySelector('#updateAllBtn').click()");
            using (var request = await feed.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(8)))
            {
                await Until("document.querySelector('#jobWorking')?.textContent === '0 working' && !!document.querySelector('.pending-result') && document.querySelector('#jobBest').textContent === 'Waiting for results'");
                using var reader = new StreamReader(request.GetStream());
                while (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)) is { Length: > 0 }) { }
                await request.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 8\r\nConnection: close\r\n\r\nnot-data"u8.ToArray());
            }
            await Until("window.receivedMetric === true");
            await Until("!document.querySelector('#updateAllBtn').disabled");
            if (controller.IsConnected) throw new Exception("Automatic refresh connected from offline");
            await browser.ExecuteScriptAsync("document.querySelector('#autoBest').click()");
            await Until("document.querySelector('#autoBest').getAttribute('aria-checked') === 'false'");
            if (controller.NextAutoTestUnixMs != 0) throw new Exception("Auto test timer still enabled");
            await browser.ExecuteScriptAsync("document.querySelector('[data-mode=advanced]').click()");
            Console.WriteLine("Auto test, ten minute schedule, offline and disabled state OK");
            await Until("document.querySelector('#jobReportText')?.textContent.includes('1 skipped') && !!document.querySelector('[data-action=report-details]')");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=report-details]').click()");
            await Until("document.querySelector('.test-report')?.textContent.includes('No working servers yet') && document.querySelector('.test-report')?.textContent.includes('Requires sing-box') && document.querySelector('.test-row')?.textContent.includes('Local smoke')");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=report-details]').click()");
            await Until("document.querySelector('#jobReportText')?.textContent.includes('Sub sync failed')");
            await Until("document.querySelector('.log-error .log-detail')?.textContent.includes('No usable profiles')");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=view-error]').click()");
            await Until("document.querySelector('.log-tab.t3.active') !== null && document.querySelectorAll('#logFeed details').length === 2 && document.querySelector('#logFeed').textContent.includes('Reconnect and retry')");
            await Until("!document.querySelector('#logFeed').textContent.includes('private-subscription') && !document.querySelector('.log-error [data-action=ovr-rule]')");
            window.PushToast("Test failure <script> https://localhost/private-subscription " + new string('a', 100), "error");
            await Until("document.querySelector('.log-error .log-detail')?.textContent.includes('<script>') && !document.querySelector('.log-error script')");
            await Until("document.querySelector('.log-error .log-detail').scrollWidth <= document.querySelector('.log-error .log-detail').clientWidth");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=toggle-full-log]').click()");
            await Until("document.querySelector('.log-tab.t3.active') !== null && !document.querySelector('.full-line:not(.bad)')");
            await Until("document.querySelector('.full-line.bad')?.textContent.includes('<script>') && !document.querySelector('.full-line script') && !document.querySelector('#logFeed').textContent.includes('private-subscription')");
            await browser.ExecuteScriptAsync("document.querySelector('.log-tab.t3').click(); document.querySelector('[data-action=clear-traffic]').click()");
            await Until("document.querySelector('#logFeed')?.textContent.includes('No errors recorded')");
            // Force Xray itself to reject one outbound while a valid local peer remains in the same batch.
            upstream.Stop();
            const string badFile = "bad-test.json";
            await File.WriteAllTextAsync(Path.Combine(root, "guiConfigs", badFile),
                """{"outbounds":[{"protocol":"not-a-real-protocol","tag":"proxy","settings":{}}]}""");
            var bad = new ProfileItem { IndexId = "bad-test", ConfigType = EConfigType.Custom, CoreType = ECoreType.Xray, Address = badFile };
            var plain = new ProfileItem { IndexId = "plain", ConfigType = EConfigType.VLESS, CoreType = ECoreType.Xray,
                Address = "192.0.2.1", Port = 443, Network = "raw", Password = "00000000-0000-0000-0000-000000000001" };
            const string decodeFile = "bad-decode.json";
            await File.WriteAllTextAsync(Path.Combine(root, "guiConfigs", decodeFile),
                """{"outbounds":[{"protocol":"socks","tag":"proxy","settings":{},"streamSettings":{"tlsSettings":{"alpn":45},"security":"tls"}}]}""");
            var decode = new ProfileItem { IndexId = "bad-decode", ConfigType = EConfigType.Custom, CoreType = ECoreType.Xray, Address = decodeFile };
            ProfileExManager.Instance.SetTestSpeed("bad-test", 42m);
            var metrics = new System.Collections.Concurrent.ConcurrentBag<string>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await XvpnTestAndScoreService.RunBatchLatencyAsync([bad, plain, other, decode], config,
                (id, _, _) => metrics.Add(id), null, timeout.Token);
            var tested = (await ProfileExManager.Instance.GetProfileExs()).ToDictionary(x => x.IndexId);
            if (metrics.Count != 4 || metrics.Distinct().Count() != 4 || tested[decode.IndexId].Message != "xvpn:unsupported" || tested[bad.IndexId].Speed != 0 ||
                tested[bad.IndexId].Message != "xvpn:unsupported" || tested[plain.IndexId].Message != "xvpn:plain-vless" ||
                tested[other.IndexId].Message != "" || tested[other.IndexId].Delay != -1)
                throw new Exception("Mixed batch did not isolate the incompatible profiles");
            Console.WriteLine("Real Xray rejection, skip reasons, healthy batch continuation and details UI OK");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=open-settings]').click()");
            await Until("document.querySelectorAll('[data-tab]').length === 7");
            await browser.ExecuteScriptAsync("document.querySelector('[data-tab=about]').click()");
            await Until("document.querySelector('.about-card')?.textContent.includes('Mohammad Kani') && document.querySelector('.about-project')?.href === 'https://github.com/xenOIvan/XVPN' && document.querySelector('#aboutVersion')?.textContent === document.querySelector('#appVersion')?.textContent");
            Console.WriteLine("About, author, GitHub destination and app version OK");
            await browser.ExecuteScriptAsync("""
                document.querySelector('[data-tab=testing]').click();
                const interval = document.querySelector('#interval');
                interval.value = '15';
                interval.dispatchEvent(new Event('change', {bubbles:true}));
                """);
            await Until("document.querySelector('#interval')?.value === '15'");
            for (var i = 0; i < 80 && controller.TestOptions.Interval != 15; i++) await Task.Delay(50);
            if (controller.TestOptions.Interval != 15 || !File.Exists(Path.Combine(root,"guiConfigs","xvpn-settings.json")))
                throw new Exception("Test or display preferences did not reach the native app");
            await browser.ExecuteScriptAsync("document.querySelector('[data-tab=backup]').click()");
            await Until("!!document.querySelector('[data-action=save-config]') && !!document.querySelector('[data-action=load-config]')");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=close-settings]').click()");
            await browser.ExecuteScriptAsync("document.querySelector('.add-links').click()");
            await Until("document.querySelector('#pasteDialog').open");
            await browser.ExecuteScriptAsync("""
                document.querySelector('[data-action=cancel-paste]').click();
                const links = new DataTransfer();
                links.setData('text/plain','vless://550e8400-e29b-41d4-a716-446655440000@127.0.0.1:29999?security=tls#PastedSmoke');
                document.body.dispatchEvent(new ClipboardEvent('paste',{clipboardData:links,bubbles:true,cancelable:true}));
                """);
            await Until("Array.from(document.querySelectorAll('.srv-name')).some(el=>el.textContent.includes('PastedSmoke'))");
            await Until("document.querySelector('.selected-srv .srv-name')?.textContent.includes('PastedSmoke')");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=open-settings]').click(); document.querySelector('[data-tab=general]').click(); document.querySelector('[data-action=reset-window]').click()");
            await Until("document.querySelector('#activity').offsetWidth > 0 && document.querySelector('#app').scrollWidth <= innerWidth");
            if (Math.Abs(window.Width - Math.Min(908, SystemParameters.WorkArea.Width)) > 1 ||
                Math.Abs(window.Height - Math.Min(760, SystemParameters.WorkArea.Height)) > 1)
                throw new Exception("Default layout was not restored");
            Console.WriteLine("Settings, native preferences, Add dialog, paste selection and default layout OK");
            await browser.ExecuteScriptAsync("document.querySelector('[data-action=quit]').click()");
            await Task.Delay(150);
            if (!quitRequested) throw new Exception("Close did not request clean shutdown");
            Console.WriteLine("Local subscription, metric, errors, wrapping, clear and quit OK");
        }
        finally
        {
            window?.PrepareForExit();
            var result = await controller.ShutdownAsync();
            await SQLiteHelper.Instance.DisposeDbConnectionAsync();
            NLog.LogManager.Shutdown();
            if (!result.FullyQuiesced) throw new Exception("Incomplete shutdown");
        }
    }

    private static async Task CheckLocalTrafficAsync(TcpListener upstream, int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var local = client.GetStream();
        await local.WriteAsync(new byte[] { 5, 1, 0 });
        await Expect(local, 5, 0);
        // A SOCKS stub acknowledges the request locally. No connection to the target is made.
        byte[] request = [5, 1, 0, 1, 127, 0, 0, 1, 0, 80];
        await local.WriteAsync(request);
        using var peer = await upstream.AcceptTcpClientAsync();
        var remote = peer.GetStream();
        await Expect(remote, 5, 1, 0);
        await remote.WriteAsync(new byte[] { 5, 0 });
        await Expect(remote, request);
        await remote.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 80 });
        var response = new byte[10];
        await local.ReadExactlyAsync(response);
        if (response[1] != 0) throw new Exception("SOCKS connect failed");
        await local.WriteAsync(new byte[] { 17, 35 });
        await Expect(remote, 17, 35);
        await remote.WriteAsync(new byte[] { 71, 52 });
        await Expect(local, 71, 52);
    }

    private static async Task Expect(Stream stream, params byte[] expected)
    {
        var data = new byte[expected.Length];
        await stream.ReadExactlyAsync(data);
        if (!data.SequenceEqual(expected)) throw new Exception("Loopback payload mismatch");
    }

    private sealed class NoSystemProxy : ISysProxyDriver
    {
        public bool TryGetCurrentState(out EffectiveSysProxyState state) => throw new InvalidOperationException();
        public Task<SysProxyApplyResult> ApplyAsync(Config config, CancellationToken ct) => throw new InvalidOperationException();
        public Task<SysProxyReleaseResult> ReleaseOwnedAsync(Config config, AppliedProxyStamp stamp, CancellationToken ct) => throw new InvalidOperationException();
    }
}

