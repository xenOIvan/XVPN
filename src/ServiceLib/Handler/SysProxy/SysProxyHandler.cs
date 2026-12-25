namespace ServiceLib.Handler.SysProxy;

public sealed record EffectiveSysProxyState(
    bool ProxyEnabled,
    string ProxyServer,
    string ProxyOverride,
    string AutoConfigUrl,
    bool AutoDetect = false);

public sealed record AppliedProxyStamp(
    ESysProxyType Mode,
    string ProxyServer,
    string ProxyOverride,
    string AutoConfigUrl,
    bool RestoreAutoDetect = false,
    bool Unverified = false);

public readonly record struct SysProxyApplyResult(
    bool Success,
    AppliedProxyStamp? AppliedStamp,
    AppliedProxyStamp? ResidualDirtyStamp);

public readonly record struct SysProxyReleaseResult(
    bool Success,
    bool SkippedExternalModification);

public interface ISysProxyDriver
{
    Task<SysProxyApplyResult> ApplyAsync(Config config, CancellationToken ct = default);
    Task<SysProxyReleaseResult> ReleaseOwnedAsync(Config config, AppliedProxyStamp ownedStamp, CancellationToken ct = default);
    bool TryGetCurrentState(out EffectiveSysProxyState state);
}

public static class SysProxyHandler
{
    private static readonly string _tag = "SysProxyHandler";
    private static readonly Lazy<PacManager> _pacManager = new(() => new PacManager());

    public static async Task<bool> UpdateSysProxy(Config config, bool forceDisable)
    {
        var type = config.SystemProxyItem.SysProxyType;

        if (forceDisable && type != ESysProxyType.Unchanged)
        {
            type = ESysProxyType.ForcedClear;
        }

        var succeeded = true;
        try
        {
            var port = ResolveSocksPort(config);
            if (port <= 0)
            {
                return false;
            }

            switch (type)
            {
                case ESysProxyType.ForcedChange when Utils.IsWindows():
                    var (strProxy, strExceptions) = GetWindowsProxyString(config, port);
                    succeeded = ProxySettingWindows.SetProxy(strProxy, strExceptions, 2);
                    break;

                case ESysProxyType.ForcedChange when Utils.IsLinux():
                    var exceptions = SanitizeExceptions(config);
                    await ProxySettingLinux.SetProxy(Global.Loopback, port, exceptions);
                    break;

                case ESysProxyType.ForcedChange when Utils.IsMacOS():
                    var exceptions2 = SanitizeExceptions(config);
                    await ProxySettingOSX.SetProxy(Global.Loopback, port, exceptions2);
                    break;

                case ESysProxyType.ForcedClear when Utils.IsWindows():
                    succeeded = ProxySettingWindows.UnsetProxy();
                    break;

                case ESysProxyType.ForcedClear when Utils.IsLinux():
                    await ProxySettingLinux.UnsetProxy();
                    break;

                case ESysProxyType.ForcedClear when Utils.IsMacOS():
                    await ProxySettingOSX.UnsetProxy();
                    break;

                case ESysProxyType.Pac when Utils.IsWindows():
                    var (pacOk, _) = await SetWindowsProxyPacAsync(port);
                    succeeded = pacOk;
                    if (!pacOk)
                    {
                        StopPacIfCreated();
                    }
                    break;
            }

            if (type != ESysProxyType.Pac && Utils.IsWindows())
            {
                StopPacIfCreated();
            }

            return succeeded;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return false;
        }
    }

    internal static int ResolveSocksPort(Config config)
    {
        var configured = config.Inbound?.FirstOrDefault(t => t.Protocol == nameof(EInboundProtocol.socks))?.LocalPort ?? 0;
        if (configured > 0)
        {
            return configured;
        }

        return AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
    }

    internal static (string strProxy, string strExceptions) GetWindowsProxyString(Config config, int port)
    {
        var strExceptions = (config.SystemProxyItem.SystemProxyExceptions ?? string.Empty).Replace(" ", "");
        if (config.SystemProxyItem.NotProxyLocalAddress)
        {
            strExceptions = $"<local>;{strExceptions}";
        }

        var strProxy = string.Empty;
        if (config.SystemProxyItem.SystemProxyAdvancedProtocol.IsNullOrEmpty())
        {
            strProxy = $"{Global.Loopback}:{port}";
        }
        else
        {
            strProxy = config.SystemProxyItem.SystemProxyAdvancedProtocol
                .Replace("{ip}", Global.Loopback)
                .Replace("{http_port}", port.ToString())
                .Replace("{socks_port}", port.ToString());
        }

        return (strProxy, strExceptions);
    }

