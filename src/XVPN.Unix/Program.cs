using System.Runtime.InteropServices;
using System.Text.Json;
using ServiceLib.Helper;
using ServiceLib.Security;
using XVPN.Core;

#if MAC_DESKTOP
using ProxyDriver = XVPN.Mac.MacProxyDriver;
#else
using ProxyDriver = XVPN.Linux.GnomeProxyDriver;
#endif

namespace XVPN.Unix;

internal sealed class Program(string directory)
{
#if MAC_DESKTOP
    private const string Platform = "macos";
    private const string SQLite = "/usr/lib/libsqlite3.dylib";
#else
    private const string Platform = "linux";
    private const string SQLite = "libsqlite3.so.0";
#endif
    private readonly XvpnController controller = new(new ProxyDriver());
    private readonly XvpnResumeState resume = new(directory, Platform);
    private readonly string preferences = Path.Combine(directory, "guiConfigs", Platform + "-display.json");
    private readonly TextWriter output = Console.Out;
    private readonly CancellationTokenSource stop = new();
    private static readonly JsonSerializerOptions Json = XvpnJson.CamelCaseCompact;

    public static async Task<int> Main(string[] args)
    {
#if MAC_DESKTOP
        if (!OperatingSystem.IsMacOS()) return 1;
#else
        if (!OperatingSystem.IsLinux()) return 1;
#endif
        try
        {
            if (args is ["--self-test"])
            {
                ProxyDriver.SelfTest();
                Console.WriteLine("Proxy checks passed.");
                return 0;
            }

            // Bind SQLitePCL to the operating system SQLite library.
            NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly,
                (name, _, _) => name == "e_sqlite3" ? NativeLibrary.Load(SQLite) : IntPtr.Zero);
#if MAC_DESKTOP
            var root = args is ["--smoke-home", var temp] ? temp :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
#else
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create);
#endif
            if (!Path.IsPathFullyQualified(root)) throw new IOException("Missing data home");
            var directory = Path.Combine(root, "xvpn");
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(directory, owner);
            File.SetUnixFileMode(directory, owner);
            using var instance = File.Open(Path.Combine(directory, "session.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            foreach (var file in new[] { "xray/xray", "geoip.dat", "geosite.dat" })
            {
                var bundle = Path.Combine(AppContext.BaseDirectory, "bin", file);
                var target = Path.Combine(directory, "bin", file);
                if (!File.Exists(bundle)) throw new FileNotFoundException("Missing packaged engine asset");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (new FileInfo(target).LinkTarget != null) File.Delete(target);
                File.CreateSymbolicLink(target, bundle);
            }
            var host = new Program(directory);
            // Reserve stdout for the desktop protocol, including during engine initialization.
            Console.SetOut(TextWriter.Null);
            await host.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"XVPN failed ({ex.GetType().Name}). Check the package, data directory and other running instances.");
            return 1;
        }
    }

    private void Send(object message)
    {
        try { output.WriteLine(JsonSerializer.Serialize(message, Json)); }
        catch (IOException) { stop.Cancel(); }
    }

    private async Task RunAsync()
    {
        void Signal(PosixSignalContext context) { context.Cancel = true; stop.Cancel(); }
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Signal);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Signal);
        using var input = new StreamReader(Console.OpenStandardInput());
        var explicitQuit = false;
        var ready = false;
        var tasks = new List<Task>();
        try
        {
            await controller.InitializeAsync(false, directory);
            var first = await controller.GetSnapshotAsync();
            if (OperatingSystem.IsMacOS() && first.TunEnabled) await controller.SetTunModeAsync(false);
            if (!ProxyDriver.IsSupported && first.SysProxyEnabled) await controller.SetSysProxyAsync(false);
            controller.SnapshotChanged += snapshot => Send(new { type = "snapshot", data = snapshot });
            controller.SpeedTick += (dlMBps, ulMBps, sessionSeconds) => Send(new
            {
                type = "speedTick", connected = controller.IsConnected, connecting = controller.IsConnecting,
                dlMBps, ulMBps, sessionSeconds, blockedEgressCount = EgressGuard.BlockedCount,
                proxyKiB = controller.ProxyKiB, directKiB = controller.DirectKiB
            });
            controller.JobProgress += (active, label, percent) =>
                Send(new { type = "jobProgress", active, label, percent, report = controller.LastReport });
            controller.ServerMetric += metric => Send(metric);
            controller.TrafficReceived += ev => Send(new { type = "traffic", @event = ev });
            controller.Toast += message => Send(new { type = "toast", message, level = XvpnRpcParser.InferToastLevel(message) });

            while (!stop.IsCancellationRequested && await input.ReadLineAsync().WaitAsync(stop.Token) is { } line)
            {
                if (!XvpnRpcParser.TryParseCommand(line, out var cmd)) continue;
                if (cmd.Cmd == "quit") { explicitQuit = true; break; }
                if (cmd.Cmd == "ready")
                {
                    SendPreferences();
                    Send(new { type = "windowState", maximized = false, maxLocalPort = XvpnController.MaxLocalPort,
                        version = typeof(Program).Assembly.GetName().Version?.ToString(3) });
                    var snapshot = await controller.GetSnapshotAsync();
                    Send(new { type = "snapshot", data = snapshot });
                    var target = !ready ? XvpnResumeState.Target(snapshot, resume.Consume(), false) : null;
                    ready = true;
                    if (target == null) continue;
                    cmd = new XvpnRpcCommand("selectServer", IdValue: target);
                }
                if (!ready) continue;
                tasks.RemoveAll(t => t.IsCompleted);
                tasks.Add(DispatchAsync(cmd));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            var reconnect = explicitQuit && controller.CanResumeOnQuit;
            controller.CancelPendingConnect();
            controller.CancelJob();
            var result = await controller.ShutdownAsync();
            resume.RecordExit(reconnect, result.FullyQuiesced);
            if (result.FullyQuiesced)
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
                await SQLiteHelper.Instance.DisposeDbConnectionAsync();
            }
            else throw new IOException("Incomplete shutdown");
        }
    }

    private void SendPreferences()
    {
        XvpnDisplayOptions? options = null;
        try
        {
            if (File.Exists(preferences))
                options = JsonSerializer.Deserialize<XvpnDisplayOptions>(File.ReadAllText(preferences), Json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        Send(new { type = "displayOptions", options = options is { IsValid: true } ? options : null });
    }

    private async Task DispatchAsync(XvpnRpcCommand cmd)
    {
        var source = cmd.Cmd is "importLinks" or "renameSource" or "removeSource" or "refreshSource";
        try
        {
            switch (cmd.Cmd)
            {
                case "setDisplayOptions":
                    File.WriteAllText(preferences + ".tmp", JsonSerializer.Serialize(cmd.Display, Json));
                    File.Move(preferences + ".tmp", preferences, true);
                    break;
                case "setTestOptions": await controller.SetTestOptionsAsync(cmd.Tests!); break;
                case "setLocalPort": await controller.SetLocalPortAsync(cmd.Port!.Value); break;
                case "importLinks": await controller.ImportLinksAsync(cmd.Text!); break;
                case "refreshSource": await controller.RefreshSourceAsync(cmd.IdValue!); break;
                case "removeSource": await controller.RemoveSourceAsync(cmd.IdValue!); break;
                case "renameSource": await controller.RenameSourceAsync(cmd.IdValue!, cmd.Text!); break;
                case "connect": await controller.ConnectAsync(); break;
                case "disconnect":
                    controller.CancelPendingConnect();
                    await controller.DisconnectAsync();
                    break;
                case "setAutoBest": await controller.SetAutoBestAsync(cmd.BoolValue!.Value); break;
                case "setTunMode" when OperatingSystem.IsLinux():
                    if (cmd.BoolValue == true && LinuxTunSetup.Error() is { } reason)
                    {
                        Send(new { type = "toast", level = "error", message = reason });
                        Send(new { type = "snapshot", data = await controller.GetSnapshotAsync() });
                        break;
                    }
                    await controller.SetTunModeAsync(cmd.BoolValue!.Value);
                    break;
                case "setSysProxy" when ProxyDriver.IsSupported:
                    await controller.SetSysProxyAsync(cmd.BoolValue!.Value); break;
                case "refreshCachedRanking": await controller.RefreshCachedRankingAsync(); break;
                case "runUpdateAndScore": await controller.RunUpdateTestAndScoreAsync(); break;
                case "cancelJob": controller.CancelJob(); break;
                case "selectServer": await controller.ConnectToServerAsync(cmd.IdValue!); break;
                case "deleteServer": await controller.DeleteServerAsync(cmd.IdValue!); break;
                case "undoDelete": await controller.UndoDeleteAsync(); break;
                case "retestServer": await controller.RetestServerAsync(cmd.IdValue!); break;
                case "toggleFavorite": await controller.ToggleFavoriteAsync(cmd.IdValue!); break;
                case "clearTraffic": controller.ClearTraffic(); break;
                case "addTrafficOverride": await controller.AddTrafficOverrideAsync(cmd.Host!, cmd.Target!); break;
                case "removeTrafficOverride": await controller.RemoveTrafficOverrideAsync(cmd.Host!); break;
                case "setRoutingProfile": await controller.SetRoutingProfileAsync(cmd.IdValue!); break;
                case "setHideNoTls": await controller.SetHideNoTlsAsync(cmd.BoolValue!.Value); break;
            }
        }
        catch (Exception)
        {
            Send(new { type = "toast", level = "error", message = source
                ? "Could not update sources. Check the link or retry when testing finishes."
                : "XVPN could not complete the request. Check the activity log." });
        }
        finally { if (source) Send(new { type = "sourcesReady" }); }
    }
}
