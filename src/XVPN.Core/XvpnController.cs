using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServiceLib;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Handler;
using ServiceLib.Handler.Builder;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Manager;
using ServiceLib.Helper;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Dto;
using ServiceLib.Models.Entities;
using ServiceLib.Security;

namespace XVPN.Core;

public readonly record struct XvpnShutdownResult(
    bool ProxyClean,
    bool CoreStopped,
    bool LockAcquired,
    bool BackgroundDrained = true)
{
    public bool MandatoryClean => ProxyClean && CoreStopped;
    public bool FullyQuiesced => MandatoryClean && LockAcquired && BackgroundDrained;
}

public readonly record struct XvpnCoreStartResult(
    bool Success,
    string Remarks,
    string ErrorMessage);

public interface IXvpnCoreSessionAdapter
{
    bool IsSessionHealthy { get; }
    Task<XvpnCoreStartResult> StartAndVerifyCoreAsync(Config config, int localPort, CancellationToken ct);
    Task StopCoreAsync();
}

internal sealed class DefaultCoreSessionAdapter : IXvpnCoreSessionAdapter
{
    public static readonly DefaultCoreSessionAdapter Instance = new();

    private DefaultCoreSessionAdapter()
    {
    }

    public bool IsSessionHealthy => CoreManager.Instance.IsSessionHealthy;

    public async Task<XvpnCoreStartResult> StartAndVerifyCoreAsync(Config config, int localPort, CancellationToken ct)
    {
        var linuxTun = OperatingSystem.IsLinux() && config.TunModeItem?.EnableTun == true;
        if (linuxTun && LinuxTunSetup.Error() is { } error)
            return new(false, "", error);
        if (!linuxTun && config.TunModeItem?.EnableTun == true && !XvpnController.IsRunningAsAdmin())
            return new(false, "", "TUN requires administrator rights. Restart as Admin or switch TUN off.");
        var node = await AppManager.Instance.GetProfileItem(config.IndexId).ConfigureAwait(false);
        if (node == null)
        {
            return new XvpnCoreStartResult(false, string.Empty, "No server profile selected.");
        }

        ct.ThrowIfCancellationRequested();

        if (linuxTun)
        {
            config = JsonUtils.DeepCopy(config) ?? throw new InvalidOperationException("Failed to prepare the TUN profile.");
            config.TunModeItem.EnableLegacyProtect = false;
        }
        var buildAll = await CoreConfigContextBuilder.BuildAll(config, node).ConfigureAwait(false);
        if (!buildAll.Success)
        {
            return new XvpnCoreStartResult(false, string.Empty, "Failed to build Xray configuration.");
        }

        ct.ThrowIfCancellationRequested();

        if (buildAll.MainResult.Context.RunCoreType != ECoreType.Xray
            || buildAll.PreSocksResult?.Context.RunCoreType is { } preCore && preCore != ECoreType.Xray)
            return new(false, "", "This profile requires a different core. Choose an Xray profile.");

        if (linuxTun && (!buildAll.MainResult.Context.IsTunEnabled || buildAll.PreSocksResult != null))
            return new(false, "", "TUN requires a single Xray core. Choose another server profile.");

        var loadResult = await CoreManager.Instance
            .LoadCoreWithResultAsync(buildAll.MainResult.Context, buildAll.PreSocksResult?.Context)
            .ConfigureAwait(false);
        if (!loadResult.Success || !CoreManager.Instance.IsSessionHealthy)
        {
            return new XvpnCoreStartResult(
                false,
                node.Remarks ?? string.Empty,
                linuxTun ? "TUN startup failed. Check the Polkit prompt, TUN helper and Xray log." :
                string.IsNullOrWhiteSpace(loadResult.Msg) ? "Failed to start Xray core." : loadResult.Msg);
        }

        var listenerReady = false;
        var readyDeadline = DateTimeOffset.UtcNow.AddSeconds(linuxTun ? 95 : 3);
        while (DateTimeOffset.UtcNow < readyDeadline && CoreManager.Instance.IsSessionHealthy && !ct.IsCancellationRequested)
        {
            if ((!linuxTun || LinuxTunSetup.IsAttached(CoreManager.Instance.MainProcessId))
                && await XvpnController.VerifyOwnedProxyEndpointAsync(localPort, ct).ConfigureAwait(false))
            {
                listenerReady = true;
                break;
            }

            await Task.Delay(60, ct).ConfigureAwait(false);
        }

        if (!listenerReady || !CoreManager.Instance.IsSessionHealthy)
        {
            return new XvpnCoreStartResult(
                false,
                node.Remarks ?? string.Empty,
                linuxTun ? "TUN failed. Check the Polkit prompt, TUN helper and Xray log." :
                OperatingSystem.IsLinux()
                    ? $"Could not verify Xray on 127.0.0.1:{localPort}. Check the log and access to /proc."
                    : $"Xray failed to listen on 127.0.0.1:{localPort}.");
        }

        return new XvpnCoreStartResult(true, node.Remarks ?? string.Empty, string.Empty);
    }

    public Task StopCoreAsync()
    {
        return CoreManager.Instance.CoreStop();
    }
}

