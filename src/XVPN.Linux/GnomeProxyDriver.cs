using System.Diagnostics;
using System.Globalization;
using ServiceLib.Enums;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Models.Configs;

namespace XVPN.Linux;

/// <summary>Own only a GNOME proxy enabled from an inactive desktop configuration.</summary>
internal sealed class GnomeProxyDriver : ISysProxyDriver
{
    private const string Tool = "/usr/bin/gsettings";
    private const string Mode = "org.gnome.system.proxy.mode";
    private const string Auth = "org.gnome.system.proxy.http.use-authentication";
    private const string Disabled = "'none'";
    private const string Manual = "'manual'";
    private static readonly string[] Protocols = ["http", "https", "ftp", "socks"];
    private readonly Func<string, string?, string> _setting;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _before = new();
    private readonly Dictionary<string, string> _expected = new();
    private AppliedProxyStamp? _stamp;
    private bool _activationAttempted;

    public static bool IsSupported => OperatingSystem.IsLinux() && File.Exists(Tool)
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))
        && (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "")
            .Split(':').Contains("GNOME", StringComparer.OrdinalIgnoreCase);

    public GnomeProxyDriver() : this(RunSettings) { }

    private GnomeProxyDriver(Func<string, string?, string> setting) => _setting = setting;

    private static string RunSettings(string path, string? value)
    {
        if (!IsSupported) throw new InvalidOperationException("GNOME session unavailable.");
        var dot = path.LastIndexOf('.');
        var start = new ProcessStartInfo(Tool)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { value == null ? "get" : "set", path[..dot], path[(dot + 1)..] }
        };
        if (value != null) start.ArgumentList.Add(value);
        using var process = Process.Start(start) ?? throw new IOException("Cannot run gsettings.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(1500))
        {
            process.Kill();
            throw new TimeoutException("Timed out waiting for GNOME proxy settings.");
        }
        // dconf may report a failed write on stderr even when gsettings returns zero.
        if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(error.GetAwaiter().GetResult()))
            throw new IOException("GNOME proxy settings unavailable.");
        return output.GetAwaiter().GetResult().Trim();
    }

    private string Read(string path) => _setting(path, null);

    private void Write(string path, string value)
    {
        _setting(path, value);
        if (Read(path) != value) throw new IOException("GNOME proxy update was not applied.");
    }

    private bool Matches() => Read(Mode) == Manual && Read(Auth) == "false"
        && _expected.All(pair => Read(pair.Key) == pair.Value);

    public bool TryGetCurrentState(out EffectiveSysProxyState state)
    {
        lock (_gate)
        {
            state = new(false, "", "", "");
            try
            {
                if (_stamp == null) return Read(Mode) == Disabled;
                if (!Matches()) return false;
                state = new(true, _stamp.ProxyServer, "", "");
                return true;
            }
            catch { return false; }
        }
    }

    public Task<SysProxyApplyResult> ApplyAsync(Config config, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(Apply(config, ct));
    }

    private SysProxyApplyResult Apply(Config config, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var port = config.Inbound?.FirstOrDefault(i => i.Protocol == "socks")?.LocalPort ?? 0;
        if (_stamp != null || port is < 1 or > 65535 ||
            config.SystemProxyItem?.SysProxyType != ESysProxyType.ForcedChange)
            return new(false, null, null);
        try
        {
            // Leave bypass rules, PAC URLs and credentials untouched.
            if (Read(Mode) != Disabled || Read(Auth) != "false") return new(false, null, null);
            _stamp = new(ESysProxyType.ForcedChange, $"127.0.0.1:{port}", "", "");
            foreach (var protocol in Protocols)
            {
                var prefix = "org.gnome.system.proxy." + protocol;
                _expected[prefix + ".host"] = "'127.0.0.1'";
                _expected[prefix + ".port"] = port.ToString(CultureInfo.InvariantCulture);
            }
            foreach (var (path, target) in _expected)
            {
                ct.ThrowIfCancellationRequested();
                if (Read(Mode) != Disabled) throw new IOException("Proxy changed during setup.");
                var original = Read(path);
                if (original == target) continue;
                _before.Add(path, original);
                Write(path, target);
            }
            ct.ThrowIfCancellationRequested();
            if (Read(Mode) != Disabled || Read(Auth) != "false" ||
                !_expected.All(pair => Read(pair.Key) == pair.Value))
                throw new IOException("Proxy changed during setup.");
            _activationAttempted = true;
            Write(Mode, Manual);
            if (!Matches()) throw new IOException("Proxy changed during setup.");
            return new(true, _stamp, null);
        }
        catch
        {
            if (_stamp != null) Restore();
            return new(false, null, _stamp);
        }
    }

    public Task<SysProxyReleaseResult> ReleaseOwnedAsync(Config config, AppliedProxyStamp ownedStamp,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_stamp, ownedStamp)) return Task.FromResult(new SysProxyReleaseResult(true, true));
            return Task.FromResult(Restore());
        }
    }

    private SysProxyReleaseResult Restore()
    {
        try
        {
            var skipped = false;
            if (_activationAttempted && Read(Mode) == Manual)
            {
                if (Matches()) Write(Mode, Disabled);
                else
                {
                    // A mixed configuration may still depend on our listener. Keep the
                    // ownership stamp for a retry, but never disable someone else's proxy.
                    foreach (var protocol in Protocols)
                    {
                        var key = "org.gnome.system.proxy." + protocol;
                        if (Read(key + ".host") == _expected[key + ".host"] &&
                            Read(key + ".port") == _expected[key + ".port"])
                            return new(false, true);
                    }
                }
            }
            foreach (var (path, original) in _before)
            {
                if (Read(Mode) != Disabled || Read(path) != _expected[path]) skipped = true;
                else Write(path, original);
            }
            _activationAttempted = false;
            _before.Clear();
            _expected.Clear();
            _stamp = null;
            return new(true, skipped);
        }
        catch { return new(false, false); }
    }

    // Exercise the state machine without starting gsettings or writing to a live desktop.
    internal static void SelfTest()
    {
        var values = new Dictionary<string, string> { [Mode] = Disabled, [Auth] = "false" };
        foreach (var protocol in Protocols)
        {
            values["org.gnome.system.proxy." + protocol + ".host"] = "'old.example'";
            values["org.gnome.system.proxy." + protocol + ".port"] = "8080";
        }
        var original = values.ToArray();
        string? fail = null;
        var driver = new GnomeProxyDriver((key, value) =>
        {
            if (value == null) return values[key];
            if (fail == key) throw new IOException();
            return values[key] = value;
        });
        var config = new Config
        {
            Inbound = [new() { Protocol = "socks", LocalPort = 10808 }],
            SystemProxyItem = new() { SysProxyType = ESysProxyType.ForcedChange }
        };
        void Check(bool valid)
        {
            if (!valid) throw new InvalidOperationException("GNOME proxy self-test failed.");
        }
        SysProxyApplyResult ApplyFake() => driver.ApplyAsync(config).GetAwaiter().GetResult();
        SysProxyReleaseResult RestoreFake(AppliedProxyStamp stamp) =>
            driver.ReleaseOwnedAsync(config, stamp).GetAwaiter().GetResult();
        values[Mode] = "'auto'";
        Check(!ApplyFake().Success && values[Mode] == "'auto'");
        values[Mode] = Disabled;
        fail = "org.gnome.system.proxy.https.port";
        Check(!ApplyFake().Success && original.All(p => values[p.Key] == p.Value));
        fail = null;
        var applied = ApplyFake();
        Check(applied.Success && driver.TryGetCurrentState(out var state) &&
            SysProxyHandler.MatchesStamp(state, applied.AppliedStamp!));
        Check(RestoreFake(applied.AppliedStamp!).Success && original.All(p => values[p.Key] == p.Value));
        applied = ApplyFake();
        values[Mode] = "'auto'";
        Check(RestoreFake(applied.AppliedStamp!).SkippedExternalModification && values[Mode] == "'auto'");
    }
}