    internal static void StopPacIfCreated()
    {
        if (_pacManager.IsValueCreated)
        {
            _pacManager.Value.Stop();
        }
    }

    public static bool MatchesStamp(EffectiveSysProxyState current, AppliedProxyStamp stamp)
    {
        if (current.AutoDetect) return false;
        return stamp.Mode switch
        {
            ESysProxyType.ForcedChange => current.ProxyEnabled
                && string.IsNullOrEmpty(current.AutoConfigUrl)
                && EqualsTrimmedIgnoreCase(current.ProxyServer, stamp.ProxyServer)
                && EqualsTrimmedIgnoreCase(current.ProxyOverride, stamp.ProxyOverride),
            ESysProxyType.Pac => !current.ProxyEnabled
                && !string.IsNullOrEmpty(stamp.AutoConfigUrl)
                && EqualsTrimmedIgnoreCase(current.AutoConfigUrl, stamp.AutoConfigUrl),
            _ => false,
        };
    }

    internal static bool PointsToTargetEndpoint(EffectiveSysProxyState current, AppliedProxyStamp stamp)
    {
        return stamp.Mode switch
        {
            ESysProxyType.ForcedChange => current.ProxyEnabled
                && !string.IsNullOrEmpty(stamp.ProxyServer)
                && EqualsTrimmedIgnoreCase(current.ProxyServer, stamp.ProxyServer),
            ESysProxyType.Pac => !string.IsNullOrEmpty(stamp.AutoConfigUrl)
                && EqualsTrimmedIgnoreCase(current.AutoConfigUrl, stamp.AutoConfigUrl),
            _ => false,
        };
    }

    private static bool EqualsTrimmedIgnoreCase(string? left, string? right)
    {
        return string.Equals(
            (left ?? string.Empty).Trim(),
            (right ?? string.Empty).Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeExceptions(Config config)
    {
        var exceptions = config.SystemProxyItem.SystemProxyExceptions;
        if (exceptions.IsNullOrEmpty())
        {
            return string.Empty;
        }

        var items = exceptions
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Replace(" ", string.Empty))
            .Where(item => item.Length > 0);

        return string.Join(',', items);
    }

    [SupportedOSPlatform("windows")]
    internal static async Task<(bool Success, string PacUrl)> SetWindowsProxyPacAsync(int port)
    {
        var portPac = AppManager.Instance.GetLocalPort(EInboundProtocol.pac);
        await _pacManager.Value.StartAsync(port, portPac);
        var strProxy = $"{Global.HttpProtocol}{Global.Loopback}:{portPac}/pac?t={DateTime.Now.Ticks}";
        var ok = ProxySettingWindows.SetProxy(strProxy, "", 4);
        return (ok, strProxy);
    }
}

public sealed class SystemSysProxyDriver : ISysProxyDriver
{
    public static readonly SystemSysProxyDriver Instance = new();

    internal delegate bool ReadLan(out EffectiveSysProxyState state);
    private readonly ReadLan _read;
    private readonly Func<string, string, bool> _apply;
    private readonly Func<bool, bool> _clear;

    private SystemSysProxyDriver() : this(
        ReadWindows,
        (server, bypass) => OperatingSystem.IsWindows() && ProxySettingWindows.SetProxy(server, bypass, 2),
        autoDetect => OperatingSystem.IsWindows() && ProxySettingWindows.UnsetProxy(autoDetect)) { }

    private static bool ReadWindows(out EffectiveSysProxyState state)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ProxySettingWindows.TryQueryLanProxy(out state);
    }

    internal SystemSysProxyDriver(ReadLan read, Func<string, string, bool> apply, Func<bool, bool> clear)
    {
        _read = read;
        _apply = apply;
        _clear = clear;
    }

    public bool TryGetCurrentState(out EffectiveSysProxyState state)
    {
        if (OperatingSystem.IsWindows()) return _read(out state);
        state = new(false, string.Empty, string.Empty, string.Empty);
        return false;
    }

