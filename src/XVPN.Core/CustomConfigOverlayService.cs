using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ServiceLib;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Handler.Builder;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.CoreConfigs;
using ServiceLib.Models.Dto;
using ServiceLib.Models.Entities;
using ServiceLib.Security;
using ServiceLib.Services.CoreConfig;

namespace XVPN.Core;

public static class CustomConfigOverlayService
{
    private static readonly HashSet<string> _nonProxyProtocols = new(StringComparer.OrdinalIgnoreCase)
    {
        "freedom",
        "blackhole",
        "dns",
        "loopback",
    };

    private static readonly JsonDocumentOptions _docOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions _writeOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<RetResult?> GenerateCustomOverlayAsync(
        CoreConfigContext context,
        string? fileName,
        IReadOnlyDictionary<string, string>? customOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var node = context.Node;
        if (node.CoreType is ECoreType.sing_box or ECoreType.mihomo)
        {
            if (!SafeConfigPathPolicy.TryResolveGuiConfigFile(node.Address, allowYaml: node.CoreType == ECoreType.mihomo, out _))
            {
                return new RetResult(false, "Custom configuration path is outside guiConfigs or invalid.");
            }
            return null;
        }

        var bundle = await ExtractOutboundBundleAsync(node, context.AppConfig).ConfigureAwait(false);
        if (bundle.Count == 0)
        {
            return new RetResult(false, "Custom config has no usable Xray proxy outbound.");
        }

        var placeholderNode = new ProfileItem
        {
            IndexId = "xvpn-overlay-placeholder",
            ConfigType = EConfigType.VLESS,
            CoreType = ECoreType.Xray,
            Address = "127.0.0.1",
            Port = 443,
            Password = "00000000-0000-0000-0000-000000000000",
            Network = "raw",
            StreamSecurity = "none",
            Remarks = "xvpn-overlay-placeholder",
        };

        var placeholderContext = context with
        {
            Node = placeholderNode,
            RunCoreType = ECoreType.Xray,
            CustomOutboundMap = [],
            CustomOutboundContent = [],
        };

        var baseResult = new CoreConfigV2rayService(placeholderContext).GenerateClientConfigContent();
        if (!baseResult.Success || baseResult.Data == null)
        {
            return new RetResult(false, baseResult.Msg ?? "Failed to generate base Xray overlay config.");
        }

        if (JsonNode.Parse(baseResult.Data.ToString()!, nodeOptions: null, _docOptions) is not JsonObject root)
        {
            return new RetResult(false, "Generated base Xray config is invalid JSON.");
        }

        var outbounds = root["outbounds"] as JsonArray ?? [];
        root["outbounds"] = outbounds;

        // Deterministically remap proxy + dependency tags to prevent collisions with base tags.
        var tagMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < bundle.Count; i++)
        {
            var oldTag = bundle[i]["tag"]?.GetValue<string>();
            var newTag = i == 0 ? "proxy" : $"proxy_dep_{i}";
            if (!string.IsNullOrEmpty(oldTag))
            {
                tagMap[oldTag] = newTag;
            }
        }

        var primaryOutbound = bundle[0].DeepClone().AsObject();
        RemapOutboundTagAndDialer(primaryOutbound, "proxy", tagMap);

        var proxyIndex = -1;
        for (var i = 0; i < outbounds.Count; i++)
        {
            if (string.Equals(outbounds[i]?["tag"]?.GetValue<string>(), "proxy", StringComparison.OrdinalIgnoreCase))
            {
                proxyIndex = i;
                break;
            }
        }

        if (proxyIndex >= 0)
        {
            outbounds[proxyIndex] = primaryOutbound;
        }
        else
        {
            outbounds.Insert(0, primaryOutbound);
        }

        for (var i = 1; i < bundle.Count; i++)
        {
            var dep = bundle[i].DeepClone().AsObject();
            RemapOutboundTagAndDialer(dep, $"proxy_dep_{i}", tagMap);
            outbounds.Add(dep);
        }

