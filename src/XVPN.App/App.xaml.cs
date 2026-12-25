using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using ServiceLib.Helper;
using ServiceLib.Security;
using XVPN.Core;
using Forms = System.Windows.Forms;

namespace XVPN.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private ManualResetEvent? _exitWaitEvent;
    private Task? _activationListenerTask;

    private XvpnController? _controller;
    private MainWindow? _mainWindow;
    private TrayIconManager? _tray;
    private int _exitStarted;
    private XvpnResumeState? _resumeState;

    protected override async void OnStartup(StartupEventArgs e)
    {
        var launch = Stopwatch.StartNew();
        base.OnStartup(e);

        var verifyBootstrap = false;
        var autoConnect = false;
        int? elevatedFromPid = null;
        string? handoffId = null;

        for (var i = 0; i < e.Args.Length; i++)
        {
            var arg = e.Args[i];
            if (string.Equals(arg, "--verify-bootstrap", StringComparison.OrdinalIgnoreCase))
            {
                verifyBootstrap = true;
            }
            else if (string.Equals(arg, "--autoconnect", StringComparison.OrdinalIgnoreCase))
            {
                autoConnect = true;
            }
            else if (string.Equals(arg, "--elevated-relaunch", StringComparison.OrdinalIgnoreCase)
                && i + 1 < e.Args.Length
                && int.TryParse(e.Args[i + 1], out var oldPid)
                && oldPid > 0)
            {
                elevatedFromPid = oldPid;
                i++;
            }
            else if (string.Equals(arg, "--handoff-id", StringComparison.OrdinalIgnoreCase)
                && i + 1 < e.Args.Length)
            {
                handoffId = e.Args[i + 1];
                i++;
            }
        }

        if (verifyBootstrap)
        {
            var exitCode = await RunVerifyBootstrapAsync();
            Shutdown(exitCode);
            return;
        }

        var sid = GetCurrentUserSid();
        var mutexName = $@"Local\XVPN_SingleInstance_{sid}";
        var eventName = $@"Local\XVPN_Activate_{sid}";

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);

        if (elevatedFromPid.HasValue)
        {
            var acquired = await AcquireMutexForElevatedChildAsync(sid, mutexName, elevatedFromPid.Value, handoffId);
            if (!acquired)
            {
                DisposeSingleInstanceHandles();
                Shutdown(1);
                return;
            }
        }
        else if (!TryAcquireSingleInstanceMutexOnce(mutexName))
        {
            try
            {
                _activateEvent.Set();
            }
            catch { }
            DisposeSingleInstanceHandles();
            Shutdown(0);
            return;
        }

        RegisterGlobalExceptionHandlers();
        SessionEnding += OnSessionEnding;

        _exitWaitEvent = new ManualResetEvent(false);
        StartActivationListener();

        try
        {
            var runtimeDir = XvpnBootstrapService.ResolveRuntimeDirectory();
            _resumeState = new XvpnResumeState(runtimeDir, sid);
            var resume = _resumeState.Consume();
            var recovered = XvpnBackup.RecoverInterruptedRestore(runtimeDir);
            var restored = false;
            try
            {
                restored = XVPN.App.MainWindow.ApplyPendingRestore(runtimeDir);
            }
            catch
            {
                XvpnBackup.RecoverInterruptedRestore(runtimeDir);
                recovered = true;
            }
            if (restored || recovered) autoConnect = false;
            _controller = new XvpnController();
            // SQLite startup and WebView2 creation are independent. RPC stays gated until both are ready.
            var controller = _controller;
            var loading = Task.Run(async () =>
            {
                await controller.InitializeAsync(autoConnect: false, runtimeDir: runtimeDir);
                return await controller.GetSnapshotAsync();
            });
            _mainWindow = new MainWindow(controller, runtimeDir, RestartAsAdminAsync, ExitApplicationAsync);
            var initialSnapshot = await _mainWindow.ShowWhileLoadingAsync(loading, launch, restoring: restored);
            if (Volatile.Read(ref _exitStarted) != 0) return;

            _tray = new TrayIconManager(
                onToggleWindow: () => Dispatcher.Invoke(() => _mainWindow?.ToggleVisibility()),
                onOpenWindow: () => Dispatcher.Invoke(() => _mainWindow?.ShowAndActivate()),
                onTogglePowerAsync: disconnect => RunTrayActionAsync(
                    disconnect ? "Disconnect" : "Connect",
                    async () =>
                    {
                        if (_controller == null)
                        {
                            return;
                        }
                        if (disconnect)
                        {
                            _controller.CancelPendingConnect();
                            await _controller.DisconnectAsync();
                        }
                        else
                        {
                            await _controller.ConnectAsync();
                        }
                    }),
                onToggleTunAsync: enable => RunTrayActionAsync(
                    "Tunnel Entire System",
                    async () =>
                    {
                        if (_controller == null)
                        {
                            return;
                        }
                        if (enable && !XvpnController.IsRunningAsAdmin())
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                _mainWindow?.ShowAndActivate();
                                _mainWindow?.PushToast("Restart as administrator to tunnel the entire system.", "warn");
                            });
                            return;
                        }
                        await _controller.SetTunModeAsync(enable);
                    }),
                onToggleSysProxyAsync: enable => RunTrayActionAsync(
                    "System Proxy",
                    async () =>
                    {
                        if (_controller != null)
                        {
                            await _controller.SetSysProxyAsync(enable);
                        }
                    }),
                onQuitAsync: () => RunTrayActionAsync("Quit XVPN", ExitApplicationAsync),
                onActionError: (actionName, ex) =>
                {
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        _mainWindow?.PushToast($"{actionName} failed: {ex.Message}", "error");
                    });
                });

            _controller.SnapshotChanged += OnSnapshotForTray;
            OnSnapshotForTray(initialSnapshot);
            if (restored)
            {
                XvpnBackup.CommitRestore(runtimeDir);
                System.Windows.MessageBox.Show(_mainWindow, "Configuration restored. XVPN is disconnected.",
                    "XVPN", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else if (recovered)
            {
                System.Windows.MessageBox.Show(_mainWindow, "Restore did not complete. XVPN kept the previous configuration.",
                    "XVPN", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            var target = XvpnResumeState.Target(initialSnapshot, resume, restored || recovered);
            if (target != null || (autoConnect && !initialSnapshot.LegacyDetected))
            {
                try
                {
                    if (target != null) await controller.ConnectToServerAsync(target);
                    else await controller.ConnectAsync();
                }
                catch (Exception ex)
                {
                    _mainWindow?.PushToast($"Auto-connect failed: {XvpnDiagnosticsFormatter.RedactError(ex.Message)}", "error");
                }
            }
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _exitStarted) != 0) return;
            System.Windows.MessageBox.Show(
                $"XVPN failed to start:\n{XvpnDiagnosticsFormatter.RedactError(ex.Message)}",
                "XVPN",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            await ExitApplicationAsync();
        }
    }

    private async Task<bool> AcquireMutexForElevatedChildAsync(
        string sid,
        string mutexName,
        int oldPid,
        string? handoffId)
    {
        if (ElevationHandoffCoordinator.IsValidHandoffId(handoffId))
        {
            var (aliveName, ackName, abortName) = ElevationHandoffCoordinator.GetEventNames(sid, handoffId!);
            using var aliveEvent = new EventWaitHandle(false, EventResetMode.ManualReset, aliveName);
            using var ackEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ackName);
            using var abortEvent = new EventWaitHandle(false, EventResetMode.ManualReset, abortName);

            try { aliveEvent.Set(); } catch { }

            var outcome = await ElevationHandoffCoordinator.TryAcquireWithAbortAsync(
                tryAcquireOnce: () => Dispatcher.Invoke(() => TryAcquireSingleInstanceMutexOnce(mutexName)),
                isAbortSignaled: () => abortEvent.WaitOne(0),
                timeout: TimeSpan.FromSeconds(20),
                pollMs: 100);

            if (outcome == ChildTakeoverOutcome.Acquired)
            {
                try { ackEvent.Set(); } catch { }
                return true;
            }

            try { _activateEvent?.Set(); } catch { }
            var msg = outcome == ChildTakeoverOutcome.ParentAborted
                ? "Elevated restart was aborted because the previous XVPN instance could not finish cleanup."
                : "Elevated restart timed out waiting for the previous XVPN instance to exit.";
            System.Windows.MessageBox.Show(msg, "XVPN", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        await WaitForProcessExitAsync(oldPid, TimeSpan.FromSeconds(20));
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (Dispatcher.Invoke(() => TryAcquireSingleInstanceMutexOnce(mutexName)))
            {
                return true;
            }
            await Task.Delay(100);
        }

        try { _activateEvent?.Set(); } catch { }
        System.Windows.MessageBox.Show(
            "Elevated restart timed out waiting for the previous XVPN instance to exit.",
            "XVPN",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        return false;
    }

    private async Task RunTrayActionAsync(string actionName, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _mainWindow?.PushToast($"{actionName} failed: {ex.Message}", "error");
                _tray?.ShowNotification("XVPN", $"{actionName} failed: {ex.Message}", Forms.ToolTipIcon.Error);
            });
        }
        finally
        {
            if (_controller != null && Volatile.Read(ref _exitStarted) == 0)
            {
                try
                {
                    var snapshot = await _controller.GetSnapshotAsync();
                    OnSnapshotForTray(snapshot);
                }
                catch { }
            }
        }
    }

    private void OnSnapshotForTray(XvpnSnapshot snapshot)
    {
        if (Volatile.Read(ref _exitStarted) != 0)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_tray == null || Volatile.Read(ref _exitStarted) != 0)
            {
                return;
            }

            var activeName = snapshot.Servers
                .FirstOrDefault(s => string.Equals(s.IndexId, snapshot.ActiveIndexId, StringComparison.Ordinal))
                ?.Remarks;

            _tray.UpdateState(
                snapshot.Connected,
                snapshot.Connecting,
                snapshot.CleanupPending,
                snapshot.TunEnabled,
                snapshot.SysProxyEnabled,
                activeName);
        });
    }

    private void StartActivationListener()
    {
        var activate = _activateEvent;
        var exit = _exitWaitEvent;
        if (activate == null || exit == null)
        {
            return;
        }

        _activationListenerTask = Task.Run(() =>
        {
            WaitHandle[] handles = [activate, exit];
            while (Volatile.Read(ref _exitStarted) == 0)
            {
                int signaled;
                try
                {
                    signaled = WaitHandle.WaitAny(handles);
                }
                catch
                {
                    break;
                }

                if (signaled == 1)
                {
                    break;
                }

                _ = Dispatcher.InvokeAsync(() => _mainWindow?.ShowAndActivate());
            }
        });
    }

    private bool TryAcquireSingleInstanceMutexOnce(string mutexName)
    {
        _singleInstanceMutex ??= new Mutex(false, mutexName);
        try
        {
            if (_singleInstanceMutex.WaitOne(TimeSpan.Zero, false))
            {
                _ownsMutex = true;
                return true;
            }
        }
        catch (AbandonedMutexException)
        {
            _ownsMutex = true;
            return true;
        }

        return false;
    }

    private async Task RestartAsAdminAsync()
    {
        if (Volatile.Read(ref _exitStarted) != 0)
        {
            return;
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            _mainWindow?.PushToast("Elevation failed: executable path unavailable.", "error");
            return;
        }

        var sid = GetCurrentUserSid();
        var handoffId = Guid.NewGuid().ToString("N");
        var (aliveName, ackName, abortName) = ElevationHandoffCoordinator.GetEventNames(sid, handoffId);

        using var aliveEvent = new EventWaitHandle(false, EventResetMode.ManualReset, aliveName);
        using var ackEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ackName);
        using var abortEvent = new EventWaitHandle(false, EventResetMode.ManualReset, abortName);

        Process? started = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--elevated-relaunch {Environment.ProcessId} --handoff-id {handoffId}",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
            };

            started = Process.Start(psi);
            if (started == null)
            {
                _mainWindow?.PushToast("Elevation failed: process did not start.", "error");
                return;
            }

            var childAlive = await ElevationHandoffCoordinator.WaitForChildAliveAsync(
                isAliveSignaled: () => aliveEvent.WaitOne(0),
                hasChildExited: () => HasProcessExitedSafe(started),
                timeout: TimeSpan.FromSeconds(8),
                pollMs: 50);

            if (!childAlive)
            {
                _mainWindow?.PushToast("Elevation failed: elevated instance did not start.", "error");
                return;
            }

            if (Interlocked.Exchange(ref _exitStarted, 1) != 0)
            {
                return;
            }

            var result = await PerformShutdownCoreAsync(
                lockTimeout: TimeSpan.FromSeconds(4),
                drainTimeout: TimeSpan.FromSeconds(1.5),
                outerTimeout: TimeSpan.FromSeconds(7));

            if (!result.FullyQuiesced)
            {
                try { abortEvent.Set(); } catch { }
                System.Windows.MessageBox.Show(
                    "XVPN could not finish cleanup before exiting for elevated restart. Verify your system proxy settings before reopening XVPN.",
                    "XVPN",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                await Dispatcher.InvokeAsync(() =>
                {
                    DisposeNonMutexHandles();
                    Shutdown(1);
                });
                return;
            }

            await Dispatcher.InvokeAsync(DisposeSingleInstanceHandles);

            var acked = await ElevationHandoffCoordinator.WaitForChildAckAsync(
                isAckSignaled: () => ackEvent.WaitOne(0),
                hasChildExited: () => HasProcessExitedSafe(started),
                timeout: TimeSpan.FromSeconds(6),
                pollMs: 50);

            if (!acked)
            {
                System.Windows.MessageBox.Show(
                    "Elevated XVPN did not confirm startup. Please reopen XVPN manually.",
                    "XVPN",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                await Dispatcher.InvokeAsync(() => Shutdown(1));
                return;
            }

            await Dispatcher.InvokeAsync(() => Shutdown(0));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            _mainWindow?.PushToast("Elevation cancelled.", "warn");
        }
        catch (Exception ex)
        {
            _mainWindow?.PushToast($"Elevation failed: {ex.Message}", "error");
        }
        finally
        {
            started?.Dispose();
        }
    }

    private async Task<XvpnShutdownResult> PerformShutdownCoreAsync(
        TimeSpan lockTimeout,
        TimeSpan drainTimeout,
        TimeSpan outerTimeout)
    {
        try { _exitWaitEvent?.Set(); } catch { }

        if (_controller != null)
        {
            _controller.SnapshotChanged -= OnSnapshotForTray;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            _mainWindow?.PrepareForExit();
            _tray?.Dispose();
            _tray = null;
        });

        var result = new XvpnShutdownResult(ProxyClean: true, CoreStopped: true, LockAcquired: true);
        if (_controller != null)
        {
            try
            {
                result = await Task.Run(() => _controller.ShutdownAsync(lockTimeout, drainTimeout)).WaitAsync(outerTimeout);
            }
            catch
            {
                var emergencyOk = false;
                try
                {
                    emergencyOk = await Task.Run(() => _controller.EmergencyCleanupAsync()).WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch { }
                result = new XvpnShutdownResult(emergencyOk, emergencyOk, LockAcquired: false);
            }

            if (!result.MandatoryClean)
            {
                try
                {
                    var emergencyOk = await Task.Run(() => _controller.EmergencyCleanupAsync()).WaitAsync(TimeSpan.FromSeconds(2));
                    if (emergencyOk)
                    {
                        result = result with { ProxyClean = true, CoreStopped = true };
                    }
                }
                catch { }
            }
        }

        if (_activationListenerTask != null)
        {
            try
            {
                await _activationListenerTask.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch { }
        }

        return result;
    }

    private async Task ExitApplicationAsync()
    {
        if (Interlocked.Exchange(ref _exitStarted, 1) != 0)
        {
            return;
        }

        var wasConnected = _controller?.CanResumeOnQuit == true;
        var result = await PerformShutdownCoreAsync(
            lockTimeout: TimeSpan.FromSeconds(4),
            drainTimeout: TimeSpan.FromSeconds(1.5),
            outerTimeout: TimeSpan.FromSeconds(7));

        _resumeState?.RecordExit(wasConnected, result.FullyQuiesced);
        if (!result.FullyQuiesced)
        {
            System.Windows.MessageBox.Show(
                "XVPN exited with incomplete cleanup. Verify your Windows System Proxy settings before continuing.",
                "XVPN",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        await Dispatcher.InvokeAsync(() =>
        {
            if (result.FullyQuiesced)
            {
                DisposeSingleInstanceHandles();
                Shutdown(0);
            }
            else
            {
                DisposeNonMutexHandles();
                Shutdown(1);
            }
        });
    }

    private void DisposeSingleInstanceHandles()
    {
        if (_singleInstanceMutex != null)
        {
            if (_ownsMutex)
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }

        DisposeNonMutexHandles();
    }

    private void DisposeNonMutexHandles()
    {
        try { _activateEvent?.Dispose(); } catch { }
        _activateEvent = null;

        try { _exitWaitEvent?.Dispose(); } catch { }
        _exitWaitEvent = null;
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        if (Interlocked.Exchange(ref _exitStarted, 1) != 0)
        {
            return;
        }

        try { _exitWaitEvent?.Set(); } catch { }

        var controller = _controller;
        if (controller != null)
        {
            controller.SnapshotChanged -= OnSnapshotForTray;
        }

        try { _mainWindow?.PrepareForExit(); } catch { }
        try
        {
            _tray?.Dispose();
            _tray = null;
        }
        catch { }

        var wasConnected = controller?.CanResumeOnQuit == true;
        var fullyQuiesced = true;
        if (controller != null)
        {
            try
            {
                var task = Task.Run(() => controller.ShutdownAsync(
                    lockTimeout: TimeSpan.FromSeconds(2),
                    backgroundDrainTimeout: TimeSpan.FromMilliseconds(250)));
                if (task.Wait(TimeSpan.FromMilliseconds(3500)))
                {
                    var res = task.GetAwaiter().GetResult();
                    fullyQuiesced = res.FullyQuiesced;
                    if (!res.MandatoryClean)
                    {
                        _ = Task.Run(() => controller.EmergencyCleanupAsync()).Wait(TimeSpan.FromSeconds(1));
                    }
                }
                else
                {
                    fullyQuiesced = false;
                    _ = Task.Run(() => controller.EmergencyCleanupAsync()).Wait(TimeSpan.FromSeconds(1));
                }
            }
            catch
            {
                fullyQuiesced = false;
            }
        }

        _resumeState?.RecordExit(wasConnected, fullyQuiesced);
        if (fullyQuiesced)
        {
            DisposeSingleInstanceHandles();
        }
        else
        {
            DisposeNonMutexHandles();
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        _mainWindow?.PushToast($"Unexpected UI error: {e.Exception.Message}", "error");
    }

    private static void OnCurrentDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            Debug.WriteLine($"XVPN fatal unhandled exception: {ex.Message}");
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        Debug.WriteLine($"XVPN unobserved task exception: {e.Exception.Message}");
    }

    private static bool HasProcessExitedSafe(Process proc)
    {
        try
        {
            return proc.HasExited;
        }
        catch
        {
            return true;
        }
    }

    private static string GetCurrentUserSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? Environment.UserName;
        }
        catch
        {
            return Environment.UserName;
        }
    }

    private static async Task WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(timeout);
            await proc.WaitForExitAsync(cts.Token);
        }
        catch { }
    }

    private static async Task<int> RunVerifyBootstrapAsync()
    {
        var sid = GetCurrentUserSid();
        var mutexName = $@"Local\XVPN_SingleInstance_{sid}";
        using var verifyMutex = new Mutex(false, mutexName);
        var ownsVerifyMutex = false;

        try
        {
            try
            {
                ownsVerifyMutex = verifyMutex.WaitOne(TimeSpan.Zero, false);
            }
            catch (AbandonedMutexException)
            {
                ownsVerifyMutex = true;
            }

            if (!ownsVerifyMutex)
            {
                await Console.Error.WriteLineAsync("VERIFY_BOOTSTRAP=FAIL:LiveInstanceRunning");
                await Console.Error.FlushAsync();
                return 2;
            }

            var peekDir = XvpnBootstrapService.PeekRuntimeDirectoryPath();
            var hasRuntimeConfigs = Directory.Exists(Path.Combine(peekDir, "guiConfigs"));
            var sourceMode = hasRuntimeConfigs ? "RuntimeConfig" : "Empty";

            var tempVerifyDir = Path.Combine(Path.GetTempPath(), $"xvpn-verify-{Guid.NewGuid():N}");
            try
            {
                XvpnBootstrapService.SeedConfigOnlyWorkspace(tempVerifyDir, peekDir);

                var controller = new XvpnController();
                await controller.InitializeAsync(autoConnect: false, runtimeDir: tempVerifyDir, legacySourceDir: tempVerifyDir);
                var snapshot = await controller.GetSnapshotAsync();
                _ = await controller.ShutdownAsync();
                await SQLiteHelper.Instance.DisposeDbConnectionAsync();

                var noTlsCount = snapshot.Servers.Count(s => !s.Encrypted);
                var activeRoutingRules = snapshot.RoutingProfiles.FirstOrDefault(r => r.IsActive)?.RuleCount ?? 0;

                var configPath = Path.Combine(tempVerifyDir, "guiConfigs", "guiNConfig.json");
                var deniedDnsCount = 0;
                var directDnsStatus = "MISSING";
                var remoteDnsStatus = "MISSING";
                var bootstrapDnsStatus = "MISSING";
                if (File.Exists(configPath))
                {
                    var json = await File.ReadAllTextAsync(configPath);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("SimpleDNSItem", out var simpleDns)
                        && simpleDns.ValueKind == JsonValueKind.Object)
                    {
                        directDnsStatus = XvpnDiagnosticsFormatter.ClassifyDnsField(simpleDns, "DirectDNS", ref deniedDnsCount);
                        remoteDnsStatus = XvpnDiagnosticsFormatter.ClassifyDnsField(simpleDns, "RemoteDNS", ref deniedDnsCount);
                        bootstrapDnsStatus = XvpnDiagnosticsFormatter.ClassifyDnsField(simpleDns, "BootstrapDNS", ref deniedDnsCount);
                    }
                }

                await Console.Out.WriteLineAsync("VERIFY_BOOTSTRAP=OK");
                await Console.Out.WriteLineAsync("IsolatedVerify=True");
                await Console.Out.WriteLineAsync($"SourceMode={sourceMode}");
                await Console.Out.WriteLineAsync($"SubscriptionsCount={snapshot.Subscriptions.Count}");
                await Console.Out.WriteLineAsync($"ServersCount={snapshot.Servers.Count}");
                await Console.Out.WriteLineAsync($"NoTlsCount={noTlsCount}");
                await Console.Out.WriteLineAsync($"RoutingProfilesCount={snapshot.RoutingProfiles.Count}");
                await Console.Out.WriteLineAsync($"ActiveRoutingRuleCount={activeRoutingRules}");
                await Console.Out.WriteLineAsync($"LegacyDetected={snapshot.LegacyDetected}");
                await Console.Out.WriteLineAsync($"IsAdmin={snapshot.IsAdmin}");
                await Console.Out.WriteLineAsync($"LocalPort={snapshot.LocalPort}");
                await Console.Out.WriteLineAsync($"Connected={snapshot.Connected}");
                await Console.Out.WriteLineAsync($"BlockedEgressCount={EgressGuard.BlockedCount}");
                await Console.Out.WriteLineAsync($"DirectDNS={directDnsStatus}");
                await Console.Out.WriteLineAsync($"RemoteDNS={remoteDnsStatus}");
                await Console.Out.WriteLineAsync($"BootstrapDNS={bootstrapDnsStatus}");
                await Console.Out.WriteLineAsync($"DeniedDnsCount={deniedDnsCount}");
                await Console.Out.FlushAsync();
                return 0;
            }
            finally
            {
                try
                {
                    await SQLiteHelper.Instance.DisposeDbConnectionAsync();
                }
                catch { }

                TryDeleteDirectoryWithRetry(tempVerifyDir);
            }
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"VERIFY_BOOTSTRAP=FAIL:{XvpnDiagnosticsFormatter.FormatSafeDiagnosticError(ex)}");
            await Console.Error.FlushAsync();
            return 1;
        }
        finally
        {
            if (ownsVerifyMutex)
            {
                try { verifyMutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static void TryDeleteDirectoryWithRetry(string path)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                return;
            }
            catch
            {
                if (attempt == 0)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }
}
