using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ServiceLib;
using ServiceLib.Common;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Entities;
using ServiceLib.Security;

namespace XVPN.Core;

public interface IXrayBatchTestRunner
{
    Task<IAsyncDisposable?> StartAsync(string jsonConfig, IReadOnlyList<int> expectedPorts, CancellationToken ct);
}

public static class XvpnTestAndScoreService
{
    public static IXrayBatchTestRunner? CustomRunner { get; set; }
    public static Func<bool>? ShouldSkipSpeedTests { get; set; }

    private const string LatencyProbeUrl = "https://www.google.com/generate_204";
    private const string PrimarySpeedUrl = "https://speed.cloudflare.com/__down?bytes=6000000";
    private const string FallbackSpeedUrl = "https://cachefly.cachefly.net/10mb.test";
    private const int TopSpeedCount = 12;
    private const int MaxSpeedBytes = 6_000_000;
    private static readonly TimeSpan LatencyTimeout = TimeSpan.FromMilliseconds(4500);
    private static readonly TimeSpan SpeedTimeout = TimeSpan.FromSeconds(4);

    public static async Task RunBatchLatencyAsync(
        IReadOnlyList<ProfileItem> profiles,
        Config config,
        Action<string, int?, double?>? onMetric,
        Action<string, int>? onProgress,
        CancellationToken ct,
        int batchSize = 12)
    {
        if (batchSize is < 1 or > 48) throw new ArgumentOutOfRangeException(nameof(batchSize));
        if (profiles.Count == 0)
        {
            return;
        }

        var runner = CustomRunner;
        var xrayExe = runner == null ? ResolveXrayExecutable() : string.Empty;

        var total = profiles.Count;
        var completed = 0;
        var firstOfRun = true;
        var resultLock = new Lock();
        void Record(ProfileItem profile, int delay, string? note)
        {
            lock (resultLock)
            {
                ProfileExManager.Instance.RecordMeasurement(profile.IndexId, delay, 0, note, firstOfRun);
                firstOfRun = false;
            }
            onMetric?.Invoke(profile.IndexId, delay, null);
        }

        for (var offset = 0; offset < total; offset += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = profiles.Skip(offset).Take(batchSize).ToList();
            var (session, acceptedTargets) = await StartBatchAsync(runner, xrayExe, chunk, config, (profile, reason) =>
            {
                Record(profile, 0, reason);
                var done = Interlocked.Increment(ref completed);
                onProgress?.Invoke($"Latency {done}/{total}", (int)Math.Round(done * 100.0 / total));
            }, ct).ConfigureAwait(false);
            if (session == null)
            {
                await ProfileExManager.Instance.SaveTo().ConfigureAwait(false);
                continue;
            }

            await using var ownedSession = session;
            try
            {
                using var sem = new SemaphoreSlim(16);
                var tasks = acceptedTargets.Select(async target =>
                {
                    await sem.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var delayMs = await ProbeLatencyAsync(target.Port, ct).ConfigureAwait(false);
                        // Record the new latency without carrying forward stale throughput.
                        Record(target.Profile, delayMs, target.Note);
                    }
                    finally
                    {
                        sem.Release();
                        var done = Interlocked.Increment(ref completed);
                        onProgress?.Invoke($"Latency {done}/{total}", (int)Math.Round(done * 100.0 / total));
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                await ProfileExManager.Instance.SaveTo().ConfigureAwait(false);
            }
        }
    }

    public static async Task RunTopSpeedTestsAsync(
        IReadOnlyList<ProfileItem> topWorking,
        Config config,
        Action<string, int?, double?>? onMetric,
        Action<string, int>? onProgress,
        CancellationToken ct)
    {
        var candidates = topWorking.Take(TopSpeedCount).ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var runner = CustomRunner;
        var xrayExe = runner == null ? ResolveXrayExecutable() : string.Empty;

        var exMap = (await ProfileExManager.Instance.GetProfileExs().ConfigureAwait(false))
            .GroupBy(x => x.IndexId)
            .ToDictionary(g => g.Key, g => g.First());

        var total = candidates.Count;
        var completed = 0;
        var (session, acceptedTargets) = await StartBatchAsync(runner, xrayExe, candidates, config, (profile, reason) =>
        {
            ProfileExManager.Instance.RecordMeasurement(profile.IndexId, 0, 0, reason);
            onMetric?.Invoke(profile.IndexId, 0, null);
            var done = Interlocked.Increment(ref completed);
            onProgress?.Invoke($"Speed {done}/{total}", (int)Math.Round(done * 100.0 / total));
        }, ct).ConfigureAwait(false);
        if (session == null) return;

        await using var ownedSession = session;
        using var sem = new SemaphoreSlim(4);
        var tasks = acceptedTargets.Select(async target =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var mbps = await MeasureDownloadSpeedAsync(target.Port, ct).ConfigureAwait(false);
                var speedVal = mbps is > 0 ? Math.Round(mbps.Value, 2) : 0.0;
                exMap.TryGetValue(target.Profile.IndexId, out var existingEx);
                int? delayMs = existingEx is { Delay: > 0 } ? existingEx.Delay : (existingEx is { Delay: < 0 } ? 0 : null);
                ProfileExManager.Instance.RecordMeasurement(target.Profile.IndexId, delayMs ?? 0, (decimal)speedVal, target.Note);
                onMetric?.Invoke(target.Profile.IndexId, delayMs, speedVal > 0 ? speedVal : null);
            }
            finally
            {
                sem.Release();
                var done = Interlocked.Increment(ref completed);
                onProgress?.Invoke($"Speed {done}/{total}", (int)Math.Round(done * 100.0 / total));
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static async Task<(int DelayMs, double? SpeedMBps, int Score)> RetestSingleAsync(
        ProfileItem profile,
        Config config,
        CancellationToken ct,
        Action<Exception>? onLaunchFailure = null, int speedWeight = 55)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(config);

        var runner = CustomRunner;
        var xrayExe = runner == null ? ResolveXrayExecutable() : string.Empty;

        IAsyncDisposable? session;
        int port;
        string? note = null;
        try
        {
            var result = await StartBatchAsync(runner, xrayExe, [profile], config, (_, reason) => note = reason, ct).ConfigureAwait(false);
            session = result.Session;
            port = result.Targets.FirstOrDefault()?.Port ?? 0;
            note ??= result.Targets.FirstOrDefault()?.Note;
        }
        catch (InvalidOperationException ex)
        {
            onLaunchFailure?.Invoke(ex);
            session = null;
            port = 0;
        }

        if (session == null)
        {
            ProfileExManager.Instance.RecordMeasurement(profile.IndexId, 0, 0, note);
            await ProfileExManager.Instance.SaveTo(throwOnFailure: true).ConfigureAwait(false);
            return (0, null, 0);
        }

        await using var ownedSession = session;
        var delayMs = await ProbeLatencyAsync(port, ct).ConfigureAwait(false);
        double? speedMBps = null;
        if (delayMs > 0 && ShouldSkipSpeedTests?.Invoke() != true)
        {
            var measured = await MeasureDownloadSpeedAsync(port, ct).ConfigureAwait(false);
            if (measured is > 0) speedMBps = Math.Round(measured.Value, 2);
        }
        ProfileExManager.Instance.RecordMeasurement(profile.IndexId, delayMs, (decimal)(speedMBps ?? 0), note);
        await ProfileExManager.Instance.SaveTo(throwOnFailure: true).ConfigureAwait(false);
        var score = ScoreCalculator.Compute(delayMs, speedMBps, speedWeight);
        return (delayMs, speedMBps, score);
    }

    private sealed record Target(ProfileItem Profile, List<JsonObject> Outbounds, int Port = 0)
    {
        public string Note => Outbounds.Any(CustomConfigOverlayService.HasLegacyTls) ? "xvpn:legacy-tls" : "";
    }

    internal static int? RejectedPort(string message)
    {
        var match = System.Text.RegularExpressions.Regex.Match(message,
            @"failed to build outbound config with tag p_(\d{1,5})(?:_d\d+)?(?=\s|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var port) ? port : null;
    }

    private sealed class ProcessTestSession(Process proc) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            try { StopAndKillProcess(proc); }
            finally { proc.Dispose(); }
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(IAsyncDisposable? Session, List<Target> Targets)> StartBatchAsync(
        IXrayBatchTestRunner? runner, string xrayExe, IReadOnlyList<ProfileItem> profiles, Config config,
        Action<ProfileItem, string> onSkipped, CancellationToken ct)
    {
        void Skip(ProfileItem profile, string reason) => onSkipped(profile, "xvpn:" + reason);

        var pending = new List<Target>(profiles.Count);
        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            var bundle = await CustomConfigOverlayService.ExtractOutboundBundleAsync(profile, config).ConfigureAwait(false);
            if (bundle.Count == 0)
            {
                Skip(profile, profile.CoreType == ServiceLib.Enums.ECoreType.sing_box ? "singbox" : "unsupported");
                continue;
            }
            pending.Add(new Target(profile, bundle));
        }

        var retried = false;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var ports = AllocateFreeLoopbackPorts(pending.Count);
            var targets = pending.Select((t, i) => t with { Port = ports[i] }).ToList();
            var (json, indices) = BuildMergedTestConfigWithAccepted(targets.Select(t => (t.Port, t.Outbounds)).ToList());
            var included = indices.ToHashSet();
            for (int i = 0; i < targets.Count; i++)
            {
                if (!included.Contains(i))
                    Skip(targets[i].Profile, targets[i].Outbounds.Any(CustomConfigOverlayService.IsPublicPlainVless)
                        ? "plain-vless" : "unsupported");
            }
            pending = indices.Select(i => targets[i]).ToList();
            if (pending.Count == 0) break;

            IAsyncDisposable? session;
            try
            {
                var expectedPorts = pending.Select(t => t.Port).ToList();
                session = runner != null
                    ? await runner.StartAsync(json, expectedPorts, ct).ConfigureAwait(false)
                    : new ProcessTestSession(await StartXrayStdinAsync(xrayExe, json, expectedPorts, ct).ConfigureAwait(false));
                if (session == null)
                    throw new InvalidOperationException("Xray test runner returned no active session.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // A tag identifies one outbound or one of its dependencies in this exact attempt.
                var port = RejectedPort(ex.Message);
                var rejected = pending.FindIndex(t => t.Port == port);
                if (rejected >= 0)
                {
                    Skip(pending[rejected].Profile, "unsupported");
                    pending.RemoveAt(rejected);
                    retried = false;
                    continue;
                }
                if (IsConfigRejection(ex))
                {
                    var invalid = await FindInvalidTargetsAsync(runner, xrayExe, pending, ct).ConfigureAwait(false);
                    if (invalid.Count > 0)
                    {
                        foreach (var target in invalid) Skip(target.Profile, "unsupported");
                        pending.RemoveAll(invalid.Contains);
                        retried = false;
                        continue;
                    }
                }
                if (retried) throw TestStartupFailure(pending.Count, ex);
                retried = true;
                await Task.Delay(80, ct).ConfigureAwait(false);
                continue;
            }

            return (session, pending);
        }
        return (null, []);
    }

    private static bool IsConfigRejection(Exception ex) => ex is InvalidOperationException &&
        (ex.Message.Contains("failed to load config files", StringComparison.OrdinalIgnoreCase)
         || ex.Message.Contains("config error", StringComparison.OrdinalIgnoreCase)
         || ex.Message.Contains("failed to build outbound", StringComparison.OrdinalIgnoreCase));

    // Decode errors may occur before Xray reads the tag. Validate halves offline and only
    // skip profiles that fail alone. A broken executable or common config must still surface.
    private static async Task<HashSet<Target>> FindInvalidTargetsAsync(IXrayBatchTestRunner? runner, string exe, List<Target> targets, CancellationToken ct)
    {
        var invalid = new HashSet<Target>();

        async Task<bool> IsValid(List<Target> group)
        {
            ct.ThrowIfCancellationRequested();
            var json = BuildMergedTestConfig(group.Select(t => (t.Port, t.Outbounds)).ToList());
            try
            {
                if (runner != null)
                {
                    var check = await runner.StartAsync(json, [], ct).ConfigureAwait(false);
                    if (check != null) await check.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    using var check = await StartXrayStdinAsync(exe, json, [], ct).ConfigureAwait(false);
                }
                return true;
            }
            catch (InvalidOperationException ex) when (IsConfigRejection(ex)) { return false; }
        }

        async Task Check(List<Target> group)
        {
            if (await IsValid(group).ConfigureAwait(false)) return;
            if (group.Count == 1) { invalid.Add(group[0]); return; }
            var mid = group.Count / 2;
            await Check(group[..mid]).ConfigureAwait(false);
            await Check(group[mid..]).ConfigureAwait(false);
        }

        if (await IsValid([]).ConfigureAwait(false)) await Check(targets).ConfigureAwait(false);
        return invalid;
    }

    private static InvalidOperationException TestStartupFailure(int count, Exception error)
    {
        var reason = error is OperationCanceledException ? "Startup timed out." : XvpnDiagnosticsFormatter.RedactError(error.Message);
        return new($"Xray could not start after two attempts. {count} profile(s) were not tested. {reason}", error);
    }

    private static string ResolveXrayExecutable()
    {
        var path = Utils.GetBinPath(Utils.GetExeName("xray"), "xray");
        if (!File.Exists(path)) throw new FileNotFoundException("Xray was not found in the runtime bin directory.");
        return path;
    }

    private static int[] AllocateFreeLoopbackPorts(int count)
    {
        var listeners = new List<TcpListener>(count);
        var ports = new int[count];
        try
        {
            for (var i = 0; i < count; i++)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                listeners.Add(listener);
                ports[i] = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            return ports;
        }
        finally
        {
            foreach (var listener in listeners)
            {
                try
                {
                    listener.Stop();
                }
                catch
                {
                    // Ignore cleanup failures
                }
            }
        }
    }

    public static string BuildMergedTestConfig(IReadOnlyList<(int Port, List<JsonObject> Outbounds)> targets)
    {
        return BuildMergedTestConfigWithAccepted(targets).ConfigJson;
    }

    public static (string ConfigJson, List<int> AcceptedIndices) BuildMergedTestConfigWithAccepted(IReadOnlyList<(int Port, List<JsonObject> Outbounds)> targets)
    {
        var inbounds = new JsonArray();
        var outbounds = new JsonArray();
        var rules = new JsonArray();
        var acceptedIndices = new List<int>(targets.Count);

        for (var targetIdx = 0; targetIdx < targets.Count; targetIdx++)
        {
            var (port, bundle) = targets[targetIdx];
            if (bundle.Count == 0 || bundle.Any(CustomConfigOverlayService.IsPublicPlainVless))
            {
                continue;
            }

            var inTag = $"in_{port}";
            var primaryTag = $"p_{port}";

            var tagMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < bundle.Count; i++)
            {
                var oldTag = bundle[i]["tag"]?.GetValue<string>();
                var newTag = i == 0 ? primaryTag : $"p_{port}_d{i}";
                if (!string.IsNullOrEmpty(oldTag))
                {
                    tagMap[oldTag] = newTag;
                }
            }

            var clonedBundle = new List<JsonObject>(bundle.Count);
            var valid = true;
            for (var i = 0; i < bundle.Count; i++)
            {
                var cloned = bundle[i].DeepClone().AsObject();
                cloned["tag"] = i == 0 ? primaryTag : $"p_{port}_d{i}";

                if (cloned["streamSettings"]?["sockopt"] is JsonObject sockopt)
                {
                    var dp = sockopt["dialerProxy"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(dp) && tagMap.TryGetValue(dp, out var mapped))
                    {
                        sockopt["dialerProxy"] = mapped;
                    }
                    else if (!string.IsNullOrEmpty(dp) && !string.Equals(dp, "direct", StringComparison.OrdinalIgnoreCase))
                    {
                        valid = false;
                        break;
                    }
                }

                clonedBundle.Add(cloned);
            }

            if (!valid)
            {
                continue;
            }

            inbounds.Add(new JsonObject
            {
                ["tag"] = inTag,
                ["listen"] = "127.0.0.1",
                ["port"] = port,
                ["protocol"] = "socks",
                ["settings"] = new JsonObject
                {
                    ["auth"] = "noauth",
                    ["udp"] = false,
                },
            });

            foreach (var cloned in clonedBundle)
            {
                outbounds.Add(cloned);
            }

            rules.Add(new JsonObject
            {
                ["type"] = "field",
                ["inboundTag"] = new JsonArray(inTag),
                ["outboundTag"] = primaryTag,
            });
            acceptedIndices.Add(targetIdx);
        }

        outbounds.Add(new JsonObject
        {
            ["tag"] = "direct",
            ["protocol"] = "freedom",
        });

        var root = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["loglevel"] = "none",
            },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["routing"] = new JsonObject
            {
                ["domainStrategy"] = "AsIs",
                ["rules"] = rules,
            },
        };

        CustomConfigOverlayService.NormalizeXrayTls(root);
        return (root.ToJsonString(), acceptedIndices);
    }