    public async Task<SysProxyApplyResult> ApplyAsync(Config config, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var mode = config.SystemProxyItem?.SysProxyType ?? ESysProxyType.ForcedClear;
        if (mode is not (ESysProxyType.ForcedChange or ESysProxyType.Pac))
        {
            return new SysProxyApplyResult(false, null, null);
        }

        var port = SysProxyHandler.ResolveSocksPort(config);
        if (port <= 0)
        {
            return new SysProxyApplyResult(false, null, null);
        }

        if (!OperatingSystem.IsWindows())
        {
            var nonWinOk = await SysProxyHandler.UpdateSysProxy(config, forceDisable: false).ConfigureAwait(false);
            return nonWinOk
                ? new SysProxyApplyResult(true, new AppliedProxyStamp(mode, $"{Global.Loopback}:{port}", string.Empty, string.Empty), null)
                : new SysProxyApplyResult(false, null, null);
        }

        // An external active proxy or an unknown baseline is never ours to replace.
        if (!_read(out var before) || before.ProxyEnabled || !string.IsNullOrEmpty(before.AutoConfigUrl))
            return new(false, null, null);
        ct.ThrowIfCancellationRequested();
        AppliedProxyStamp targetStamp;
        bool setOk;
        try
        {
            if (mode == ESysProxyType.ForcedChange)
            {
                var (strProxy, strExceptions) = SysProxyHandler.GetWindowsProxyString(config, port);
                targetStamp = new AppliedProxyStamp(ESysProxyType.ForcedChange, strProxy, strExceptions, string.Empty);
                setOk = _apply(strProxy, strExceptions);
            }
            else
            {
                var (pacOk, pacUrl) = await SysProxyHandler.SetWindowsProxyPacAsync(port).ConfigureAwait(false);
                targetStamp = new AppliedProxyStamp(ESysProxyType.Pac, string.Empty, string.Empty, pacUrl);
                setOk = pacOk;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("SystemSysProxyDriver.Apply", ex);
            SysProxyHandler.StopPacIfCreated();
            return new SysProxyApplyResult(false, null, null);
        }

        targetStamp = targetStamp with { RestoreAutoDetect = before.AutoDetect };
        if (!_read(out var after))
            return new(false, null, targetStamp with { Unverified = true });
        if (setOk && SysProxyHandler.MatchesStamp(after, targetStamp))
        {
            if (mode != ESysProxyType.Pac)
            {
                SysProxyHandler.StopPacIfCreated();
            }
            return new SysProxyApplyResult(true, targetStamp, null);
        }

        if (mode == ESysProxyType.Pac)
        {
            SysProxyHandler.StopPacIfCreated();
        }

        // Retain cleanup responsibility until a fresh read confirms the result.
        return new(false, null, SysProxyHandler.PointsToTargetEndpoint(after, targetStamp) ? targetStamp with { Unverified = true } : null);
    }

    public Task<SysProxyReleaseResult> ReleaseOwnedAsync(Config config, AppliedProxyStamp ownedStamp, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ReleaseNonWindowsAsync(config);
        }

        if (!_read(out var current))
            return Task.FromResult(new SysProxyReleaseResult(false, false));

        if (!current.ProxyEnabled && string.IsNullOrEmpty(current.AutoConfigUrl))
        {
            SysProxyHandler.StopPacIfCreated();
            return Task.FromResult(new SysProxyReleaseResult(
                current.AutoDetect == ownedStamp.RestoreAutoDetect, SkippedExternalModification: false));
        }

        if (!SysProxyHandler.MatchesStamp(current, ownedStamp))
        {
            if (ownedStamp.Unverified && SysProxyHandler.PointsToTargetEndpoint(current, ownedStamp))
                return Task.FromResult(new SysProxyReleaseResult(false, false));
            SysProxyHandler.StopPacIfCreated();
            return Task.FromResult(new SysProxyReleaseResult(true, SkippedExternalModification: true));
        }

        var unsetOk = _clear(ownedStamp.RestoreAutoDetect);
        var cleared = unsetOk && _read(out var after) && !after.ProxyEnabled
            && string.IsNullOrEmpty(after.AutoConfigUrl) && after.AutoDetect == ownedStamp.RestoreAutoDetect;
        if (cleared) SysProxyHandler.StopPacIfCreated();
        return Task.FromResult(new SysProxyReleaseResult(cleared, false));
    }

    private static async Task<SysProxyReleaseResult> ReleaseNonWindowsAsync(Config config)
    {
        var ok = await SysProxyHandler.UpdateSysProxy(config, forceDisable: true).ConfigureAwait(false);
        return new SysProxyReleaseResult(ok, SkippedExternalModification: false);
    }


}