public sealed partial class XvpnController
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly XrayTrafficParser _trafficParser = new();
    private readonly Lock _jobLock = new();
    private readonly SemaphoreSlim _profileWrites = new(1, 1);
    private readonly Stack<(ProfileItem Profile, bool WasDefault, int Revision)> _deleted = new();
    private int _subscriptionRevision;
    private readonly Lock _proxyStampLock = new();
    private readonly Lock _connectCancelLock = new();
    private readonly ISysProxyDriver _sysProxyDriver;
    private readonly IXvpnCoreSessionAdapter _coreAdapter;

    private Config _config = new();
    private XvpnMeta _meta = new();
    private string _runtimeDir = string.Empty;
    private string _metaPath = string.Empty;

    private volatile bool _connected;
    private volatile bool _disconnectRequested;
    private volatile bool _connecting;
    private volatile bool _stopFailed;
    private bool CleanupPending => _stopFailed || (!_connected && !_connecting && HasOwnedSystemProxy);
    private AppliedProxyStamp? _ownedProxyStamp;
    private volatile bool _shuttingDown;
    private bool _coreExitSubscribed;
    private long _connectedAtUnix;
    private double _dlMBps;
    private double _ulMBps;
    private long _proxyKiB, _directKiB;
    public long ProxyKiB => Interlocked.Read(ref _proxyKiB);
    public long DirectKiB => Interlocked.Read(ref _directKiB);
    private string _lastReport = string.Empty;

    private bool _jobActive;
    private HashSet<string>? _testedIds;
    private int _retestsInProgress;
    private string _jobLabel = string.Empty;
    private int _jobPercent;
    private readonly CancellationTokenSource _shutdownCts = new();
    private CancellationTokenSource? _connectCts;
    private readonly List<Task> _activeTasks = [];
    private CancellationTokenSource? _jobCts;

    private CancellationTokenSource? _sessionTimerCts;

    public XvpnController(ISysProxyDriver? sysProxyDriver = null)
        : this(sysProxyDriver, DefaultCoreSessionAdapter.Instance)
    {
    }

    public XvpnController(ISysProxyDriver? sysProxyDriver, IXvpnCoreSessionAdapter? coreAdapter)
    {
        _sysProxyDriver = sysProxyDriver ?? SystemSysProxyDriver.Instance;
        _coreAdapter = coreAdapter ?? DefaultCoreSessionAdapter.Instance;
    }

    public event Action<XvpnSnapshot>? SnapshotChanged;
    public event Action<double, double, long>? SpeedTick;
    public event Action<bool, string, int>? JobProgress;
    public event Action<ServerMetricMessage>? ServerMetric;
    public event Action<TrafficEvent>? TrafficReceived;
    public event Action<string>? Toast;

    public bool IsConnected => _connected;
    public bool IsConnecting => _connecting;
    public bool CanResumeOnQuit
    {
        get
        {
            if (!_connected || _disconnectRequested || _connecting || _stopFailed) return false;
            // A simultaneous Xray exit may dispose its process handle during the health check.
            try { return _coreAdapter.IsSessionHealthy; }
            catch (InvalidOperationException) { return false; }
        }
    }
    public string LastReport => _lastReport;

    public bool HasOwnedSystemProxy
    {
        get
        {
            lock (_proxyStampLock)
            {
                return _ownedProxyStamp != null;
            }
        }
    }

    internal SemaphoreSlim LifecycleLockForTesting => _lifecycleLock;

    internal void InitializeForTesting(Config config, string runtimeDir)
    {
        _config = config ?? new Config();
        _runtimeDir = runtimeDir;
        _metaPath = Path.Combine(runtimeDir, "guiConfigs", "xvpn-meta.json");
    }

    internal void AddBackgroundTaskForTesting(Task task)
    {
        lock (_jobLock)
        {
            _activeTasks.Add(task);
        }
    }

    internal void TriggerCoreExitedForTesting()
    {
        OnCoreExitedUnexpectedly();
    }

    public void NotifyCoreExitedUnexpectedly() => OnCoreExitedUnexpectedly();

    public void FeedCoreOutputLine(string line)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            _ = OnCoreOutputAsync(false, line);
        }
    }

    public void FeedTrafficDeltaKiB(long proxyUpKiB, long proxyDownKiB, long directUpKiB, long directDownKiB)
    {
        _ = OnSpeedUpdatedAsync(new ServerSpeedItem
        {
            ProxyUp = proxyUpKiB,
            ProxyDown = proxyDownKiB,
            DirectUp = directUpKiB,
            DirectDown = directDownKiB
        });
    }

    public async Task InitializeAsync(bool autoConnect, string? runtimeDir = null, string? legacySourceDir = null)
    {
        _runtimeDir = string.IsNullOrWhiteSpace(runtimeDir)
            ? XvpnBootstrapService.ResolveRuntimeDirectory()
            : runtimeDir;
        Utils.CustomStartupPath = _runtimeDir;

        XvpnBootstrapService.EnsureRuntimeSeeded(_runtimeDir, legacySourceDir);
        await XvpnBootstrapService.SanitizeRuntimeConfigAndRulesAsync(_runtimeDir).ConfigureAwait(false);

        AppManager.Instance.InitApp();
        AppManager.Instance.InitComponents();
        _config = AppManager.Instance.Config ?? new Config();
        XvpnBootstrapService.SanitizeConfigObject(_config);
        await CertPemManager.Instance.Init(_config).ConfigureAwait(false);
        await ProfileExManager.Instance.Init().ConfigureAwait(false);

        _metaPath = Path.Combine(_runtimeDir, "guiConfigs", "xvpn-meta.json");
        await LoadMetaAsync().ConfigureAwait(false);
        _testOptions = await LoadTestOptionsAsync(_runtimeDir).ConfigureAwait(false);
        await RestoreCachedRankingAsync().ConfigureAwait(false);

        await RefreshEgressAllowlistAsync().ConfigureAwait(false);

        CoreConfigHandler.CustomConfigGeneratorOverride = (ctx, fileName) =>
            CustomConfigOverlayService.GenerateCustomOverlayAsync(ctx, fileName, GetOverridesCopy());
        CoreConfigHandler.PostProcessConfigJson = (json, isSingbox) =>
            CustomConfigOverlayService.ApplyPostProcess(json, GetOverridesCopy(), _config.CoreBasicItem?.LogEnabled ?? false, isSingbox);

        if (!_coreExitSubscribed)
        {
            CoreManager.Instance.CoreExitedUnexpectedly += OnCoreExitedUnexpectedly;
            _coreExitSubscribed = true;
        }

        await CoreManager.Instance.Init(_config, OnCoreOutputAsync).ConfigureAwait(false);
        await StatisticsManager.Instance.Init(_config, OnSpeedUpdatedAsync).ConfigureAwait(false);

        await EmitSnapshotAsync().ConfigureAwait(false);

        if (autoConnect && !DetectLegacyV2rayN())
        {
            await ConnectAsync().ConfigureAwait(false);
        }
    }

    // Only bootstrap changes the selection from saved results. Later snapshots must
    // never replace a manual choice or initiate a connection.
    internal async Task RestoreCachedRankingAsync()
    {
        var cached = await ProfileExManager.Instance.GetProfileExs().ConfigureAwait(false);
        if (!cached.Any(row => row.Delay != 0)) return;

        _testedIds = cached.Where(row => row.Delay != 0 && row.PreviousResult != true)
            .Select(row => row.IndexId).ToHashSet(StringComparer.Ordinal);
        var profiles = await AppManager.Instance.ProfileItems(string.Empty).ConfigureAwait(false) ?? [];
        var results = cached.ToDictionary(row => row.IndexId);
        var eligible = profiles.Where(p => results.GetValueOrDefault(p.IndexId)?.Delay > 0 &&
            CachedSkipReason(p, p.ConfigType == EConfigType.Custom
                ? CustomConfigOverlayService.InspectCustomProfileLabel(p).SkipReason : null) == null);
        var best = BestCachedServer(eligible.Select(p => p.IndexId), cached, _testedIds, _config.IndexId, TestOptions);
        if (best != null) _config.IndexId = best;
    }

    // Older v2rayN entries can have a positive delay but no XVPN compatibility note.
    private static string? CachedSkipReason(ProfileItem profile, string? customIssue) =>
        profile.CoreType is ECoreType.sing_box ? "singbox" :
        profile.CoreType is not (null or ECoreType.Xray) ? "unsupported" :
        CustomConfigOverlayService.IsPublicPlainVless(profile) ? "plain-vless" : customIssue;

    private static string? BestCachedServer(IEnumerable<string> profileIds, ProfileExItem[] cached,
        IReadOnlyCollection<string>? testedIds, string? active, XvpnTestOptions options)
    {
        var candidates = profileIds.ToHashSet(StringComparer.Ordinal);
        if (testedIds != null) candidates.IntersectWith(testedIds);
        var measured = cached.Where(row => row.PreviousResult != true && candidates.Contains(row.IndexId))
            .ToDictionary(row => row.IndexId, row => row.Delay);
        // MinGain is the threshold for disrupting an existing session, not a startup constraint.
        return BestMeasuredServer(cached, measured, active, options with { MinGain = 0 });
    }

    public async Task<XvpnSnapshot> GetSnapshotAsync()
    {
        var subs = await AppManager.Instance.SubItems().ConfigureAwait(false) ?? [];
        var profiles = await AppManager.Instance.ProfileItems(string.Empty).ConfigureAwait(false) ?? [];
        var routings = await AppManager.Instance.RoutingItems().ConfigureAwait(false) ?? [];
        var profileExs = await ProfileExManager.Instance.GetProfileExs().ConfigureAwait(false);

        var exMap = profileExs
            .GroupBy(x => x.IndexId)
            .ToDictionary(g => g.Key, g => g.First());

        var subNameMap = subs.ToDictionary(s => s.Id, s => s.Remarks ?? string.Empty);
        var subCounts = profiles
            .GroupBy(p => p.Subid ?? string.Empty)
            .ToDictionary(g => g.Key, g => g.Count());

        var subDtos = subs
            .Select(s => new SubscriptionDto(s.Id, s.Remarks ?? s.Id, subCounts.GetValueOrDefault(s.Id, 0)))
            .ToList();

        var routingDtos = routings
            .Select(r => new RoutingProfileDto(r.Id, r.Remarks ?? r.Id, r.IsActive, r.RuleNum))
            .ToList();
        var activeRoutingId = routings.FirstOrDefault(r => r.IsActive)?.Id ?? string.Empty;

        HashSet<string> favorites;
        bool hideNoTls;
        Dictionary<string, string> overrides;
        lock (_meta)
        {
            favorites = new HashSet<string>(_meta.Favorites, StringComparer.Ordinal);
            hideNoTls = _meta.HideNoTls;
            overrides = new Dictionary<string, string>(_meta.CustomOverrides, StringComparer.OrdinalIgnoreCase);
        }

        var options = TestOptions;
        var serverDtos = profiles
            .Select(p => MapServerDto(p, subNameMap, exMap, favorites, options.SpeedWeight))
            .OrderByDescending(s => s.IsFavorite)
            .ThenByDescending(s => s.Score)
            .ThenBy(s => s.DelayMs is > 0 ? s.DelayMs.Value : int.MaxValue)
            .ToList();

        var localPort = GetLocalProxyPort();
        var tunEnabled = _config.TunModeItem?.EnableTun ?? false;
        var sysProxyEnabled = HasOwnedSystemProxy ||
            _config.SystemProxyItem?.SysProxyType is ESysProxyType.ForcedChange or ESysProxyType.Pac;

        bool jobActive;
        string jobLabel;
        int jobPercent;
        string[]? testedIds;
        lock (_jobLock)
        {
            jobActive = _jobActive;
            jobLabel = _jobLabel;
            jobPercent = _jobPercent;
            testedIds = _testedIds?.ToArray();
        }

        return new XvpnSnapshot(
            Connected: _connected,
            Connecting: _connecting,
            CleanupPending: CleanupPending,
            ActiveIndexId: _config.IndexId ?? string.Empty,
            SessionSeconds: GetSessionSeconds(),
            DlMBps: _dlMBps,
            UlMBps: _ulMBps,
            LocalPort: localPort,
            TunEnabled: tunEnabled,
            SysProxyEnabled: sysProxyEnabled,
            IsAdmin: IsRunningAsAdmin(),
            LegacyDetected: DetectLegacyV2rayN(),
            HideNoTls: hideNoTls,
            ActiveRoutingId: activeRoutingId,
            LastReport: _lastReport,
            BlockedEgressCount: EgressGuard.BlockedCount,
            JobActive: jobActive,
            JobLabel: jobLabel,
            JobPercent: jobPercent,
            Subscriptions: subDtos,
            RoutingProfiles: routingDtos,
            Servers: serverDtos,
            Overrides: overrides,
            Traffic: _trafficParser.GetSnapshot(),
            NextAutoTestUnixMs: NextAutoTestUnixMs,
            AutoBestEnabled: _autoBestEnabled,
            ProxyKiB: ProxyKiB,
            DirectKiB: DirectKiB,
            TestedIds: testedIds,
            TestOptions: options,
            LastTestUnixMs: profiles.Max(p => exMap.GetValueOrDefault(p.IndexId)?.TestedUnixMs) ?? 0,
            BestIndexId: BestCachedServer(serverDtos.Where(s => s.DelayMs > 0).Select(s => s.IndexId),
                profileExs, testedIds, _config.IndexId, options));
    }

    public void CancelPendingConnect()
    {
        CancellationTokenSource? cts;
        lock (_connectCancelLock)
        {
            _disconnectRequested = true;
            _manualRevision++;
            cts = _connectCts;
        }

        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private CancellationTokenSource? BeginConnectAttemptCts(long? automaticRevision)
    {
        var next = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        CancellationTokenSource? prev;
        lock (_connectCancelLock)
        {
            if (automaticRevision.HasValue)
            {
                if (_connectCts != null || _manualRevision != automaticRevision || !_connected)
                {
                    next.Dispose();
                    return null;
                }
            }
            else
            {
                _disconnectRequested = false;
                _manualRevision++;
            }
            prev = _connectCts;
            _connectCts = next;
        }

        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
        }

        return next;
    }

    private void EndConnectAttemptCts(CancellationTokenSource cts)
    {
        lock (_connectCancelLock)
        {
            if (ReferenceEquals(_connectCts, cts))
            {
                _connectCts = null;
            }
        }

        cts.Dispose();
    }

    private Task<bool> ApplySystemProxyCoreAsync(CancellationToken ct) =>
        Task.Run(() => ApplySystemProxyOnWorkerAsync(ct), ct);

    private async Task<bool> ApplySystemProxyOnWorkerAsync(CancellationToken ct)
    {
        SysProxyApplyResult res;
        try
        {
            AppliedProxyStamp? owned;
            lock (_proxyStampLock) owned = _ownedProxyStamp;
            if (owned != null)
            {
                if (!_sysProxyDriver.TryGetCurrentState(out var current)) return false;
                if (SysProxyHandler.MatchesStamp(current, owned) && owned.Mode == _config.SystemProxyItem?.SysProxyType)
                    return true;
                if (!await ReleaseOwnedSystemProxyCoreAsync(ct).ConfigureAwait(false)) return false;
            }

            res = await _sysProxyDriver.ApplyAsync(_config, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }

        if (res.Success && res.AppliedStamp != null)
        {
            lock (_proxyStampLock)
            {
                _ownedProxyStamp = res.AppliedStamp;
            }
            return true;
        }

        if (res.ResidualDirtyStamp != null)
        {
            lock (_proxyStampLock)
            {
                _ownedProxyStamp = res.ResidualDirtyStamp;
            }
        }

        return false;
    }

    private async Task<bool> ReleaseOwnedSystemProxyCoreAsync(CancellationToken ct = default)
    {
        AppliedProxyStamp? stamp;
        lock (_proxyStampLock)
        {
            stamp = _ownedProxyStamp;
        }

        if (stamp == null)
        {
            return true;
        }

        SysProxyReleaseResult res;
        try
        {
            res = await Task.Run(() => _sysProxyDriver.ReleaseOwnedAsync(_config, stamp, ct)).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }

        if (!res.Success)
        {
            return false;
        }

        lock (_proxyStampLock)
        {
            if (ReferenceEquals(_ownedProxyStamp, stamp) || Equals(_ownedProxyStamp, stamp))
            {
                _ownedProxyStamp = null;
            }
        }

        return true;
    }

    public async Task<bool> EmergencyCleanupAsync()
    {
        var proxyClean = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
        var coreStopped = false;
        try
        {
            await _coreAdapter.StopCoreAsync().ConfigureAwait(false);
            coreStopped = true;
        }
        catch { }

        return proxyClean && coreStopped;
    }

    public Task<bool> ConnectAsync() => ConnectCoreAsync(null);

    public Task<bool> ConnectToServerAsync(string indexId) => ConnectCoreAsync(indexId);

    private async Task<bool> ConnectCoreAsync(string? requestedId, long? automaticRevision = null, CancellationToken jobToken = default)
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return false;
        }

        var attemptCts = BeginConnectAttemptCts(automaticRevision);
        if (attemptCts == null) return false;
        var ct = attemptCts.Token;
        var lockAcquired = false;

        try
        {
            await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
            lockAcquired = true;

            if (_shuttingDown || ct.IsCancellationRequested)
            {
                if (!_shuttingDown && ct.IsCancellationRequested)
                {
                    Notify("Connection cancelled.");
                }
                return false;
            }

            if (automaticRevision.HasValue && (!_connected || !CanAutoSelect(automaticRevision.Value, jobToken)))
                return false;

            if (CleanupPending)
            {
                Notify("Cleanup failed. Retry disconnect before connecting again.");
                await EmitSnapshotAsync().ConfigureAwait(false);
                return false;
            }
            var previousId = automaticRevision.HasValue ? _config.IndexId : null;
            if (requestedId != null)
            {
                if (!await _profileWrites.WaitAsync(0).ConfigureAwait(false))
                {
                    Toast?.Invoke("Please wait for subscription refresh to finish.");
                    return false;
                }
                try
                {
                    var requested = await AppManager.Instance.GetProfileItem(requestedId).ConfigureAwait(false);
                    if (requested == null)
                    {
                        Notify("No server profile found. Refresh the list and try again.");
                        return false;
                    }
                    if (_connected && requestedId == _config.IndexId && _coreAdapter.IsSessionHealthy) return true;
                    if (requested.ConfigType is EConfigType.Custom or EConfigType.VLESS)
                    {
                        var bundle = await CustomConfigOverlayService.ExtractOutboundBundleAsync(requested, _config).ConfigureAwait(false);
                        if (bundle.Any(CustomConfigOverlayService.IsPublicPlainVless))
                        {
                            Notify("Connection blocked: Xray requires encryption for this VLESS server. Choose a working server or request TLS or REALITY from the provider.");
                            return false;
                        }
                    }
                    if (automaticRevision.HasValue && !CanAutoSelect(automaticRevision.Value, jobToken)) return false;
                    await ConfigHandler.SetDefaultServerIndex(_config, requestedId).ConfigureAwait(false);
                }
                finally { _profileWrites.Release(); }
            }
            _connecting = true;
            StopSessionTimer();
            await EmitSnapshotAsync().ConfigureAwait(false);

            var localPort = GetLocalProxyPort();
            var startResult = await StartWithRecoveryAsync(previousId, localPort, ct).ConfigureAwait(false);
            if (!startResult.Success || !_coreAdapter.IsSessionHealthy || _shuttingDown || ct.IsCancellationRequested)
            {
                await TryStopCoreAsync().ConfigureAwait(false);
                _ = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                _connected = false;
                _connecting = false;
                _connectedAtUnix = 0;
                if (!_shuttingDown)
                {
                    if (ct.IsCancellationRequested) Notify("Connection cancelled.");
                    else
                    {
                        var reason = string.IsNullOrWhiteSpace(startResult.ErrorMessage)
                            ? "Xray did not become ready." : startResult.ErrorMessage;
                        Notify($"Connection failed: {reason}");
                    }
                    await EmitSnapshotAsync().ConfigureAwait(false);
                }
                return false;
            }

            if (_shuttingDown || ct.IsCancellationRequested)
            {
                await TryStopCoreAsync().ConfigureAwait(false);
                _ = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                _connected = false;
                _connecting = false;
                _connectedAtUnix = 0;
                if (!_shuttingDown)
                {
                    Notify("Connection cancelled.");
                    await EmitSnapshotAsync().ConfigureAwait(false);
                }
                return false;
            }

            var enableSysProxy = _config.SystemProxyItem?.SysProxyType is ESysProxyType.ForcedChange or ESysProxyType.Pac;
            if (enableSysProxy)
            {
                var applied = await ApplySystemProxyCoreAsync(ct).ConfigureAwait(false);
                if (!applied)
                {
                    await TryStopCoreAsync().ConfigureAwait(false);
                    _ = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                    _connected = false;
                    _connecting = false;
                    _connectedAtUnix = 0;
                    if (!_shuttingDown)
                    {
                        Notify("Failed to apply System Proxy. Check for another proxy or a desktop policy.");
                        await EmitSnapshotAsync().ConfigureAwait(false);
                    }
                    return false;
                }
            }
            else
            {
                var cleared = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                if (!cleared && !_shuttingDown)
                {
                    Notify("Failed to clear previous System Proxy.");
                }
            }

            if (_shuttingDown || ct.IsCancellationRequested)
            {
                _ = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                await TryStopCoreAsync().ConfigureAwait(false);
                _connected = false;
                _connecting = false;
                _connectedAtUnix = 0;
                if (!_shuttingDown)
                {
                    Notify("Connection cancelled.");
                    await EmitSnapshotAsync().ConfigureAwait(false);
                }
                return false;
            }

            _connected = true;
            _connecting = false;
            _connectedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            StartSessionTimer();
            ScheduleTests();

            Notify($"Connected: {startResult.Remarks}");
            await EmitSnapshotAsync().ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            if (lockAcquired)
            {
                await TryStopCoreAsync().ConfigureAwait(false);
                _ = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                _connected = false;
                _connecting = false;
                _connectedAtUnix = 0;
                if (!_shuttingDown)
                {
                    Notify("Connection cancelled.");
                    await EmitSnapshotAsync().ConfigureAwait(false);
                }
            }
            else if (!_shuttingDown)
            {
                Notify("Connection cancelled.");
            }
            return false;
        }
        catch (Exception ex)
        {
            if (lockAcquired)
            {
                await TryStopCoreAsync().ConfigureAwait(false);
                _ = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                _connected = false;
                _connecting = false;
                _connectedAtUnix = 0;
            }
            if (!_shuttingDown)
            {
                Notify(XvpnDiagnosticsFormatter.RedactError($"Connect error: {ex.Message}"));
                await EmitSnapshotAsync().ConfigureAwait(false);
            }
            return false;
        }
        finally
        {
            if (lockAcquired)
            {
                _lifecycleLock.Release();
            }
            EndConnectAttemptCts(attemptCts);
        }
    }

    private async Task TryStopCoreAsync()
    {
        try
        {
            await _coreAdapter.StopCoreAsync().ConfigureAwait(false);
            _stopFailed = false;
        }
        catch
        {
            _stopFailed = true;
        }
    }

    public async Task DisconnectAsync()
    {
        var wasActive = _connected || _connecting;
        CancelPendingConnect();

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            wasActive |= _connected || _connecting || _stopFailed;
            var hadOwnedProxy = HasOwnedSystemProxy;
            StopSessionTimer();

            var proxyClean = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);

            if (wasActive || _connected || _connecting || _coreAdapter.IsSessionHealthy)
            {
                await TryStopCoreAsync().ConfigureAwait(false);
            }

            _connected = false;
            _connecting = false;
            _connectedAtUnix = 0;
            _dlMBps = 0;
            _ulMBps = 0;

            SpeedTick?.Invoke(0, 0, 0);
            if (_stopFailed)
            {
                Notify("Failed to stop Xray. Retry disconnect.");
            }
            else if (!proxyClean)
            {
                Notify("Failed to clear System Proxy; retry disconnect or check system policy.");
            }
            else if (wasActive || hadOwnedProxy)
            {
                Notify("Disconnected.");
            }
            await EmitSnapshotAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public Task DeleteServerAsync(string indexId) => ChangeProfileListAsync(indexId);

    public Task UndoDeleteAsync() => ChangeProfileListAsync(null);

    private async Task ChangeProfileListAsync(string? deleteId)
    {
        if (_shuttingDown) return;
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_shuttingDown) return;
            if (!await _profileWrites.WaitAsync(0).ConfigureAwait(false))
            {
                Toast?.Invoke("Please wait for subscription refresh to finish.");
                return;
            }

            try
            {
                if (deleteId != null)
                {
                    var item = await AppManager.Instance.GetProfileItem(deleteId).ConfigureAwait(false);
                    if (item == null) return;
                    var active = _config.IndexId == item.IndexId;
                    if (active && (_connected || _connecting || CleanupPending))
                    {
                        Toast?.Invoke("Disconnect or switch servers before removing the active connection.");
                        return;
                    }
                    // Delete only the row. Custom profile files and statistics are needed for undo.
                    if (await SQLiteHelper.Instance.DeleteAsync(item).ConfigureAwait(false) != 1) return;
                    _deleted.Push((item, active, _subscriptionRevision));
                    if (active)
                    {
                        _config.IndexId = string.Empty;
                        await ConfigHandler.SaveConfig(_config).ConfigureAwait(false);
                    }
                    Toast?.Invoke("Connection removed. Press Ctrl+Z to undo.");
                }
                else
                {
                    if (!_deleted.TryPeek(out var entry))
                    {
                        Toast?.Invoke("No recent removal to undo.");
                        return;
                    }
                    var profile = entry.Profile;
                    var existing = await AppManager.Instance.GetProfileItem(profile.IndexId).ConfigureAwait(false);
                    if (existing == null && entry.Revision != _subscriptionRevision && profile.IsSub &&
                        !string.IsNullOrEmpty(profile.Subid))
                    {
                        // A provider can return the deleted endpoint with a newly generated ID.
                        var group = await AppManager.Instance.ProfileItems(profile.Subid).ConfigureAwait(false);
                        existing = group?.FirstOrDefault(p => p.IsSub && ConfigHandler.CompareProfileItem(p, profile, true));
                    }
                    if (existing == null) await SQLiteHelper.Instance.InsertAsync(profile).ConfigureAwait(false);
                    _deleted.Pop();
                    if (entry.WasDefault && string.IsNullOrEmpty(_config.IndexId) && !_connected)
                        await ConfigHandler.SetDefaultServerIndex(_config, existing?.IndexId ?? profile.IndexId).ConfigureAwait(false);
                    Toast?.Invoke("Connection restored.");
                }
            }
            finally { _profileWrites.Release(); }
            await EmitSnapshotAsync().ConfigureAwait(false);
        }
        finally { _lifecycleLock.Release(); }
    }

    public async Task ToggleFavoriteAsync(string indexId)
    {
        if (string.IsNullOrWhiteSpace(indexId))
        {
            return;
        }

        lock (_meta)
        {
            if (!_meta.Favorites.Add(indexId))
            {
                _meta.Favorites.Remove(indexId);
            }
        }

        await SaveMetaAsync().ConfigureAwait(false);
        await EmitSnapshotAsync().ConfigureAwait(false);
    }

    public async Task SetHideNoTlsAsync(bool hide)
    {
        lock (_meta)
        {
            _meta.HideNoTls = hide;
        }

        await SaveMetaAsync().ConfigureAwait(false);
        await EmitSnapshotAsync().ConfigureAwait(false);
    }

    public async Task SetTunModeAsync(bool enabled)
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        _config.TunModeItem ??= new TunModeItem();
        _config.TunModeItem.EnableTun = enabled;
        await ConfigHandler.SaveConfig(_config).ConfigureAwait(false);

        if (_connected || _connecting)
        {
            await ConnectAsync().ConfigureAwait(false);
        }
        else
        {
            await EmitSnapshotAsync().ConfigureAwait(false);
        }
    }

    public async Task SetSysProxyAsync(bool enabled)
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_shuttingDown || _shutdownCts.IsCancellationRequested)
            {
                return;
            }

            _config.SystemProxyItem ??= new SystemProxyItem();
            if (_connected)
            {
                if (enabled)
                {
                    _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedChange;
                    var applied = await ApplySystemProxyCoreAsync(_shutdownCts.Token).ConfigureAwait(false);
                    if (!applied)
                    {
                        var released = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                        _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedClear;
                        await ConfigHandler.SaveConfig(_config).ConfigureAwait(false);
                        Notify(released ? "Failed to enable System Proxy."
                            : "System Proxy may still be active. Switch it off again or disconnect.");
                        await EmitSnapshotAsync().ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    var cleared = await ReleaseOwnedSystemProxyCoreAsync(_shutdownCts.Token).ConfigureAwait(false);
                    if (!cleared)
                    {
                        Notify("Failed to clear System Proxy. Try switching it off again or disconnect.");
                        await EmitSnapshotAsync().ConfigureAwait(false);
                        return;
                    }
                    _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedClear;
                }
            }
            else
            {
                _config.SystemProxyItem.SysProxyType = enabled ? ESysProxyType.ForcedChange : ESysProxyType.ForcedClear;
            }

            await ConfigHandler.SaveConfig(_config).ConfigureAwait(false);
            await EmitSnapshotAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task SetRoutingProfileAsync(string routingId)
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested || string.IsNullOrWhiteSpace(routingId))
        {
            return;
        }

        var item = await AppManager.Instance.GetRoutingItem(routingId).ConfigureAwait(false);
        if (item == null)
        {
            return;
        }

        await ConfigHandler.SetDefaultRouting(_config, item).ConfigureAwait(false);
        if (_connected || _connecting)
        {
            await ConnectAsync().ConfigureAwait(false);
        }
        else
        {
            await EmitSnapshotAsync().ConfigureAwait(false);
        }
    }

    public async Task AddTrafficOverrideAsync(string host, string target)
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        var normalizedHost = CustomConfigOverlayService.NormalizeOverrideHost(host);
        var normalizedTarget = CustomConfigOverlayService.NormalizeOverrideTarget(target);
        if (string.IsNullOrEmpty(normalizedHost) || string.IsNullOrEmpty(normalizedTarget))
        {
            return;
        }

        lock (_meta)
        {
            _meta.CustomOverrides[normalizedHost] = normalizedTarget;
        }

        await SaveMetaAsync().ConfigureAwait(false);
        if (_connected || _connecting)
        {
            await ConnectAsync().ConfigureAwait(false);
        }
        else
        {
            await EmitSnapshotAsync().ConfigureAwait(false);
        }
    }

    public async Task RemoveTrafficOverrideAsync(string host)
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        var normalizedHost = CustomConfigOverlayService.NormalizeOverrideHost(host);
        if (string.IsNullOrEmpty(normalizedHost))
        {
            return;
        }

        bool removed;
        lock (_meta)
        {
            removed = _meta.CustomOverrides.Remove(normalizedHost);
        }

        if (!removed)
        {
            return;
        }

        await SaveMetaAsync().ConfigureAwait(false);
        if (_connected || _connecting)
        {
            await ConnectAsync().ConfigureAwait(false);
        }
        else
        {
            await EmitSnapshotAsync().ConfigureAwait(false);
        }
    }

    private void Notify(string message)
    {
        if (XvpnRpcParser.InferToastLevel(message) == "error" && !message.StartsWith("Connected:", StringComparison.Ordinal))
        {
            message = XvpnDiagnosticsFormatter.RedactError(message);
            ReportError("Connection", message);
        }
        Toast?.Invoke(message);
    }

    public void ReportError(string source, string message, Exception? exception = null)
    {
        var description = exception == null ? "" : XvpnDiagnosticsFormatter.DescribeException(exception);
        var detail = XvpnDiagnosticsFormatter.RedactError(message);
        if (description.Length > 0) detail += $"\n{description}";
        // Only application-defined operation names and exception metadata go to disk.
        Logging.SaveLog($"[XVPN] {source} failed. {description}".TrimEnd());
        var entry = _trafficParser.AddError(source, detail);
        TrafficReceived?.Invoke(entry);
    }

    public void ClearTraffic()
    {
        _trafficParser.Clear();
        _ = EmitSnapshotAsync();
    }

    public Task RunUpdateTestAndScoreAsync() => RunUpdateTestAndScoreAsync(null);

    public Task RefreshCachedRankingAsync() => RunUpdateTestAndScoreAsync(null, quiet: true);

    private async Task RunUpdateTestAndScoreAsync(object? schedule, bool quiet = false)
    {
        var revision = Interlocked.Read(ref _manualRevision);
        var wasConnected = _connected;
        var activeAtStart = _config.IndexId;
        object? selectionSchedule;
        // A delayed WebView request must never turn a background refresh into a direct download.
        if (quiet && (!wasConnected || _disconnectRequested || _connecting || CleanupPending)) return;
        var requireProxy = wasConnected || RequiresSubscriptionProxy;
        HashSet<string>? previousTests;
        CancellationTokenSource cts;
        TaskCompletionSource doneTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_jobLock)
        {
            if (_jobActive || _shutdownCts.IsCancellationRequested || _shuttingDown ||
                (schedule != null && !ReferenceEquals(_schedule, schedule)))
            {
                return;
            }
            if (_sourceEditInProgress || _retestsInProgress > 0)
            {
                if (!quiet) Toast?.Invoke(_sourceEditInProgress ? "A subscription change is in progress. Please retry when it finishes."
                    : "A server retest is running. Please retry when it finishes.");
                return;
            }
            previousTests = _testedIds;
            _testedIds = new(StringComparer.Ordinal);
            _jobActive = true;
            selectionSchedule = _schedule;
            _jobLabel = "Updating subscriptions...";
            _jobPercent = 0;
            cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            _jobCts = cts;
            _activeTasks.Add(doneTcs.Task);
        }

        var stage = "Subscription refresh";
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            JobProgress?.Invoke(true, "Updating subscriptions...", 0);
            await EmitSnapshotAsync().ConfigureAwait(false);
            var ct = cts.Token;

            await RefreshEgressAllowlistAsync().ConfigureAwait(false);
            int attempted, succeeded;
            await _profileWrites.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var useProxy = requireProxy || RequiresSubscriptionProxy;
                (attempted, succeeded, _) = await SubscriptionHandler.UpdateProcessWithSummaryAsync(
                    _config, string.Empty, useProxy, (_, _) => Task.CompletedTask, ct,
                    (number, label, reason, error) =>
                    {
                        var detail = XvpnDiagnosticsFormatter.DescribeDownloadFailure(error);
                        var name = string.IsNullOrWhiteSpace(label) ? "" :
                            XvpnDiagnosticsFormatter.TruncateTrayTooltip(XvpnDiagnosticsFormatter.RedactError(label), 80);
                        var summary = string.Join(" ", new[] { reason, detail, "Cached profiles kept.", name }
                            .Where(part => !string.IsNullOrWhiteSpace(part)));
                        ReportError($"Subscription #{number}", summary);
                    },
                    (number, total) => UpdateJobProgress($"Downloading subscription {number}/{total}…",
                        1 + (number - 1) * 19 / total),
                    downloadTimeout: OperatingSystem.IsAndroid() ? TimeSpan.FromSeconds(useProxy ? 45 : 20) : null)
                    .ConfigureAwait(false);
            }
            finally
            {
                _subscriptionRevision++;
                _profileWrites.Release();
            }
            stage = "Latency test";
            UpdateJobProgress("Testing latency...", 20);

            ct.ThrowIfCancellationRequested();

            // The refresh can replace profile IDs. Send the new rows before any metrics reference them.
            await EmitSnapshotAsync().ConfigureAwait(false);
            var profiles = await AppManager.Instance.ProfileItems(string.Empty).ConfigureAwait(false) ?? [];
            var testBatch = TestOptions.TestBatch;
            var measured = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            void OnMetric(string id, int? delay, double? speed)
            {
                measured[id] = delay.GetValueOrDefault();
                var note = GetTestNote(ProfileExManager.Instance.GetResult(id));
                lock (_jobLock) _testedIds.Add(id);
                ServerMetric?.Invoke(new(id, delay, speed, ScoreCalculator.Compute(delay, speed, TestOptions.SpeedWeight), note));
            }
            await XvpnTestAndScoreService.RunBatchLatencyAsync(
                profiles,
                _config,
                OnMetric,
                (label, pct) => UpdateJobProgress(label, 20 + (int)Math.Round(pct * 0.55)),
                ct, testBatch).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            var exMap = (await ProfileExManager.Instance.GetProfileExs().ConfigureAwait(false))
                .GroupBy(x => x.IndexId)
                .ToDictionary(g => g.Key, g => g.First());

            var topWorking = profiles
                .Where(p => measured.GetValueOrDefault(p.IndexId) > 0 && exMap.TryGetValue(p.IndexId, out var ex) && ex.Delay > 0)
                .OrderBy(p => exMap[p.IndexId].Delay)
                .Take(Math.Min(testBatch, 12))
                .ToList();

            var skipSpeed = XvpnTestAndScoreService.ShouldSkipSpeedTests?.Invoke() == true;
            if (topWorking.Count > 0 && !skipSpeed)
            {
                stage = "Speed test";
                UpdateJobProgress("Testing top speeds...", 75);
                await XvpnTestAndScoreService.RunTopSpeedTestsAsync(
                    topWorking,
                    _config,
                    OnMetric,
                    (label, pct) => UpdateJobProgress(label, 75 + (int)Math.Round(pct * 0.23)),
                    ct).ConfigureAwait(false);
            }

            stage = "Saving scores";
            await ProfileExManager.Instance.SaveTo(throwOnFailure: true).ConfigureAwait(false);
            var finalExs = await ProfileExManager.Instance.GetProfileExs().ConfigureAwait(false);
            var results = finalExs.GroupBy(ex => ex.IndexId).ToDictionary(g => g.Key, g => g.First());
            var skipped = profiles.Count(p => results.TryGetValue(p.IndexId, out var result) &&
                result.Message is "xvpn:plain-vless" or "xvpn:unsupported" or "xvpn:singbox");
            var working = profiles.Count(p => measured.GetValueOrDefault(p.IndexId) > 0 && results.TryGetValue(p.IndexId, out var result) && result.Delay > 0);
            var subscriptions = attempted == 0 ? "" : succeeded == 0 ? $"Sub sync failed (0/{attempted}). Using cached servers. "
                : succeeded < attempted ? $"Partial refresh: {succeeded}/{attempted} synced. "
                : $"Subs {succeeded}/{attempted} synced. ";
            var tested = profiles.Count - skipped;
            var outcome = tested > 0 ? $"{working}/{tested} tested servers responded." : "No servers tested.";
            var meteredNote = skipSpeed && topWorking.Count > 0 ? " Mobile data: latency-only ranking." : "";
            _lastReport = subscriptions + outcome + (skipped > 0 ? $" {skipped} skipped." : "") + meteredNote;
            ct.ThrowIfCancellationRequested();
            if (!quiet || succeeded < attempted || working == 0) Toast?.Invoke(_lastReport);
            string? best = null;
            lock (_jobLock)
            {
                if (wasConnected && CanAutoSelect(revision, ct) && ReferenceEquals(selectionSchedule, _schedule) &&
                    activeAtStart == _config.IndexId && succeeded == attempted && measured.Count == profiles.Count)
                {
                    best = _switchPolicy.Choose(results, measured, activeAtStart, TestOptions, Environment.TickCount64);
                }
                else _switchPolicy.Reset();
            }
            if (best != null)
            {
                stage = "Automatic selection";
                await ConnectCoreAsync(best, revision, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            lock (_jobLock)
            {
                _switchPolicy.Reset();
                _lastReport = $"Test cancelled. {_testedIds.Count} new results kept.";
            }
            Toast?.Invoke(_lastReport);
        }
        catch (Exception ex)
        {
            lock (_jobLock) _switchPolicy.Reset();
            _lastReport = stage switch
            {
                "Subscription refresh" => "Update failed. Check your subscription links and connection, then retry.",
                "Saving scores" => "Saving scores failed. Check available disk space and try again.",
                "Automatic selection" => "Automatic selection failed. Choose a working server manually.",
                _ => $"{stage} failed. Check the Xray log and retry. Your subscriptions are still saved."
            };
            ReportError(stage, $"{_lastReport}\n{ex.Message}", ex);
            Toast?.Invoke(_lastReport);
        }
        finally
        {
            // Persist completed probes even if cancellation interrupted an Xray launch or speed test.
            await ProfileExManager.Instance.SaveTo().ConfigureAwait(false);
            lock (_jobLock)
            {
                if (_testedIds.Count == 0) _testedIds = previousTests;
                _jobActive = false;
                _jobLabel = string.Empty;
                _jobPercent = 100;
                _jobCts?.Dispose();
                _jobCts = null;
                _activeTasks.Remove(doneTcs.Task);
            }
            doneTcs.TrySetResult();
            JobProgress?.Invoke(false, string.Empty, 100);
            if (!_shutdownCts.IsCancellationRequested)
            {
                await EmitSnapshotAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<(int DelayMs, double? SpeedMBps, int Score)> RetestServerAsync(string indexId)
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return (0, null, 0);
        }

        var profile = await AppManager.Instance.GetProfileItem(indexId).ConfigureAwait(false);
        if (profile == null)
        {
            return (0, null, 0);
        }

        TaskCompletionSource doneTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_jobLock)
        {
            if (_jobActive || _sourceEditInProgress || _shuttingDown || _shutdownCts.IsCancellationRequested)
            {
                return (0, null, 0);
            }
            _retestsInProgress++;
            _activeTasks.Add(doneTcs.Task);
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var result = await XvpnTestAndScoreService.RetestSingleAsync(profile, _config, cts.Token,
                error => ReportError("Server retest", error.Message, error), TestOptions.SpeedWeight).ConfigureAwait(false);
            var note = GetTestNote(ProfileExManager.Instance.GetResult(indexId));
            lock (_jobLock) _testedIds?.Add(indexId);
            ServerMetric?.Invoke(new(indexId, result.DelayMs, result.SpeedMBps, result.Score, note));
            if (!_shuttingDown && !_shutdownCts.IsCancellationRequested)
            {
                await EmitSnapshotAsync().ConfigureAwait(false);
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            return (0, null, 0);
        }
        finally
        {
            lock (_jobLock)
            {
                _retestsInProgress--;
                _activeTasks.Remove(doneTcs.Task);
            }
            doneTcs.TrySetResult();
        }
    }

    public void CancelJob()
    {
        lock (_jobLock)
        {
            _jobCts?.Cancel();
        }
    }

    public bool DetectLegacyV2rayN()
    {
        if (OperatingSystem.IsAndroid())
        {
            return false;
        }

        var procs = Process.GetProcessesByName("v2rayN");
        try
        {
            if (procs.Length > 0)
            {
                return true;
            }
        }
        finally
        {
            foreach (var p in procs)
            {
                p.Dispose();
            }
        }

        if (!_connected && !_connecting)
        {
            var localPort = GetLocalProxyPort();
            return IsTcpPortListening(localPort);
        }

        return false;
    }

    public async Task<bool> TakeOverFromLegacyV2rayNAsync()
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return false;
        }

        // A forced exit can strand v2rayN's proxy and discard unsaved changes.
        if (DetectLegacyV2rayN())
        {
            Notify($"Exit v2rayN from its tray menu and free port :{GetLocalProxyPort()}, then retry.");
            await EmitSnapshotAsync().ConfigureAwait(false);
            return false;
        }

        return await ConnectAsync().ConfigureAwait(false);
    }

    public async Task<XvpnShutdownResult> ShutdownAsync(TimeSpan? lockTimeout = null, TimeSpan? backgroundDrainTimeout = null)
    {
        _shuttingDown = true;
        StopAutoBest();
        CancelPendingConnect();
        _shutdownCts.Cancel();
        CancelJob();
        StopSessionTimer();

        if (_coreExitSubscribed)
        {
            CoreManager.Instance.CoreExitedUnexpectedly -= OnCoreExitedUnexpectedly;
            _coreExitSubscribed = false;
        }

        var proxyClean = true;
        var coreStopped = false;
        var lockAcquired = await _lifecycleLock.WaitAsync(lockTimeout ?? TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        if (lockAcquired)
        {
            try
            {
                StopSessionTimer();
                proxyClean = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                if (!proxyClean)
                {
                    await Task.Delay(40).ConfigureAwait(false);
                    proxyClean = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
                }

                try
                {
                    await _coreAdapter.StopCoreAsync().ConfigureAwait(false);
                    coreStopped = true;
                }
                catch { coreStopped = false; }

                _connected = false;
                _connecting = false;
                _connectedAtUnix = 0;
                _dlMBps = 0;
                _ulMBps = 0;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }
        else
        {
            proxyClean = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
            if (!proxyClean)
            {
                await Task.Delay(40).ConfigureAwait(false);
                proxyClean = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }

            try
            {
                await _coreAdapter.StopCoreAsync().ConfigureAwait(false);
                coreStopped = true;
            }
            catch { coreStopped = false; }
        }

        Task[] pending;
        lock (_jobLock)
        {
            pending = [.. _activeTasks];
        }
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(backgroundDrainTimeout ?? TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
            }
            catch { }
        }

        var drained = pending.All(task => task.IsCompleted);
        if (lockAcquired && drained)
        {
            try
            {
                await SaveMetaAsync().ConfigureAwait(false);
                await ConfigHandler.SaveConfig(_config).ConfigureAwait(false);
                await ProfileExManager.Instance.SaveTo().ConfigureAwait(false);
                await StatisticsManager.Instance.SaveTo().ConfigureAwait(false);
                StatisticsManager.Instance.Close();
            }
            catch { }
        }

        return new XvpnShutdownResult(proxyClean, coreStopped, lockAcquired, drained);
    }

    public static bool IsRunningAsAdmin()
    {
        return Utils.IsAdministrator();
    }

    [GeneratedRegex(@"\[(?<code>[A-Z]{2})\]", RegexOptions.Compiled)]
    private static partial Regex BracketCodeRegex();

    [GeneratedRegex(@"\b(?<code>DE|NL|US|UK|GB|FR|TR|CH|SE|FI|AT|SG|JP|CA|IT|ES|PL|RO|IR|AE)\b", RegexOptions.Compiled)]
    private static partial Regex WordCodeRegex();

    public static string DetectCountryCode(string? remarks)
    {
        if (string.IsNullOrWhiteSpace(remarks))
        {
            return "UN";
        }

        // Check Unicode regional indicator flag emoji pairs (e.g., 🇩🇪 -> DE)
        var runes = remarks.EnumerateRunes().ToArray();
        for (var i = 0; i < runes.Length - 1; i++)
        {
            var r1 = runes[i].Value;
            var r2 = runes[i + 1].Value;
            if (r1 is >= 0x1F1E6 and <= 0x1F1FF && r2 is >= 0x1F1E6 and <= 0x1F1FF)
            {
                var c1 = (char)('A' + (r1 - 0x1F1E6));
                var c2 = (char)('A' + (r2 - 0x1F1E6));
                var code = new string([c1, c2]);
                return code;
            }
        }

        var upper = remarks.ToUpperInvariant();
        var bracketMatch = BracketCodeRegex().Match(upper);
        if (bracketMatch.Success)
        {
            var code = bracketMatch.Groups["code"].Value;
            return code == "UK" ? "GB" : code;
        }

        (string Keyword, string Code)[] keywords =
        [
            ("GERMANY", "DE"), ("FRANKFURT", "DE"), ("BERLIN", "DE"), ("MUNICH", "DE"), ("DEUTSCHLAND", "DE"),
            ("NETHERLANDS", "NL"), ("AMSTERDAM", "NL"), ("HOLLAND", "NL"),
            ("UNITED STATES", "US"), ("AMERICA", "US"), ("NEW YORK", "US"), ("LOS ANGELES", "US"), ("DALLAS", "US"), ("MIAMI", "US"), ("SEATTLE", "US"), ("USA", "US"),
            ("UNITED KINGDOM", "GB"), ("BRITAIN", "GB"), ("ENGLAND", "GB"), ("LONDON", "GB"),
            ("FRANCE", "FR"), ("PARIS", "FR"),
            ("TURKEY", "TR"), ("TURKIYE", "TR"), ("ISTANBUL", "TR"),
            ("SWITZERLAND", "CH"), ("SWISS", "CH"), ("ZURICH", "CH"),
            ("SWEDEN", "SE"), ("STOCKHOLM", "SE"),
            ("FINLAND", "FI"), ("HELSINKI", "FI"),
            ("AUSTRIA", "AT"), ("VIENNA", "AT"),
            ("SINGAPORE", "SG"),
            ("JAPAN", "JP"), ("TOKYO", "JP"),
            ("CANADA", "CA"), ("TORONTO", "CA"),
            ("ITALY", "IT"), ("MILAN", "IT"),
            ("SPAIN", "ES"), ("MADRID", "ES"),
            ("POLAND", "PL"), ("WARSAW", "PL"),
            ("ROMANIA", "RO"), ("BUCHAREST", "RO"),
            ("IRAN", "IR"), ("TEHRAN", "IR"),
            ("DUBAI", "AE"), ("UAE", "AE"),
        ];

        foreach (var (kw, code) in keywords)
        {
            if (upper.Contains(kw, StringComparison.Ordinal))
            {
                return code;
            }
        }

        var wordMatch = WordCodeRegex().Match(upper);
        if (wordMatch.Success)
        {
            var code = wordMatch.Groups["code"].Value;
            return code == "UK" ? "GB" : code;
        }

        return "UN";
    }

    private ServerDto MapServerDto(
        ProfileItem profile,
        Dictionary<string, string> subNameMap,
        Dictionary<string, ProfileExItem> exMap,
        HashSet<string> favorites,
        int speedWeight)
    {
        var isCustom = profile.ConfigType == EConfigType.Custom;
        bool encrypted;
        string protocolLabel;
        string? customIssue = null;
        if (isCustom)
        {
            (protocolLabel, encrypted, customIssue) = CustomConfigOverlayService.InspectCustomProfileLabel(profile);
            if (profile.CoreType == ECoreType.sing_box) protocolLabel = "Requires sing-box";
        }
        else
        {
            encrypted = profile.StreamSecurity is Global.StreamSecurity or Global.StreamSecurityReality
                || profile.ConfigType == EConfigType.VLESS && profile.GetProtocolExtra().VlessEncryption?.Trim() is { Length: > 0 } method
                    && !string.Equals(method, "none", StringComparison.OrdinalIgnoreCase)
                || profile.ConfigType is EConfigType.Shadowsocks or EConfigType.WireGuard or EConfigType.Hysteria2 or EConfigType.TUIC or EConfigType.MASQUE;
            protocolLabel = BuildProtocolLabel(profile);
        }

        int? delayMs = null;
        double? speedMBps = null;
        if (exMap.TryGetValue(profile.IndexId, out var ex))
        {
            if (ex.Delay > 0)
            {
                delayMs = ex.Delay;
            }
            else if (ex.Delay < 0)
            {
                delayMs = 0;
            }

            if (ex.Speed > 0)
            {
                speedMBps = (double)ex.Speed;
            }
        }

        var note = GetTestNote(ex);
        if (CachedSkipReason(profile, customIssue) is { } blocked)
        {
            if (delayMs > 0) delayMs = 0;
            speedMBps = null;
            note = blocked;
        }

        var score = ScoreCalculator.Compute(delayMs, speedMBps, speedWeight);
        var subRemarks = subNameMap.GetValueOrDefault(profile.Subid ?? string.Empty, string.Empty);

        return new ServerDto(
            IndexId: profile.IndexId,
            Remarks: profile.Remarks ?? string.Empty,
            CountryCode: DetectCountryCode(profile.Remarks),
            SubId: profile.Subid ?? string.Empty,
            SubRemarks: subRemarks,
            ProtocolLabel: protocolLabel,
            Encrypted: encrypted,
            IsCustomJson: isCustom,
            DelayMs: delayMs,
            SpeedMBps: speedMBps,
            Score: score,
            IsFavorite: favorites.Contains(profile.IndexId),
            TestNote: note);
    }

    private static string? GetTestNote(ProfileExItem? ex) =>
        ex?.Message is "xvpn:plain-vless" or "xvpn:unsupported" or "xvpn:singbox" or "xvpn:legacy-tls"
            ? ex.Message[5..] : null;

    private static string BuildProtocolLabel(ProfileItem profile)
    {
        if (profile.ConfigType == EConfigType.Custom)
        {
            return "JSON";
        }

        var baseName = profile.ConfigType switch
        {
            EConfigType.VLESS => "VLESS",
            EConfigType.VMess => "VMess",
            EConfigType.Shadowsocks => "SS",
            EConfigType.Trojan => "Trojan",
            EConfigType.Hysteria2 => "Hy2",
            EConfigType.WireGuard => "WG",
            EConfigType.TUIC => "TUIC",
            EConfigType.SOCKS => "SOCKS",
            EConfigType.HTTP => "HTTP",
            _ => profile.ConfigType.ToString(),
        };

        if (profile.StreamSecurity == Global.StreamSecurityReality)
        {
            return $"{baseName} · Reality";
        }

        if (profile.StreamSecurity == Global.StreamSecurity)
        {
            return $"{baseName} · TLS";
        }

        return baseName;
    }

    private Task OnCoreOutputAsync(bool notify, string msg)
    {
        if (!string.IsNullOrWhiteSpace(msg))
        {
            var lines = msg.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var statePort = AppManager.Instance.StatePort;
            foreach (var line in lines)
            {
                var ev = _trafficParser.AddLine(line, statePort);
                if (ev != null)
                {
                    TrafficReceived?.Invoke(ev);
                }
                else if (XrayTrafficParser.IsCoreError(line.Trim()))
                {
                    ReportError("Xray", line);
                }
            }
        }
        return Task.CompletedTask;
    }

    private Task OnSpeedUpdatedAsync(ServerSpeedItem item)
    {
        if (!_connected) return Task.CompletedTask;
        // Xray sends deltas in KiB. Count the samples once, never the UI heartbeat.
        Interlocked.Add(ref _proxyKiB, Math.Max(0, item.ProxyDown) + Math.Max(0, item.ProxyUp));
        Interlocked.Add(ref _directKiB, Math.Max(0, item.DirectDown) + Math.Max(0, item.DirectUp));
        _dlMBps = Math.Max(0, item.ProxyDown / 1024.0);
        _ulMBps = Math.Max(0, item.ProxyUp / 1024.0);
        SpeedTick?.Invoke(_dlMBps, _ulMBps, GetSessionSeconds());
        return Task.CompletedTask;
    }

    private void StartSessionTimer()
    {
        StopSessionTimer();
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var prev = Interlocked.Exchange(ref _sessionTimerCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }

        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            StopSessionTimer();
            return;
        }

        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (_connected)
                    {
                        SpeedTick?.Invoke(_dlMBps, _ulMBps, GetSessionSeconds());
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });
    }

    private void StopSessionTimer()
    {
        StopAutoBest();
        var cts = Interlocked.Exchange(ref _sessionTimerCts, null);
        if (cts == null)
        {
            return;
        }
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private long GetSessionSeconds()
    {
        if (!_connected || _connectedAtUnix <= 0)
        {
            return 0;
        }
        return Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _connectedAtUnix);
    }

    private void UpdateJobProgress(string label, int percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        lock (_jobLock)
        {
            _jobLabel = label;
            _jobPercent = clamped;
        }
        JobProgress?.Invoke(true, label, clamped);
    }

    private async Task EmitSnapshotAsync()
    {
        var handler = SnapshotChanged;
        if (handler == null)
        {
            return;
        }

        var snapshot = await GetSnapshotAsync().ConfigureAwait(false);
        handler.Invoke(snapshot);
    }

    private async Task RefreshEgressAllowlistAsync()
    {
        var subs = await AppManager.Instance.SubItems().ConfigureAwait(false) ?? [];
        var urls = subs
            .SelectMany(s => new[] { s.Url?.Trim() ?? string.Empty }
                .Concat((s.MoreUrl?.Trim() ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            .Where(u => !string.IsNullOrEmpty(u));
        EgressGuard.SetAllowedSubscriptionUrls(urls);
    }

    private Dictionary<string, string> GetOverridesCopy()
    {
        lock (_meta)
        {
            return new Dictionary<string, string>(_meta.CustomOverrides, StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task LoadMetaAsync()
    {
        if (string.IsNullOrEmpty(_metaPath) || !File.Exists(_metaPath))
        {
            _meta = new XvpnMeta();
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_metaPath).ConfigureAwait(false);
            var loaded = JsonSerializer.Deserialize<XvpnMeta>(json, XvpnJson.CamelCase);
            _meta = loaded ?? new XvpnMeta();
            _meta.Favorites = new HashSet<string>(_meta.Favorites ?? [], StringComparer.Ordinal);
            _meta.CustomOverrides = new Dictionary<string, string>(_meta.CustomOverrides ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            _meta = new XvpnMeta();
        }
    }

    private async Task SaveMetaAsync()
    {
        if (string.IsNullOrEmpty(_metaPath))
        {
            return;
        }

        XvpnMeta snapshot;
        lock (_meta)
        {
            snapshot = new XvpnMeta
            {
                Favorites = new HashSet<string>(_meta.Favorites, StringComparer.Ordinal),
                HideNoTls = _meta.HideNoTls,
                CustomOverrides = new Dictionary<string, string>(_meta.CustomOverrides, StringComparer.OrdinalIgnoreCase),
            };
        }

        var dir = Path.GetDirectoryName(_metaPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(snapshot, XvpnJson.CamelCase);
        await File.WriteAllTextAsync(_metaPath, json).ConfigureAwait(false);
    }

    private int GetLocalProxyPort()
    {
        return _config.Inbound?.FirstOrDefault(t => t.Protocol == nameof(EInboundProtocol.socks))?.LocalPort ?? 10808;
    }

    private void OnCoreExitedUnexpectedly()
    {
        if (_shuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (_shuttingDown || _shutdownCts.IsCancellationRequested)
            {
                return;
            }

            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_shuttingDown || _shutdownCts.IsCancellationRequested || (!_connected && !HasOwnedSystemProxy) || _coreAdapter.IsSessionHealthy)
                {
                    return;
                }

                StopSessionTimer();
                await TryStopCoreAsync().ConfigureAwait(false);

                var proxyClean = await ReleaseOwnedSystemProxyCoreAsync(CancellationToken.None).ConfigureAwait(false);

                _connected = false;
                _connecting = false;
                _connectedAtUnix = 0;
                _dlMBps = 0;
                _ulMBps = 0;

                SpeedTick?.Invoke(0, 0, 0);
                Notify(proxyClean
                    ? "VPN core process exited unexpectedly."
                    : "VPN core process exited unexpectedly; failed to clear System Proxy.");
                await EmitSnapshotAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        });
    }

    public static async Task<bool> ProbeSocks5NoAuthAsync(IPAddress address, int port, int timeoutMs, CancellationToken ct)
    {
        using var tcp = new TcpClient(address.AddressFamily);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(address, port, cts.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();
            ReadOnlyMemory<byte> greeting = new byte[] { 0x05, 0x01, 0x00 };
            await stream.WriteAsync(greeting, cts.Token).ConfigureAwait(false);
            var buf = new byte[2];
            await stream.ReadExactlyAsync(buf.AsMemory(0, 2), cts.Token).ConfigureAwait(false);
            return buf[0] == 0x05 && buf[1] == 0x00;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsLoopbackOrWildcardListenerAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        return address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || IPAddress.IsLoopback(address);
    }

    public readonly record struct TcpListenerEntry(IPAddress LocalAddress, int LocalPort, int OwningPid);

    public static IPAddress? ResolveOwnedProbeAddress(
        int port,
        int? mainPid,
        int? prePid,
        IReadOnlyList<TcpListenerEntry> v4Listeners,
        IReadOnlyList<TcpListenerEntry>? v6Listeners = null)
    {
        if (!mainPid.HasValue && !prePid.HasValue)
        {
            return null;
        }

        bool IsOwned(int pid) => (mainPid.HasValue && pid == mainPid.Value) || (prePid.HasValue && pid == prePid.Value);

        // System Proxy is configured to 127.0.0.1:{port}; only IPv4 loopback/wildcard ownership qualifies.
        var v4OnPort = v4Listeners.Where(e => e.LocalPort == port).ToList();
        var exactV4 = v4OnPort.Where(e => e.LocalAddress.Equals(IPAddress.Loopback)).ToList();
        if (exactV4.Count > 0)
        {
            return exactV4.All(e => IsOwned(e.OwningPid)) ? IPAddress.Loopback : null;
        }

        var wildV4 = v4OnPort.Where(e => e.LocalAddress.Equals(IPAddress.Any)).ToList();
        if (wildV4.Count > 0 && wildV4.All(e => IsOwned(e.OwningPid)))
        {
            return IPAddress.Loopback;
        }

        return null;
    }

    internal static async Task<bool> VerifyOwnedProxyEndpointAsync(int port, CancellationToken ct)
    {
        var mainPid = CoreManager.Instance.MainProcessId;
        var prePid = CoreManager.Instance.PreProcessId;
        if (!mainPid.HasValue && !prePid.HasValue)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            var v4 = GetTcpListenersV4();
            var resolved = ResolveOwnedProbeAddress(port, mainPid, prePid, v4);
            if (resolved == null)
            {
                return false;
            }
        }
        else if (!OwnsUnixListeners([port], mainPid, prePid))
        {
            return false;
        }

        return await ProbeSocks5NoAuthAsync(IPAddress.Loopback, port, 180, ct).ConfigureAwait(false);
    }

    internal static bool OwnsUnixListeners(IReadOnlyCollection<int> ports, int? mainPid, int? prePid)
    {
        if (OperatingSystem.IsLinux()) return LinuxOwnsListeners(ports, mainPid, prePid);
        if (!OperatingSystem.IsMacOS()) return true;
        var pids = string.Join(",", new[] { mainPid, prePid }.Where(id => id > 0));
        if (ports.Count == 0 || pids.Length == 0) return false;
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/sbin/lsof")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "-nP", "-a", "-p", pids, "-i4TCP", "-sTCP:LISTEN", "-Fn" }
            });
            if (process == null) return false;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(2000))
            {
                process.Kill();
                return false;
            }
            var listeners = output.GetAwaiter().GetResult().Split('\n').ToHashSet();
            return process.ExitCode == 0 && ports.All(port => listeners.Contains($"n127.0.0.1:{port}"));
        }
        catch { return false; }
    }

    // Match Linux TCP listener inodes against open sockets in the child processes.
    // A successful SOCKS handshake alone could come from a different local proxy.
    internal static bool LinuxOwnsListeners(IReadOnlyCollection<int> ports, int? mainPid, int? prePid)
    {
        if (ports.Count == 0) return false;
        try
        {
            var sockets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pid in new[] { mainPid, prePid })
            {
                if (pid is not > 0) continue;
                foreach (var fd in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
                {
                    var target = new FileInfo(fd).LinkTarget;
                    if (target?.StartsWith("socket:[", StringComparison.Ordinal) == true && target.EndsWith(']'))
                        sockets.Add(target[8..^1]);
                }
            }

            if (sockets.Count == 0) return false;
            var expected = ports.ToHashSet();
            var verified = new HashSet<int>();
            foreach (var row in File.ReadLines("/proc/self/net/tcp"))
            {
                var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 10 || fields[3] != "0A") continue; // TCP_LISTEN
                var address = fields[1];
                if (!address.StartsWith("0100007F:", StringComparison.Ordinal)) continue;
                if (!int.TryParse(address.AsSpan(9), System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out var port)
                    || !expected.Contains(port)) continue;
                if (!sockets.Contains(fields[9])) return false;
                verified.Add(port);
            }
            return verified.SetEquals(expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The process may have exited or procfs may be restricted. Never guess ownership.
            return false;
        }
    }

    private const int AF_INET = 2;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    private static List<TcpListenerEntry> GetTcpListenersV4()
    {
        var result = new List<TcpListenerEntry>();
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, true, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
        if (size <= 0)
        {
            return result;
        }

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var ret = GetExtendedTcpTable(buffer, ref size, true, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if (ret != 0)
            {
                return result;
            }

            var rowCount = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, sizeof(int));
            var rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
            for (var i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                var localPort = (int)(((row.localPort & 0xFF) << 8) | ((row.localPort >> 8) & 0xFF));
                var localIp = new IPAddress(row.localAddr);
                result.Add(new TcpListenerEntry(localIp, localPort, unchecked((int)row.owningPid)));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    private static bool IsTcpPortListening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(ep => ep.Port == port);
        }
        catch
        {
            return false;
        }
    }
}
