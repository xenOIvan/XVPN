namespace XVPN.Core;

public static class ScoreCalculator
{
    public static int Compute(int? delayMs, double? speedMBps, int speedWeight = 55)
    {
        if (delayMs is null)
        {
            return -1;
        }

        if (delayMs <= 0)
        {
            return 0;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(speedWeight);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(speedWeight, 100);
        var latScore = Math.Clamp(100.0 * (1.0 - (delayMs.Value - 25.0) / 225.0), 0.0, 100.0);
        var spdScore = speedMBps is > 0
            ? Math.Clamp(100.0 * (speedMBps.Value / 30.0), 0.0, 100.0)
            : latScore * 0.55;

        var weight = speedWeight / 100.0;
        return Math.Clamp((int)Math.Round(weight * spdScore + (1 - weight) * latScore), 1, 99);
    }
}