        ScrubDeniedDnsInXrayJson(root);
        NormalizeXrayTls(root);
        EnsureStdoutLogConfig(root, context.AppConfig.CoreBasicItem?.LogEnabled ?? false);
        InjectCustomOverridesIntoXrayJson(root, customOverrides);

        var jsonText = root.ToJsonString(_writeOptions);
        if (!string.IsNullOrEmpty(fileName))
        {
            var dir = Path.GetDirectoryName(fileName);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            await File.WriteAllTextAsync(fileName, jsonText).ConfigureAwait(false);
        }

        return new RetResult(true, "Custom overlay configuration generated.", jsonText);
    }

    public static string ApplyPostProcess(string json, IReadOnlyDictionary<string, string>? customOverrides, bool logEnabled, bool isSingbox = false)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json;
        }

        if (JsonNode.Parse(json, nodeOptions: null, _docOptions) is not JsonObject root)
        {
            return json;
        }

        ScrubDeniedDnsInXrayJson(root);
        if (!isSingbox)
        {
            NormalizeXrayTls(root);
            EnsureStdoutLogConfig(root, logEnabled);
            InjectCustomOverridesIntoXrayJson(root, customOverrides);
        }
        return root.ToJsonString(_writeOptions);
    }

    public static bool TryResolveSafeCustomConfigPath(string? rawAddress, out string safeFullPath)
    {
        return SafeConfigPathPolicy.TryResolveGuiConfigFile(rawAddress, allowYaml: false, out safeFullPath);
    }

    public static string ScrubDeniedDnsJsonString(string rawDns)
    {
        try
        {
            if (JsonNode.Parse(rawDns, nodeOptions: null, _docOptions) is JsonObject obj)
            {
                var wrapper = new JsonObject { ["dns"] = obj };
                ScrubDeniedDnsInXrayJson(wrapper);
                return wrapper["dns"]!.ToJsonString(_writeOptions);
            }
        }
        catch
        {
            // Non-JSON CSV fallback handled below
        }

        var parts = rawDns
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => IsDeniedDnsValue(p) ? "1.1.1.1" : p)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(',', parts);
    }

    public static void ScrubDeniedDnsInXrayJson(JsonObject root)
    {
        if (root["dns"] is not JsonObject dns)
        {
            return;
        }

        if (dns["hosts"] is JsonObject hosts)
        {
            ScrubDeniedDnsHostsObject(hosts);
        }

        if (dns["servers"] is JsonArray servers)
        {
            for (var i = 0; i < servers.Count; i++)
            {
                var item = servers[i];
                if (item is JsonValue strVal && strVal.TryGetValue<string>(out var addr))
                {
                    if (IsDeniedDnsValue(addr))
                    {
                        servers[i] = "https://cloudflare-dns.com/dns-query";
                    }
                }
                else if (item is JsonObject srvObj)
                {
                    var objAddr = srvObj["address"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(objAddr) && IsDeniedDnsValue(objAddr))
                    {
                        var hasDomains = srvObj["domains"] is JsonArray doms && doms.Count > 0;
                        srvObj["address"] = hasDomains ? "localhost" : "https://cloudflare-dns.com/dns-query";
                    }

                    var objServer = srvObj["server"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(objServer) && IsDeniedDnsValue(objServer))
                    {
                        var srvType = srvObj["type"]?.GetValue<string>()?.ToLowerInvariant();
                        srvObj["server"] = srvType is "https" or "h3" or "tls" or "quic"
                            ? "cloudflare-dns.com"
                            : "1.1.1.1";
                    }

                    if (srvObj["predefined"] is JsonObject predefined)
                    {
                        ScrubDeniedDnsHostsObject(predefined);
                    }
                }
            }
        }
    }

    private static void ScrubDeniedDnsHostsObject(JsonObject hosts)
    {
        var keysToRemove = new List<string>();
        foreach (var kv in hosts)
        {
            if (IsDeniedDnsValue(kv.Key))
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            if (kv.Value is JsonValue strVal && strVal.TryGetValue<string>(out var valStr) && IsDeniedDnsValue(valStr))
            {
                keysToRemove.Add(kv.Key);
            }
            else if (kv.Value is JsonArray arr)
            {
                for (var i = arr.Count - 1; i >= 0; i--)
                {
                    if (arr[i] is JsonValue elem && elem.TryGetValue<string>(out var elemStr) && IsDeniedDnsValue(elemStr))
                    {
                        arr.RemoveAt(i);
                    }
                }
                if (arr.Count == 0)
                {
                    keysToRemove.Add(kv.Key);
                }
            }
        }

        foreach (var key in keysToRemove)
        {
            hosts.Remove(key);
        }
    }

    private static readonly Dictionary<string, (long Ticks, string Label, bool Encrypted, string? SkipReason)> _customMetaCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock _customMetaLock = new();

    public static (string Label, bool Encrypted, string? SkipReason) InspectCustomProfileLabel(ProfileItem node)
    {
        if (node.CoreType == ECoreType.sing_box)
        {
            return ("SingBox", true, "singbox");
        }

        if (!TryResolveSafeCustomConfigPath(node.Address, out var path))
        {
            return ("JSON", true, "unsupported");
        }

        var ticks = File.GetLastWriteTimeUtc(path).Ticks;
        lock (_customMetaLock)
        {
            if (_customMetaCache.TryGetValue(path, out var cached) && cached.Ticks == ticks)
            {
                return (cached.Label, cached.Encrypted, cached.SkipReason);
            }
        }

        try
        {
            var text = File.ReadAllText(path);
            if (JsonNode.Parse(text, nodeOptions: null, _docOptions) is JsonObject root
                && root["outbounds"] is JsonArray outbounds)
            {
                var primary = outbounds
                    .OfType<JsonObject>()
                    .FirstOrDefault(o =>
                    {
                        var proto = o["protocol"]?.GetValue<string>() ?? string.Empty;
                        return !string.IsNullOrEmpty(proto) && !_nonProxyProtocols.Contains(proto);
                    });
                if (primary != null)
                {
                    var proto = (primary["protocol"]?.GetValue<string>() ?? "json").ToLowerInvariant();
                    var net = (primary["streamSettings"]?["network"]?.GetValue<string>() ?? string.Empty).ToLowerInvariant();
                    var sec = (primary["streamSettings"]?["security"]?.GetValue<string>() ?? string.Empty).ToLowerInvariant();

                    var baseName = proto switch
                    {
                        "vless" => "VLESS",
                        "vmess" => "VMess",
                        "shadowsocks" => "SS",
                        "trojan" => "Trojan",
                        "wireguard" => "WG",
                        "hysteria" or "hysteria2" => "Hy2",
                        "http" => "HTTP",
                        "socks" => "SOCKS",
                        _ => proto.ToUpperInvariant(),
                    };

                    var label = !string.IsNullOrEmpty(net) && net != "tcp" && net != "raw"
                        ? $"{baseName} · {net.ToUpperInvariant()}"
                        : sec == "reality"
                            ? $"{baseName} · Reality"
                            : sec == "tls"
                                ? $"{baseName} · TLS"
                                : $"{baseName} · JSON";

                    var encrypted = sec is "tls" or "reality"
                        || proto is "vmess" or "shadowsocks" or "wireguard" or "hysteria" or "hysteria2" or "trojan";

                    var skip = ExtractPrimaryWithDependencies(outbounds).Any(IsPublicPlainVless) ? "plain-vless" : null;
                    lock (_customMetaLock)
                    {
                        _customMetaCache[path] = (ticks, label, encrypted, skip);
                    }
                    return (label, encrypted, skip);
                }
            }
        }
        catch
        {
            // Keep safe default
        }

        return ("JSON", true, "unsupported");
    }

    private static bool IsDeniedDnsValue(string value)
    {
        return XvpnBootstrapService.IsDeniedDnsValue(value);
    }

    private static void RemapOutboundTagAndDialer(JsonObject outbound, string newTag, IReadOnlyDictionary<string, string> tagMap)
    {
        outbound["tag"] = newTag;
        if (outbound["streamSettings"]?["sockopt"] is JsonObject sockopt)
        {
            var dp = sockopt["dialerProxy"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(dp) && tagMap.TryGetValue(dp, out var mapped))
            {
                sockopt["dialerProxy"] = mapped;
            }
        }
    }

    public static void InjectCustomOverridesIntoXrayJson(JsonObject root, IReadOnlyDictionary<string, string>? customOverrides)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (customOverrides == null || customOverrides.Count == 0)
        {
            return;
        }

        var routing = root["routing"] as JsonObject ?? new JsonObject();
        root["routing"] = routing;
        var rules = routing["rules"] as JsonArray ?? new JsonArray();
        routing["rules"] = rules;

        var insertIndex = 0;
        while (insertIndex < rules.Count && rules[insertIndex] is JsonObject existingRule && IsInfraBypassRule(existingRule))
        {
            insertIndex++;
        }

        var toInsert = new List<JsonObject>();
        foreach (var (rawHost, rawTarget) in customOverrides)
        {
            var host = NormalizeOverrideHost(rawHost);
            var tag = NormalizeOverrideTarget(rawTarget);
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(tag))
            {
                continue;
            }

            var domainEntry = $"full:{host}";
            if (HasExactOverrideRule(rules, domainEntry, tag))
            {
                continue;
            }

            toInsert.Add(new JsonObject
            {
                ["type"] = "field",
                ["domain"] = new JsonArray(domainEntry),
                ["outboundTag"] = tag,
            });
        }

        for (var i = 0; i < toInsert.Count; i++)
        {
            rules.Insert(insertIndex + i, toInsert[i]);
        }
    }

    public static async Task<JsonObject?> ExtractOutboundJsonNodeAsync(ProfileItem node, Config config)
    {
        var bundle = await ExtractOutboundBundleAsync(node, config).ConfigureAwait(false);
        return bundle.Count > 0 ? bundle[0] : null;
    }

    public static async Task<List<JsonObject>> ExtractOutboundBundleAsync(ProfileItem node, Config config)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(config);

        if (node.ConfigType == EConfigType.Custom)
        {
            try { return await ExtractCustomOutboundBundleAsync(node).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                return [];
            }
        }

        if (node.CoreType == ECoreType.sing_box || !Global.XraySupportConfigType.Contains(node.ConfigType) || !node.IsValid())
        {
            return [];
        }

        try
        {
            CoreConfigContext context;
            if (node.ConfigType.IsGroupType())
            {
                var built = await CoreConfigContextBuilder.Build(config, node).ConfigureAwait(false);
                if (!built.Success)
                {
                    return [];
                }
                context = built.Context with { RunCoreType = ECoreType.Xray };
            }
            else
            {
                context = new CoreConfigContext
                {
                    Node = node,
                    RunCoreType = ECoreType.Xray,
                    AppConfig = config,
                    SimpleDnsItem = config.SimpleDNSItem ?? new SimpleDNSItem(),
                    AllProxiesMap = [],
                };
            }

            var ret = new CoreConfigV2rayService(context).GenerateClientConfigContent();
            if (!ret.Success || ret.Data == null)
            {
                return [];
            }

            if (JsonNode.Parse(ret.Data.ToString()!, nodeOptions: null, _docOptions) is not JsonObject root
                || root["outbounds"] is not JsonArray outbounds)
            {
                return [];
            }

            return ExtractPrimaryWithDependencies(outbounds);
        }
        catch
        {
            return [];
        }
    }

    private static async Task<List<JsonObject>> ExtractCustomOutboundBundleAsync(ProfileItem node)
    {
        if (node.CoreType is ECoreType.sing_box or ECoreType.mihomo)
        {
            return [];
        }

        if (!TryResolveSafeCustomConfigPath(node.Address, out var path))
        {
            return [];
        }

        var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
        if (JsonNode.Parse(json, nodeOptions: null, _docOptions) is not JsonObject root
            || root["outbounds"] is not JsonArray outbounds)
        {
            return [];
        }

        return ExtractPrimaryWithDependencies(outbounds);
    }

    public static List<JsonObject> ExtractPrimaryWithDependencies(JsonArray outbounds)
    {
        JsonObject? primary = null;
        var byTag = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in outbounds)
        {
            if (item is not JsonObject obj)
            {
                continue;
            }

            var tag = obj["tag"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(tag))
            {
                byTag.TryAdd(tag, obj);
            }

            if (primary == null)
            {
                var proto = obj["protocol"]?.GetValue<string>() ?? string.Empty;
                if (!string.IsNullOrEmpty(proto) && !_nonProxyProtocols.Contains(proto))
                {
                    primary = obj;
                }
            }
        }

        if (primary == null)
        {
            return [];
        }

        var result = new List<JsonObject> { primary.DeepClone().AsObject() };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var primaryTag = primary["tag"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(primaryTag))
        {
            visited.Add(primaryTag);
        }

        var queue = new Queue<JsonObject>();
        queue.Enqueue(primary);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var dialerProxy = current["streamSettings"]?["sockopt"]?["dialerProxy"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(dialerProxy)
                && !string.Equals(dialerProxy, "direct", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(dialerProxy, "block", StringComparison.OrdinalIgnoreCase))
                {
                    // Reject blackhole dialerProxy hops.
                    return [];
                }

                if (!byTag.TryGetValue(dialerProxy, out var target))
                {
                    // Reject broken dialerProxy chains rather than silently dropping a hop.
                    return [];
                }

                if (!visited.Add(dialerProxy))
                {
                    // Reject cyclic dialerProxy chains.
                    return [];
                }

                result.Add(target.DeepClone().AsObject());
                queue.Enqueue(target);
            }
        }

        return result;
    }

    private static bool IsExternalHost(string? address)
    {
        var host = address?.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return false;
        if (!System.Net.IPAddress.TryParse(host, out var ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal) return false;
        var bytes = ip.GetAddressBytes();
        return bytes.Length != 4 || !(bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31
            || bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 169 && bytes[1] == 254);
    }

    public static bool IsPublicPlainVless(ProfileItem profile) =>
        profile.ConfigType == EConfigType.VLESS &&
        profile.StreamSecurity?.ToLowerInvariant() is not ("tls" or "reality") &&
        profile.GetProtocolExtra().VlessEncryption?.ToLowerInvariant() is null or "" or "none" &&
        IsExternalHost(profile.Address);

    public static bool IsPublicPlainVless(JsonObject outbound)
    {
        if (!string.Equals(outbound["protocol"]?.ToString(), "vless", StringComparison.OrdinalIgnoreCase)
            || outbound["settings"] is not JsonObject settings) return false;
        if (outbound["streamSettings"] is JsonObject stream &&
            stream["security"]?.ToString()?.ToLowerInvariant() is "tls" or "reality") return false;

        static bool Unencrypted(JsonObject user) =>
            user["encryption"]?.ToString()?.ToLowerInvariant() is null or "" or "none";

        static bool External(JsonObject server) => IsExternalHost(server["address"]?.ToString());

        if (settings["vnext"] is JsonArray servers && servers.Count > 0)
            return servers.OfType<JsonObject>().Any(server => External(server) &&
                server["users"] is JsonArray users && users.OfType<JsonObject>().Any(Unencrypted));
        return External(settings) && Unencrypted(settings);
    }

    private static IEnumerable<JsonObject> TlsSettings(JsonObject outbound)
    {
        if (outbound["streamSettings"] is not JsonObject stream) yield break;
        if (stream["tlsSettings"] is JsonObject tls) yield return tls;
        foreach (var name in new[] { "xhttpSettings", "splithttpSettings" })
        {
            if (stream[name] is not JsonObject http) continue;
            if (http["downloadSettings"] is JsonObject download && download["tlsSettings"] is JsonObject downTls)
                yield return downTls;
            if (http["extra"] is JsonObject extra && extra["downloadSettings"] is JsonObject nested &&
                nested["tlsSettings"] is JsonObject nestedTls)
                yield return nestedTls;
        }
    }

    internal static bool HasLegacyTls(JsonObject outbound) => TlsSettings(outbound).Any(tls =>
        tls.Any(pair => pair.Key.Equals("allowInsecure", StringComparison.OrdinalIgnoreCase)));

    internal static void NormalizeXrayTls(JsonObject root)
    {
        if (root["outbounds"] is not JsonArray outbounds) return;
        // Only generated copies. Preserve provider pins, certificate names, trusted roots and SNI.
        foreach (var tls in outbounds.OfType<JsonObject>().SelectMany(TlsSettings))
        {
            foreach (var key in tls.Select(pair => pair.Key).Where(key =>
                key.Equals("allowInsecure", StringComparison.OrdinalIgnoreCase)).ToArray())
                tls.Remove(key);
        }
    }

    private static void EnsureStdoutLogConfig(JsonObject root, bool logEnabled)
    {
        if (logEnabled)
        {
            return;
        }

        root["log"] = new JsonObject
        {
            ["loglevel"] = "warning",
            ["access"] = "",
            ["error"] = "",
        };
    }

    private static bool IsInfraBypassRule(JsonObject rule)
    {
        if (rule["process"] is JsonArray proc && proc.Count > 0)
        {
            var tag = rule["outboundTag"]?.GetValue<string>();
            if (string.Equals(tag, "direct", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tag, "dns", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (rule["port"]?.GetValue<string>() is "53" or "135,137-139,5353")
        {
            return true;
        }

        if (rule["ip"] is JsonArray ips && ips.Count > 0)
        {
            var allInfra = true;
            foreach (var ipNode in ips)
            {
                var ip = ipNode?.GetValue<string>() ?? string.Empty;
                if (!ip.Equals("geoip:private", StringComparison.OrdinalIgnoreCase)
                    && !ip.StartsWith("127.", StringComparison.Ordinal)
                    && !ip.Equals("::1", StringComparison.Ordinal)
                    && !ip.StartsWith("10.", StringComparison.Ordinal)
                    && !ip.StartsWith("172.16.", StringComparison.Ordinal)
                    && !ip.StartsWith("192.168.", StringComparison.Ordinal)
                    && !ip.StartsWith("224.", StringComparison.Ordinal)
                    && !ip.StartsWith("ff00", StringComparison.OrdinalIgnoreCase))
                {
                    allInfra = false;
                    break;
                }
            }
            if (allInfra)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExactOverrideRule(JsonArray rules, string domainEntry, string tag)
    {
        foreach (var node in rules)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            if (!string.Equals(obj["outboundTag"]?.GetValue<string>(), tag, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (obj["domain"] is JsonArray arr && arr.Count == 1
                && string.Equals(arr[0]?.GetValue<string>(), domainEntry, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static string NormalizeOverrideHost(string? rawHost)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return string.Empty;
        }

        var h = rawHost.Trim();
        if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            h = h[8..];
        }
        else if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            h = h[7..];
        }

        var slashIdx = h.IndexOfAny(['/', '?', '#']);
        if (slashIdx >= 0)
        {
            h = h[..slashIdx];
        }

        if (!h.StartsWith('['))
        {
            var colonIdx = h.IndexOf(':');
            if (colonIdx >= 0)
            {
                h = h[..colonIdx];
            }
        }

        return h.Trim().TrimEnd('.').ToLowerInvariant();
    }

    public static string NormalizeOverrideTarget(string? rawTarget)
    {
        return rawTarget?.Trim().ToLowerInvariant() switch
        {
            "proxy" or "vpn" => "proxy",
            "direct" => "direct",
            "block" => "block",
            _ => string.Empty,
        };
    }
}
