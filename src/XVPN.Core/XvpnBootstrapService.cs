using System.Net;
using ServiceLib.Common;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Entities;
using SQLite;

namespace XVPN.Core;

public static class XvpnBootstrapService
{
    private static readonly string[] _knownPrefixes =
    [
        "domain:",
        "full:",
        "keyword:",
        "regexp:",
        "geosite:",
        "ext:",
    ];

    public static readonly string[] DeniedDnsMarkers =
    [
        "alidns",
        "223.5.5.5",
        "223.6.6.6",
        "119.29.29.29",
        "1.12.12.12",
        "120.53.53.53",
        "114.114.114",
        "114.114.115",
        "180.76.76.76",
        "doh.pub",
        "dot.pub",
        "dns.pub",
        "dnspod",
        "rubyfish.cn",
        "360.cn",
        "onedns.net",
    ];

    public static bool IsDeniedDnsValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (ContainsAny(trimmed, DeniedDnsMarkers))
        {
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            var host = uri.Host.Trim().Trim('[', ']').TrimEnd('.');
            return string.Equals(host, "cn", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".cn", StringComparison.OrdinalIgnoreCase);
        }

        var hostCandidate = trimmed.TrimEnd('.');
        if (hostCandidate.Contains('/'))
        {
            hostCandidate = hostCandidate.Split('/')[0];
        }
        var colon = hostCandidate.IndexOf(':');
        if (colon > 0 && hostCandidate.IndexOf(':', colon + 1) < 0)
        {
            hostCandidate = hostCandidate[..colon];
        }
        return string.Equals(hostCandidate, "cn", StringComparison.OrdinalIgnoreCase)
            || hostCandidate.EndsWith(".cn", StringComparison.OrdinalIgnoreCase);
    }

    public static string PeekRuntimeDirectoryPath()
    {
        // Resolve relative to the application, never to an unrelated shell working directory.
        var root = TryFindRepoRoot(AppContext.BaseDirectory) ?? AppContext.BaseDirectory;
        return Path.Combine(root, "runtime");
    }

    public static string ResolveRuntimeDirectory()
    {
        var runtimeDir = PeekRuntimeDirectoryPath();
        Directory.CreateDirectory(runtimeDir);
        Utils.CustomStartupPath = runtimeDir;
        return runtimeDir;
    }

    public static void SeedConfigOnlyWorkspace(string targetWorkspaceDir, string sourceDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetWorkspaceDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDir);

        var dstGuiConfigs = Path.Combine(targetWorkspaceDir, "guiConfigs");
        var dstBinConfigs = Path.Combine(targetWorkspaceDir, "binConfigs");
        var dstGuiLogs = Path.Combine(targetWorkspaceDir, "guiLogs");

        Directory.CreateDirectory(dstGuiConfigs);
        Directory.CreateDirectory(dstBinConfigs);
        Directory.CreateDirectory(dstGuiLogs);

        var srcGuiConfigs = Path.Combine(sourceDir, "guiConfigs");
        if (!Directory.Exists(srcGuiConfigs))
        {
            return;
        }

        CopySqliteConsistentIfMissing(Path.Combine(srcGuiConfigs, "guiNDB.db"), Path.Combine(dstGuiConfigs, "guiNDB.db"));
        CopyIfMissing(Path.Combine(srcGuiConfigs, "guiNConfig.json"), Path.Combine(dstGuiConfigs, "guiNConfig.json"));
        CopyIfMissing(Path.Combine(srcGuiConfigs, "xvpn-meta.json"), Path.Combine(dstGuiConfigs, "xvpn-meta.json"));

        foreach (var srcFile in Directory.EnumerateFiles(srcGuiConfigs, "*.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(srcFile);
            if (name.StartsWith("configTest", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "guiNConfig.json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "xvpn-meta.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            CopyIfMissing(srcFile, Path.Combine(dstGuiConfigs, name));
        }
    }

    public static void EnsureRuntimeSeeded(string runtimeDir, string? legacySourceDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeDir);

        var dstBinXray = Path.Combine(runtimeDir, "bin", "xray");
        var dstBin = Path.Combine(runtimeDir, "bin");
        var dstGuiConfigs = Path.Combine(runtimeDir, "guiConfigs");
        var dstBinConfigs = Path.Combine(runtimeDir, "binConfigs");
        var dstGuiLogs = Path.Combine(runtimeDir, "guiLogs");

        Directory.CreateDirectory(dstBinXray);
        Directory.CreateDirectory(dstBin);
        Directory.CreateDirectory(dstGuiConfigs);
        Directory.CreateDirectory(dstBinConfigs);
        Directory.CreateDirectory(dstGuiLogs);

        // A fresh checkout starts empty. Import only from a source explicitly passed by the caller.
        if (string.IsNullOrWhiteSpace(legacySourceDir)) return;
        var sourceDir = legacySourceDir;
        var xray = Utils.GetExeName("xray");

        // An established runtime is self-contained. Avoid probing or enumerating the
        // old installation on each launch, especially when it lives on a mapped drive.
        if (File.Exists(Path.Combine(dstGuiConfigs, "guiNDB.db")) &&
            File.Exists(Path.Combine(dstGuiConfigs, "guiNConfig.json")) &&
            File.Exists(Path.Combine(dstBinXray, xray)) &&
            (!OperatingSystem.IsWindows() || File.Exists(Path.Combine(dstBinXray, "wintun.dll"))) &&
            File.Exists(Path.Combine(dstBin, "geoip.dat")) &&
            File.Exists(Path.Combine(dstBin, "geosite.dat"))) return;

        if (!Directory.Exists(sourceDir))
        {
            return;
        }

        CopyIfMissing(Path.Combine(sourceDir, "bin", "xray", xray), Path.Combine(dstBinXray, xray));
        if (OperatingSystem.IsWindows())
            CopyIfMissing(Path.Combine(sourceDir, "bin", "xray", "wintun.dll"), Path.Combine(dstBinXray, "wintun.dll"));
        CopyIfMissing(Path.Combine(sourceDir, "bin", "geoip.dat"), Path.Combine(dstBin, "geoip.dat"));
        CopyIfMissing(Path.Combine(sourceDir, "bin", "geosite.dat"), Path.Combine(dstBin, "geosite.dat"));

        var srcGuiConfigs = Path.Combine(sourceDir, "guiConfigs");
        if (Directory.Exists(srcGuiConfigs))
        {
            CopySqliteConsistentIfMissing(Path.Combine(srcGuiConfigs, "guiNDB.db"), Path.Combine(dstGuiConfigs, "guiNDB.db"));
            CopyIfMissing(Path.Combine(srcGuiConfigs, "guiNConfig.json"), Path.Combine(dstGuiConfigs, "guiNConfig.json"));

            foreach (var srcFile in Directory.EnumerateFiles(srcGuiConfigs, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(srcFile);
                if (name.StartsWith("configTest", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "guiNConfig.json", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "xvpn-meta.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                CopyIfMissing(srcFile, Path.Combine(dstGuiConfigs, name));
            }
        }
    }

    public static bool RepairRulesItem(RulesItem rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var changed = false;

        var domains = rule.Domain != null ? new List<string>(rule.Domain) : new List<string>();
        var ips = rule.Ip != null ? new List<string>(rule.Ip) : new List<string>();
        var processes = rule.Process != null ? new List<string>(rule.Process) : new List<string>();

        if (processes.Count > 0)
        {
            var keptProcesses = new List<string>(processes.Count);
            foreach (var raw in processes)
            {
                var trimmed = raw?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(trimmed))
                {
                    changed = true;
                    continue;
                }

                if (IsMisplacedDomainInProcess(trimmed))
                {
                    domains.Add(trimmed);
                    changed = true;
                }
                else
                {
                    keptProcesses.Add(trimmed);
                }
            }

            var dedupProcesses = Deduplicate(keptProcesses, out var procDedupChanged);
            if (procDedupChanged || dedupProcesses.Count != (rule.Process?.Count ?? 0))
            {
                changed = true;
            }
            rule.Process = dedupProcesses.Count > 0 ? dedupProcesses : (rule.Process != null ? [] : null);
        }

        if (domains.Count > 0)
        {
            var fixedDomains = new List<string>(domains.Count);
            foreach (var raw in domains)
            {
                var trimmed = raw?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(trimmed))
                {
                    changed = true;
                    continue;
                }

                if (trimmed.StartsWith('#'))
                {
                    fixedDomains.Add(trimmed);
                    continue;
                }

                var candidate = StripHttpScheme(trimmed, out var stripped);
                if (stripped)
                {
                    changed = true;
                }

                if (IsIpOrCidrLiteral(candidate))
                {
                    ips.Add(candidate);
                    changed = true;
                    continue;
                }

                var normalized = NormalizeDomainToken(candidate);
                if (!string.Equals(normalized, raw, StringComparison.Ordinal))
                {
                    changed = true;
                }
                fixedDomains.Add(normalized);
            }

            var dedupDomains = Deduplicate(fixedDomains, out var domDedupChanged);
            if (domDedupChanged)
            {
                changed = true;
            }
            rule.Domain = dedupDomains.Count > 0 ? dedupDomains : (rule.Domain != null ? [] : null);
        }

        if (ips.Count > 0)
        {
            var cleanedIps = ips
                .Select(x => x?.Trim() ?? string.Empty)
                .Where(x => !string.IsNullOrEmpty(x))
                .ToList();
            if (cleanedIps.Count != ips.Count)
            {
                changed = true;
            }
            var dedupIps = Deduplicate(cleanedIps, out var ipDedupChanged);
            if (ipDedupChanged)
            {
                changed = true;
            }
            rule.Ip = dedupIps.Count > 0 ? dedupIps : (rule.Ip != null ? [] : null);
        }

        return changed;
    }

    public static bool RepairRuleList(List<RulesItem> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var anyChanged = false;
        foreach (var rule in rules)
        {
            if (RepairRulesItem(rule))
            {
                anyChanged = true;
            }
        }
        return anyChanged;
    }

    public static bool ContainsDeniedDnsToken(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        if (IsDeniedDnsValue(rawValue))
        {
            return true;
        }

        var tokens = rawValue.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (IsDeniedDnsValue(token))
            {
                return true;
            }
        }
        return false;
    }

    public static bool SanitizeConfigObject(Config config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var changed = false;

        if (config.SimpleDNSItem == null)
        {
            config.SimpleDNSItem = new SimpleDNSItem();
            changed = true;
        }
        if (config.GuiItem == null)
        {
            config.GuiItem = new GUIItem();
            changed = true;
        }
        if (config.CoreBasicItem == null)
        {
            config.CoreBasicItem = new CoreBasicItem { Loglevel = "warning" };
            changed = true;
        }

        // Home consumes access events on stdout. Never carry over v2rayN's file logging.
        if (config.CoreBasicItem.LogEnabled)
        {
            config.CoreBasicItem.LogEnabled = false;
            changed = true;
        }

        var dns = config.SimpleDNSItem;
        if (string.IsNullOrWhiteSpace(dns.DirectDNS) || ContainsDeniedDnsToken(dns.DirectDNS))
        {
            if (!string.Equals(dns.DirectDNS, "localhost", StringComparison.Ordinal))
            {
                dns.DirectDNS = "localhost";
                changed = true;
            }
        }

        if (string.IsNullOrWhiteSpace(dns.BootstrapDNS) || ContainsDeniedDnsToken(dns.BootstrapDNS))
        {
            if (!string.Equals(dns.BootstrapDNS, "1.1.1.1", StringComparison.Ordinal))
            {
                dns.BootstrapDNS = "1.1.1.1";
                changed = true;
            }
        }

        if (string.IsNullOrWhiteSpace(dns.RemoteDNS) || ContainsDeniedDnsToken(dns.RemoteDNS))
        {
            const string safeRemote = "https://cloudflare-dns.com/dns-query";
            if (!string.Equals(dns.RemoteDNS, safeRemote, StringComparison.Ordinal))
            {
                dns.RemoteDNS = safeRemote;
                changed = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(dns.Hosts))
        {
            var originalLines = dns.Hosts.Replace("\r\n", "\n").Split('\n');
            var keptLines = new List<string>(originalLines.Length);
            var hostsChanged = false;
            foreach (var rawLine in originalLines)
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                {
                    keptLines.Add(rawLine);
                    continue;
                }

                var tokens = line.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tokens.Any(IsDeniedDnsValue))
                {
                    hostsChanged = true;
                    continue;
                }

                keptLines.Add(rawLine);
            }

            if (hostsChanged)
            {
                dns.Hosts = string.Join('\n', keptLines);
                changed = true;
            }
        }

        if (!config.GuiItem.DisplayRealTimeSpeed)
        {
            config.GuiItem.DisplayRealTimeSpeed = true;
            changed = true;
        }
        if (!config.GuiItem.EnableStatistics)
        {
            config.GuiItem.EnableStatistics = true;
            changed = true;
        }
        if (config.CoreBasicItem.LogEnabled)
        {
            config.CoreBasicItem.LogEnabled = false;
            changed = true;
        }
        if (config.GuiItem.AutoUpdateInterval != 0)
        {
            config.GuiItem.AutoUpdateInterval = 0;
            changed = true;
        }

        return changed;
    }

    public static async Task SanitizeRuntimeConfigAndRulesAsync(string runtimeDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeDir);

        var configPath = Path.Combine(runtimeDir, "guiConfigs", "guiNConfig.json");
        if (File.Exists(configPath))
        {
            var raw = await File.ReadAllTextAsync(configPath).ConfigureAwait(false);
            var cfg = JsonUtils.Deserialize<Config>(raw);
            if (cfg != null && SanitizeConfigObject(cfg))
            {
                await File.WriteAllTextAsync(configPath, JsonUtils.Serialize(cfg)).ConfigureAwait(false);
            }
        }

        var binConfigsDir = Path.Combine(runtimeDir, "binConfigs");
        if (Directory.Exists(binConfigsDir))
        {
            foreach (var leftover in Directory.EnumerateFiles(binConfigsDir, "configTest*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(leftover);
                }
                catch
                {
                    // Ignore transient locks on stale test files
                }
            }
        }

        var dbPath = Path.Combine(runtimeDir, "guiConfigs", "guiNDB.db");
        if (!File.Exists(dbPath))
        {
            return;
        }

        var db = new SQLiteAsyncConnection(dbPath, storeDateTimeAsTicks: false);
        try
        {
            var tableCount = await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='RoutingItem'").ConfigureAwait(false);
            if (tableCount == 0)
            {
                return;
            }

            var routings = await db.Table<RoutingItem>().ToListAsync().ConfigureAwait(false);
            var updates = new List<RoutingItem>();
            foreach (var routing in routings)
            {
                if (string.IsNullOrWhiteSpace(routing.RuleSet))
                {
                    continue;
                }

                var rules = JsonUtils.Deserialize<List<RulesItem>>(routing.RuleSet);
                if (rules == null || rules.Count == 0)
                {
                    continue;
                }

                if (RepairRuleList(rules))
                {
                    routing.RuleSet = JsonUtils.Serialize(rules);
                    routing.RuleNum = rules.Count;
                    updates.Add(routing);
                }
            }

            if (updates.Count > 0)
            {
                await db.UpdateAllAsync(updates, runInTransaction: true).ConfigureAwait(false);
            }

            var dnsTableCount = await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='DNSItem'").ConfigureAwait(false);
            if (dnsTableCount > 0)
            {
                var dnsItems = await db.Table<DNSItem>().ToListAsync().ConfigureAwait(false);
                var dnsUpdates = new List<DNSItem>();
                foreach (var dnsItem in dnsItems)
                {
                    var itemChanged = false;
                    if (!string.IsNullOrWhiteSpace(dnsItem.DomainDNSAddress))
                    {
                        var scrubbed = CustomConfigOverlayService.ScrubDeniedDnsJsonString(dnsItem.DomainDNSAddress);
                        if (!string.Equals(scrubbed, dnsItem.DomainDNSAddress, StringComparison.Ordinal))
                        {
                            dnsItem.DomainDNSAddress = scrubbed;
                            itemChanged = true;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(dnsItem.NormalDNS))
                    {
                        var scrubbed = CustomConfigOverlayService.ScrubDeniedDnsJsonString(dnsItem.NormalDNS);
                        if (!string.Equals(scrubbed, dnsItem.NormalDNS, StringComparison.Ordinal))
                        {
                            dnsItem.NormalDNS = scrubbed;
                            itemChanged = true;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(dnsItem.TunDNS))
                    {
                        var scrubbed = CustomConfigOverlayService.ScrubDeniedDnsJsonString(dnsItem.TunDNS);
                        if (!string.Equals(scrubbed, dnsItem.TunDNS, StringComparison.Ordinal))
                        {
                            dnsItem.TunDNS = scrubbed;
                            itemChanged = true;
                        }
                    }
                    if (itemChanged)
                    {
                        dnsUpdates.Add(dnsItem);
                    }
                }
                if (dnsUpdates.Count > 0)
                {
                    await db.UpdateAllAsync(dnsUpdates, runInTransaction: true).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await db.CloseAsync().ConfigureAwait(false);
        }
    }

    private static string NormalizeDomainToken(string token)
    {
        if (HasValidXrayPrefix(token))
        {
            return token;
        }

        if (token == "*")
        {
            return "regexp:.*";
        }

        if (token.Length > 2 && token.StartsWith('*') && token.EndsWith('*'))
        {
            var inner = token[1..^1].Trim();
            if (!string.IsNullOrEmpty(inner))
            {
                return inner.Contains('*')
                    ? "regexp:" + inner.Replace(".", "\\.").Replace("*", ".*")
                    : $"keyword:{inner}";
            }
        }

        if (token.StartsWith("*.", StringComparison.Ordinal) && token.Length > 2)
        {
            return $"domain:{token[2..]}";
        }

        if (token.StartsWith('*') && token.Length > 1 && token.Contains('.'))
        {
            var suffix = token[1..].TrimStart('.');
            if (!string.IsNullOrEmpty(suffix))
            {
                return $"domain:{suffix}";
            }
        }

        return token;
    }

    private static bool HasValidXrayPrefix(string token)
    {
        foreach (var prefix in _knownPrefixes)
        {
            if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsMisplacedDomainInProcess(string value)
    {
        if (value.Equals("*.ir", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || value.Equals("self/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return value.StartsWith("*.", StringComparison.Ordinal)
            && value.Length > 2
            && !value.Contains('\\')
            && !value.Contains('/');
    }

    private static string StripHttpScheme(string value, out bool stripped)
    {
        stripped = false;
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            stripped = true;
            var rest = value[8..];
            var slashIdx = rest.IndexOf('/');
            return slashIdx >= 0 ? rest[..slashIdx] : rest;
        }
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            stripped = true;
            var rest = value[7..];
            var slashIdx = rest.IndexOf('/');
            return slashIdx >= 0 ? rest[..slashIdx] : rest;
        }
        return value;
    }

    private static bool IsIpOrCidrLiteral(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (candidate.StartsWith("geoip:", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("ext:geoip", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(candidate, @"^ext:[^:]*ip[^:]*\.dat:", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return true;
        }

        var slashIdx = candidate.IndexOf('/');
        if (slashIdx > 0)
        {
            var ipPart = candidate[..slashIdx];
            var prefixPart = candidate[(slashIdx + 1)..];
            return IPAddress.TryParse(ipPart, out _) && int.TryParse(prefixPart, out _);
        }

        return IPAddress.TryParse(candidate, out _);
    }

    private static List<string> Deduplicate(List<string> items, out bool changed)
    {
        changed = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (seen.Add(item))
            {
                result.Add(item);
            }
            else
            {
                changed = true;
            }
        }
        return result;
    }

    private static bool ContainsAny(string input, IEnumerable<string> markers)
    {
        foreach (var marker in markers)
        {
            if (input.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void CopySqliteConsistentIfMissing(string src, string dst)
    {
        if (!File.Exists(src) || File.Exists(dst))
        {
            return;
        }

        var parent = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var tmpDst = dst + ".tmp";
        Exception? lastEx = null;
        int[] retryDelaysMs = [100, 250];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (File.Exists(tmpDst))
                {
                    File.Delete(tmpDst);
                }
                using (var srcConn = new SQLiteConnection(src, SQLiteOpenFlags.ReadOnly, storeDateTimeAsTicks: false))
                {
                    srcConn.ExecuteScalar<int>("PRAGMA busy_timeout = 3000;");
                    var escaped = tmpDst.Replace("'", "''");
                    srcConn.Execute($"VACUUM INTO '{escaped}'");
                }
                File.Move(tmpDst, dst, overwrite: false);
                return;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                try
                {
                    if (File.Exists(tmpDst))
                    {
                        File.Delete(tmpDst);
                    }
                }
                catch { }

                if (attempt < retryDelaysMs.Length)
                {
                    Thread.Sleep(retryDelaysMs[attempt]);
                }
            }
        }

        throw new IOException($"Failed to create consistent SQLite snapshot from '{src}'.", lastEx);
    }

    private static void CopyIfMissing(string src, string dst)
    {
        if (!File.Exists(src) || File.Exists(dst))
        {
            return;
        }

        var parent = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.Copy(src, dst, overwrite: false);
    }

    private static string? TryFindRepoRoot(string startDir)
    {
        if (string.IsNullOrWhiteSpace(startDir))
        {
            return null;
        }

        try
        {
            var dir = new DirectoryInfo(startDir);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "src", "XVPN.Core", "XVPN.Core.csproj")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }
        catch
        {
            // Ignore path traversal issues
        }

        return null;
    }
}
