namespace XVPN.Core;

public enum ParentHandoffOutcome
{
    Succeeded,
    ChildFailedToInitialize,
    ParentCleanupIncomplete,
    ChildFailedToAcknowledge,
}

public enum ChildTakeoverOutcome
{
    Acquired,
    ParentAborted,
    TimedOut,
}

public static class ElevationHandoffCoordinator
{
    public static bool IsValidHandoffId(string? handoffId)
    {
        return !string.IsNullOrEmpty(handoffId) && Guid.TryParseExact(handoffId, "N", out _);
    }

    public static (string AliveEventName, string AckEventName, string AbortEventName) GetEventNames(string sid, string handoffId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sid);
        ArgumentException.ThrowIfNullOrWhiteSpace(handoffId);
        return (
            $@"Local\XVPN_ElevateAlive_{sid}_{handoffId}",
            $@"Local\XVPN_ElevateAck_{sid}_{handoffId}",
            $@"Local\XVPN_ElevateAbort_{sid}_{handoffId}");
    }

    public static async Task<bool> WaitForChildAliveAsync(
        Func<bool> isAliveSignaled,
        Func<bool> hasChildExited,
        TimeSpan timeout,
        int pollMs = 50)
    {
        ArgumentNullException.ThrowIfNull(isAliveSignaled);
        ArgumentNullException.ThrowIfNull(hasChildExited);

        var delay = Math.Max(5, pollMs);
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (isAliveSignaled())
            {
                return true;
            }

            if (hasChildExited() || DateTimeOffset.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(delay).ConfigureAwait(false);
        }
    }

    public static async Task<bool> WaitForChildAckAsync(
        Func<bool> isAckSignaled,
        Func<bool> hasChildExited,
        TimeSpan timeout,
        int pollMs = 50)
    {
        ArgumentNullException.ThrowIfNull(isAckSignaled);
        ArgumentNullException.ThrowIfNull(hasChildExited);

        var delay = Math.Max(5, pollMs);
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (isAckSignaled())
            {
                return true;
            }

            if (hasChildExited() || DateTimeOffset.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(delay).ConfigureAwait(false);
        }
    }

    public static async Task<ChildTakeoverOutcome> TryAcquireWithAbortAsync(
        Func<bool> tryAcquireOnce,
        Func<bool> isAbortSignaled,
        TimeSpan timeout,
        int pollMs = 100)
    {
        ArgumentNullException.ThrowIfNull(tryAcquireOnce);
        ArgumentNullException.ThrowIfNull(isAbortSignaled);

        var delay = Math.Max(5, pollMs);
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (isAbortSignaled())
            {
                return ChildTakeoverOutcome.ParentAborted;
            }

            if (tryAcquireOnce())
            {
                return ChildTakeoverOutcome.Acquired;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return ChildTakeoverOutcome.TimedOut;
            }

            await Task.Delay(delay).ConfigureAwait(false);
        }
    }
}
