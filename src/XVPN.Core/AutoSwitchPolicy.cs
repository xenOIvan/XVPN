using ServiceLib.Models.Entities;

namespace XVPN.Core;

// Per-session evidence, serialized by the controller's job lock.
internal sealed class AutoSwitchPolicy
{
    internal static readonly TimeSpan ConfirmationDelay = TimeSpan.FromSeconds(30);
    private string? _poorServer;
    private long _poorSince;

    internal static bool Poor(int delay) => delay is <= 0 or >= 350;

    internal void Reset() => _poorServer = null;

    internal bool Observe(string active, int delay, long nowMs)
    {
        if (!Poor(delay))
        {
            Reset();
            return false;
        }
        if (_poorServer != active)
        {
            _poorServer = active;
            _poorSince = nowMs;
            return false;
        }
        return nowMs - _poorSince >= ConfirmationDelay.TotalMilliseconds;
    }

    internal string? Choose(IReadOnlyDictionary<string, ProfileExItem> results,
        IReadOnlyDictionary<string, int> measured, string? active, XvpnTestOptions options, long nowMs)
    {
        if (string.IsNullOrEmpty(active) || !measured.TryGetValue(active, out var delay) ||
            !results.TryGetValue(active, out var current) || !Fresh(current, delay))
        {
            Reset();
            return null;
        }
        if (!Observe(active, delay, nowMs)) return null;

        var limit = options.MaxDelay is > 0 and < 200 ? options.MaxDelay : 200;
        var eligible = results.Values.Where(r => r.IndexId != active &&
            measured.TryGetValue(r.IndexId, out var ms) && Fresh(r, ms));
        var target = XvpnController.BestMeasuredServer(eligible, measured, null, options with { MaxDelay = limit });
        if (target == null) return null;
        int Score(ProfileExItem row) => ScoreCalculator.Compute(row.Delay,
            row.Speed > 0 ? (double)row.Speed : null, options.SpeedWeight);
        if (Score(results[target]) - Score(current) < Math.Max(20, options.MinGain)) return null;
        Reset();
        return target;
    }

    private static bool Fresh(ProfileExItem row, int measured) =>
        row.PreviousResult != true && Math.Max(0, row.Delay) == measured &&
        row.Message is not ("xvpn:unsupported" or "xvpn:singbox" or "xvpn:plain-vless");
}
