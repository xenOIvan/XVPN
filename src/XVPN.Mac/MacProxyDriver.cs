using System.Diagnostics;
using System.Text.RegularExpressions;
using ServiceLib.Enums;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Models.Configs;

namespace XVPN.Mac;

// Scope changes to the active service. Never replace saved credentials, PAC or another proxy.
internal sealed class MacProxyDriver : ISysProxyDriver
{
    private const string NetworkSetup = "/usr/sbin/networksetup";
    private const string Route = "/sbin/route";
    private readonly Func<string, string[], string> run;
    private readonly Lock gate = new();
    private AppliedProxyStamp? stamp;
    private string? service;
    private int port;

    public static bool IsSupported => OperatingSystem.IsMacOS() && File.Exists(NetworkSetup) && File.Exists(Route);
    public MacProxyDriver() : this(Run) { }
    private MacProxyDriver(Func<string, string[], string> runner) => run = runner;

    private static string Run(string tool, string[] args)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["LC_ALL"] = "C";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException();
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(4000))
        {
            child.Kill();
            throw new TimeoutException();
        }
        var result = output.GetAwaiter().GetResult();
        if (child.ExitCode != 0 || !string.IsNullOrWhiteSpace(errors.GetAwaiter().GetResult())
            || result.Contains("** Error", StringComparison.OrdinalIgnoreCase)) throw new IOException();
        return result;
    }

    private string ActiveService()
    {
        var device = Field(run(Route, ["-n", "get", "default"]), "interface");
        if (device.Length == 0) throw new IOException();
        var lines = run(NetworkSetup, ["-listnetworkserviceorder"]).Split('\n');
        for (int i = 1; i < lines.Length; i++)
        {
            if (!lines[i].TrimEnd().EndsWith(", Device: " + device + ")", StringComparison.Ordinal)) continue;
            var match = Regex.Match(lines[i-1], @"^\(\d+\) (.+)$");
            if (match.Success) return match.Groups[1].Value.TrimEnd();
        }
        throw new IOException();
    }

    private static string Field(string output, string name) =>
        output.Split('\n').Select(line => line.Trim()).Single(line => line.StartsWith(name + ":", StringComparison.Ordinal))
            [(name.Length + 1)..].Trim();

    private string Read(string option) => run(NetworkSetup, [option, service!]);
    private string Socks() => Read("-getsocksfirewallproxy");
    private bool SameEndpoint(string text) => Field(text, "Server") == "127.0.0.1" &&
        Field(text, "Port") == port.ToString() && Field(text, "Authenticated Proxy Enabled") == "0";

    public bool TryGetCurrentState(out EffectiveSysProxyState state)
    {
        lock (gate)
        {
            state = new(false, "", "", "");
            try
            {
                if (stamp == null || service != ActiveService()) return false;
                var current = Socks();
                if (Field(current, "Enabled") != "Yes" || !SameEndpoint(current)) return false;
                state = new(true, stamp.ProxyServer, "", "");
                return true;
            }
            catch { return false; }
        }
    }

    public Task<SysProxyApplyResult> ApplyAsync(Config config, CancellationToken ct = default)
    {
        var local = config.Inbound?.FirstOrDefault(i => i.Protocol == "socks")?.LocalPort ?? 0;
        lock (gate) return Task.FromResult(config.SystemProxyItem?.SysProxyType == ESysProxyType.ForcedChange
            ? Apply(local, ct) : new SysProxyApplyResult(false, null, null));
    }

    private SysProxyApplyResult Apply(int local, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (stamp != null || local is < 1 or > 65535) return new(false, null, null);
        try
        {
            service = ActiveService();
            port = local;
            if (Field(Read("-getwebproxy"), "Enabled") != "No"
                || Field(Read("-getsecurewebproxy"), "Enabled") != "No"
                || Field(Read("-getautoproxyurl"), "Enabled") != "No"
                || Field(Read("-getproxyautodiscovery"), "Auto Proxy Discovery") != "Off")
                return new(false, null, null);
            var current = Socks();
            var saved = Field(current, "Server");
            if (Field(current, "Enabled") != "No" || Field(current, "Authenticated Proxy Enabled") != "0"
                || (saved != "" && saved != "127.0.0.1")) return new(false, null, null);
            ct.ThrowIfCancellationRequested();
            stamp = new(ESysProxyType.ForcedChange, $"127.0.0.1:{port}", "", "");
            run(NetworkSetup, ["-setsocksfirewallproxy", service, "127.0.0.1", port.ToString(), "off"]);
            if (!TryGetCurrentState(out _)) throw new IOException();
            return new(true, stamp, null);
        }
        catch
        {
            if (stamp != null) Restore();
            return new(false, null, stamp);
        }
    }

    public Task<SysProxyReleaseResult> ReleaseOwnedAsync(Config config, AppliedProxyStamp ownedStamp,
        CancellationToken ct = default)
    {
        lock (gate) return Task.FromResult(ReferenceEquals(ownedStamp, stamp) ? Restore() : new SysProxyReleaseResult(true, true));
    }

    private SysProxyReleaseResult Restore()
    {
        try
        {
            var current = Socks();
            var skipped = Field(current, "Enabled") != "Yes" || !SameEndpoint(current);
            if (!skipped)
            {
                run(NetworkSetup, ["-setsocksfirewallproxystate", service!, "off"]);
                if (Field(Socks(), "Enabled") != "No") return new(false, false);
            }
            stamp = null;
            return new(true, skipped);
        }
        catch { return new(false, false); }
    }

    internal static void SelfTest()
    {
        var enabled = false;
        var pac = false;
        var host = "";
        var writes = 0;
        var driver = new MacProxyDriver((_, a) =>
        {
            switch (a[0])
            {
                case "-n": return "   interface: en0\n";
                case "-listnetworkserviceorder": return "(1) Work Wi-Fi\n(Hardware Port: Wi-Fi, Device: en0)\n";
                case "-getproxyautodiscovery": return "Auto Proxy Discovery: Off";
                case "-getautoproxyurl" when pac: return "Enabled: Yes";
                case "-getsocksfirewallproxy":
                    return $"Enabled: {(enabled ? "Yes" : "No")}\nServer: {host}\nPort: 1080\nAuthenticated Proxy Enabled: 0";
                case "-setsocksfirewallproxy": writes++; enabled = true; host = a[2]; return "";
                case "-setsocksfirewallproxystate": writes++; enabled = false; return "";
                default: return "Enabled: No";
            }
        });
        if (!driver.Apply(1080, default).Success || !driver.Restore().Success || enabled || writes != 2)
            throw new InvalidOperationException();
        pac = true;
        if (driver.Apply(1080, default).Success || writes != 2) throw new InvalidOperationException();
        pac = false;
        if (!driver.Apply(1080, default).Success) throw new InvalidOperationException();
        host = "other";
        if (!driver.Restore().Success || !enabled || writes != 3) throw new InvalidOperationException();
    }
}
