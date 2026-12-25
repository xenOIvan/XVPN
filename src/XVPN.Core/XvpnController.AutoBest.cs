using ServiceLib.Handler;
using ServiceLib.Manager;
using ServiceLib.Models.Entities;

namespace XVPN.Core;

public sealed partial class XvpnController
{
    internal TimeSpan AutoTestInterval => TimeSpan.FromMinutes(TestOptions.Interval);
    private Timer? _autoTimer;
    private object? _schedule;
    private readonly AutoSwitchPolicy _switchPolicy = new();
    private volatile bool _autoBestEnabled = true;
    private long _nextAutoTestUnixMs;
    private long _manualRevision;
    public long NextAutoTestUnixMs => Interlocked.Read(ref _nextAutoTestUnixMs);

    public async Task SetAutoBestAsync(bool enabled)
    {
        lock (_jobLock)
        {
            if (_shuttingDown || _autoBestEnabled == enabled) return;
            _autoBestEnabled = enabled;
            if (enabled) ScheduleTests();
            else StopAutoBest();
        }
        await EmitSnapshotAsync().ConfigureAwait(false);
    }

    // Only the active session owns a timer. Enabling Auto while offline records intent.
    private void ScheduleTests()
    {
        lock (_jobLock)
        {
            StopAutoBest();
            if (!_autoBestEnabled || !_connected || _disconnectRequested || _connecting || _shuttingDown) return;
            _schedule = new object();
            SetNextTestTime();
            _autoTimer = new Timer(key => _ = RunScheduledAsync(key!), _schedule,
                AutoTestInterval, AutoTestInterval);
        }
    }

    private void SetNextTestTime() =>
        Interlocked.Exchange(ref _nextAutoTestUnixMs, DateTimeOffset.UtcNow.Add(AutoTestInterval).ToUnixTimeMilliseconds());

    private void StopAutoBest()
    {
        lock (_jobLock)
        {
            _schedule = null;
            _switchPolicy.Reset();
            _autoTimer?.Dispose();
            _autoTimer = null;
            Interlocked.Exchange(ref _nextAutoTestUnixMs, 0);
        }
    }

    private async Task RunScheduledAsync(object key)
    {
        // Use the active local SOCKS listener for a small health check. Full speed
        // downloads are reserved for a sustained problem, stale cache or manual scan.
        var revision = Interlocked.Read(ref _manualRevision);
        CancellationToken token;
        string active;
        bool Busy() => _jobActive || _sourceEditInProgress || _retestsInProgress > 0;
        try
        {
            lock (_jobLock)
            {
                if (!ReferenceEquals(key, _schedule) || _sessionTimerCts == null || _shuttingDown) return;
                SetNextTestTime();
                token = _sessionTimerCts.Token;
                active = _config.IndexId;
                if (Busy() || !CanAutoSelect(revision, token) || string.IsNullOrEmpty(active)) return;
            }
            await EmitSnapshotAsync().ConfigureAwait(false);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) await Task.Delay(AutoSwitchPolicy.ConfirmationDelay, token).ConfigureAwait(false);
                lock (_jobLock)
                {
                    if (!ReferenceEquals(key, _schedule) || Busy() || !CanAutoSelect(revision, token) ||
                        active != _config.IndexId) return;
                }
                var delay = await XvpnTestAndScoreService.ProbeLatencyAsync(GetLocalProxyPort(), token).ConfigureAwait(false);
                lock (_jobLock)
                {
                    if (!ReferenceEquals(key, _schedule) || Busy() || !CanAutoSelect(revision, token) ||
                        active != _config.IndexId) return;
                    _switchPolicy.Observe(active, delay, Environment.TickCount64);
                    if (!AutoSwitchPolicy.Poor(delay)) return;
                }
            }
            await RunUpdateTestAndScoreAsync(key, quiet: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_shuttingDown) ReportError("Automatic test", ex.Message, ex);
        }
    }

    private bool CanAutoSelect(long revision, CancellationToken token) =>
        _autoBestEnabled && _connected && !_disconnectRequested && NextAutoTestUnixMs != 0 &&
        !token.IsCancellationRequested && !_shuttingDown && !CleanupPending && !_connecting &&
        revision == Interlocked.Read(ref _manualRevision);

    internal static string? BestMeasuredServer(IEnumerable<ProfileExItem> results,
        IReadOnlyDictionary<string, int> measured, string? active, XvpnTestOptions? options = null)
    {
        options ??= new();
        var eligible = results.Where(r => measured.GetValueOrDefault(r.IndexId) > 0 && r.Delay > 0 &&
                (options.MaxDelay == 0 || r.Delay <= options.MaxDelay) &&
                r.Message is not ("xvpn:unsupported" or "xvpn:singbox" or "xvpn:plain-vless"))
            .Select(r => new
            {
                r.IndexId,
                r.Delay,
                Score = ScoreCalculator.Compute(r.Delay, r.Speed > 0 ? (double)r.Speed : null, options.SpeedWeight)
            })
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.IndexId == active)
            .ThenBy(r => r.Delay)
            .ToList();

        var best = eligible.FirstOrDefault();
        if (best == null) return null;
        var current = eligible.FirstOrDefault(r => r.IndexId == active);
        // A failed or out-of-policy current profile must never block a usable candidate.
        return current != null && best.Score - current.Score < options.MinGain ? active : best.IndexId;
    }

    // Called with the lifecycle lock held. Keep the existing system proxy owned while
    // trying the previous profile if a newly selected automatic candidate cannot start.
    internal async Task<XvpnCoreStartResult> StartWithRecoveryAsync(string? previousId, int port, CancellationToken ct)
    {
        var recoverable = !string.IsNullOrEmpty(previousId) && previousId != _config.IndexId;
        XvpnCoreStartResult result;
        try
        {
            result = await _coreAdapter.StartAndVerifyCoreAsync(_config, port, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (recoverable && ex is not OperationCanceledException)
        {
            result = new(false, "", ex.Message);
        }
        if (!recoverable || (result.Success && _coreAdapter.IsSessionHealthy) || ct.IsCancellationRequested || _shuttingDown)
            return result;

        await _profileWrites.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await AppManager.Instance.GetProfileItem(previousId!).ConfigureAwait(false) == null)
                return result;
            ct.ThrowIfCancellationRequested();
            await ConfigHandler.SetDefaultServerIndex(_config, previousId).ConfigureAwait(false);
        }
        finally { _profileWrites.Release(); }
        ReportError("Automatic switch", "The new server failed to start. Retrying the previous server. " + result.ErrorMessage);
        ct.ThrowIfCancellationRequested();
        return await _coreAdapter.StartAndVerifyCoreAsync(_config, port, ct).ConfigureAwait(false);
    }
}