    private static async Task<Process> StartXrayStdinAsync(string xrayExe, string jsonConfig, IReadOnlyList<int> expectedPorts, CancellationToken ct)
    {
        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startupCts.CancelAfter(TimeSpan.FromSeconds(4));
        var st = startupCts.Token;

        var psi = new ProcessStartInfo
        {
            FileName = xrayExe,
            Arguments = expectedPorts.Count == 0 ? "run -test -c stdin: -format json" : "run -c stdin: -format json",
            WorkingDirectory = Utils.GetBinPath(""),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment[Global.XrayLocalAsset] = Utils.GetBinPath("");
        psi.Environment[Global.XrayLocalCert] = Utils.GetBinPath("");

        var proc = new Process { StartInfo = psi };
        string? failure = null;
        void ObserveOutput(object sender, DataReceivedEventArgs args)
        {
            if (args.Data is { } line && (line.Contains("Failed to start:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("[Error]", StringComparison.OrdinalIgnoreCase)))
                Interlocked.CompareExchange(ref failure, XvpnDiagnosticsFormatter.RedactError(line), null);
        }
        proc.OutputDataReceived += ObserveOutput;
        proc.ErrorDataReceived += ObserveOutput;

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Failed to start Xray for the in-memory test.");
        }

        try
        {
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(jsonConfig);
            await proc.StandardInput.BaseStream.WriteAsync(bytes, st).ConfigureAwait(false);
            await proc.StandardInput.BaseStream.FlushAsync(st).ConfigureAwait(false);
            proc.StandardInput.Close();

            if (expectedPorts.Count == 0)
            {
                await proc.WaitForExitAsync(st).ConfigureAwait(false);
                if (proc.ExitCode != 0) throw new InvalidOperationException(failure ?? "Xray configuration check failed.");
                return proc;
            }

            var portsToVerify = expectedPorts.Count <= 12
                ? expectedPorts
                : [expectedPorts[0], expectedPorts[^1]];

            var allReady = false;
            while (!st.IsCancellationRequested && !proc.HasExited)
            {
                var readyCount = 0;
                foreach (var port in portsToVerify)
                {
                    if (await CanConnectLoopbackAsync(port, st).ConfigureAwait(false))
                    {
                        readyCount++;
                    }
                }

                if (readyCount == portsToVerify.Count && !proc.HasExited
                    && XvpnController.OwnsUnixListeners(expectedPorts, proc.Id, null))
                {
                    allReady = true;
                    break;
                }

                await Task.Delay(35, st).ConfigureAwait(false);
            }

            if (!allReady || proc.HasExited)
            {
                if (proc.HasExited) await proc.WaitForExitAsync(st).ConfigureAwait(false);
                throw new InvalidOperationException(failure ?? "Xray test instance failed listener readiness.");
            }

            return proc;
        }
        catch
        {
            try { StopAndKillProcess(proc); }
            finally { proc.Dispose(); }
            throw;
        }
    }

    private static async Task<bool> CanConnectLoopbackAsync(int port, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(80);
            await tcp.ConnectAsync(IPAddress.Loopback, port, probeCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    internal static async Task<int> ProbeLatencyAsync(int port, CancellationToken ct)
    {
        EgressGuard.AssertAllowed(LatencyProbeUrl);

        using var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://127.0.0.1:{port}"),
            UseProxy = true,
            UseCookies = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = LatencyTimeout,
        };
        using var client = new HttpClient(EgressGuard.CreateGuardedHttpHandler(handler))
        {
            Timeout = LatencyTimeout,
        };

        try
        {
            var sw = Stopwatch.StartNew();
            using var resp = await client.GetAsync(LatencyProbeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            sw.Stop();
            if ((int)resp.StatusCode is >= 200 and < 400)
            {
                return Math.Max(1, (int)sw.ElapsedMilliseconds);
            }
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return 0;
        }
    }

    private static async Task<double?> MeasureDownloadSpeedAsync(int port, CancellationToken ct)
    {
        var primary = await TryDownloadSpeedAsync(port, PrimarySpeedUrl, ct).ConfigureAwait(false);
        if (primary is > 0)
        {
            return primary;
        }

        return await TryDownloadSpeedAsync(port, FallbackSpeedUrl, ct).ConfigureAwait(false);
    }

    private static async Task<double?> TryDownloadSpeedAsync(int port, string url, CancellationToken ct)
    {
        EgressGuard.AssertAllowed(url);

        using var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://127.0.0.1:{port}"),
            UseProxy = true,
            UseCookies = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(3),
        };
        using var client = new HttpClient(EgressGuard.CreateGuardedHttpHandler(handler))
        {
            Timeout = SpeedTimeout,
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SpeedTimeout);

        try
        {
            var sw = Stopwatch.StartNew();
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var buffer = new byte[32 * 1024];
            long totalBytes = 0;

            while (totalBytes < MaxSpeedBytes && !timeoutCts.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    break;
                }

                if (read <= 0)
                {
                    break;
                }
                totalBytes += read;
            }

            sw.Stop();
            if (totalBytes <= 0 || sw.Elapsed.TotalSeconds <= 0.05)
            {
                return null;
            }

            return (totalBytes / 1_000_000.0) / sw.Elapsed.TotalSeconds;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static void StopAndKillProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                if (!proc.WaitForExit(1500))
                    throw new TimeoutException("Xray test process did not stop in time.");
            }
        }
        catch (InvalidOperationException) when (proc.HasExited)
        {
            // The child exited between checking HasExited and calling Kill.
        }
    }
}
