using System.Text.Json.Nodes;
using ServiceLib.Common;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Entities;
using ServiceLib.Security;
using SQLite;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

[Collection("StartupPathSerial")]
public sealed class ConfigAndDnsSecurityTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string? _prevStartupPath;

    public ConfigAndDnsSecurityTests()
    {
        _prevStartupPath = Utils.CustomStartupPath;
        _tempRoot = Path.Combine(Path.GetTempPath(), "xvpn-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "guiConfigs"));
        Utils.CustomStartupPath = _tempRoot;
    }

    public void Dispose()
    {
        Utils.CustomStartupPath = _prevStartupPath;
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void SafeConfigPathPolicy_AllowsValidJsonAndBlocksTraversalUncAndReservedFiles()
    {
        var configsDir = Path.Combine(_tempRoot, "guiConfigs");
        var validJson = Path.Combine(configsDir, "node1.json");
        var validYaml = Path.Combine(configsDir, "clash.yaml");
        var reservedConfig = Path.Combine(configsDir, "guiNConfig.json");
        var reservedMeta = Path.Combine(configsDir, "xvpn-meta.json");
        var outsideJson = Path.Combine(_tempRoot, "outside.json");

        File.WriteAllText(validJson, "{}");
        File.WriteAllText(validYaml, "proxies: []");
        File.WriteAllText(reservedConfig, "{}");
        File.WriteAllText(reservedMeta, "{}");
        File.WriteAllText(outsideJson, "{}");

        Assert.True(SafeConfigPathPolicy.TryResolveGuiConfigFile("node1.json", allowYaml: false, out var resolved));
        Assert.Equal(Path.GetFullPath(validJson), resolved);

        Assert.False(SafeConfigPathPolicy.TryResolveGuiConfigFile("clash.yaml", allowYaml: false, out _));
        Assert.True(SafeConfigPathPolicy.TryResolveGuiConfigFile("clash.yaml", allowYaml: true, out _));

        Assert.False(SafeConfigPathPolicy.TryResolveGuiConfigFile(@"..\outside.json", allowYaml: false, out _));
        Assert.False(SafeConfigPathPolicy.TryResolveGuiConfigFile(outsideJson, allowYaml: false, out _));
        Assert.False(SafeConfigPathPolicy.TryResolveGuiConfigFile(@"\\server\share\evil.json", allowYaml: false, out _));
        Assert.False(SafeConfigPathPolicy.TryResolveGuiConfigFile(@"//server/share/evil.json", allowYaml: false, out _));
        Assert.False(SafeConfigPathPolicy.TryResolveGuiConfigFile("guiNConfig.json", allowYaml: false, out _));
        foreach (var name in new[] { "xvpn-meta.json", "xvpn-settings.json", "xvpn-tests.json" })
        {
            var path = Path.Combine(configsDir, name);
            File.WriteAllText(path, "{}");
            Assert.False(SafeConfigPathPolicy.TryResolveGuiConfigFile(name, allowYaml: false, out _));
            SafeConfigPathPolicy.TryDeleteGuiConfigFile(name);
            Assert.True(File.Exists(path));
        }
    }

    [Fact]
    public void SafeConfigPathPolicy_RejectsSymlinkOrReparsePointWhenSupported()
    {
        var configsDir = Path.Combine(_tempRoot, "guiConfigs");
        var outsideJson = Path.Combine(_tempRoot, "secret.json");
        var linkPath = Path.Combine(configsDir, "link.json");
        File.WriteAllText(outsideJson, "{}");

        try
        {
            File.CreateSymbolicLink(linkPath, outsideJson);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // OS does not grant symlink creation without Developer Mode / elevation.
            return;
        }

        Assert.False(SafeConfigPathPolicy.TryResolveGuiConfigFile("link.json", allowYaml: false, out _));
    }

    [Fact]
    public void ScrubDeniedDns_HandlesXrayAndSingboxServersHostsAndValues()
    {
        var json = """
        {
          "dns": {
            "hosts": {
              "dns.pub": "119.29.29.29",
              "safe.example": "dns.alidns.com",
              "mixed.example": ["223.5.5.5", "1.1.1.1"],
              "ok.example": "8.8.8.8"
            },
            "servers": [
              "https://dns.pub/dns-query",
              { "address": "https://dns.alidns.com/dns-query", "domains": ["domain:ir"] },
              { "address": "223.5.5.5" },
              { "type": "https", "server": "dns.pub" },
              { "type": "udp", "server": "223.5.5.5" },
              {
                "type": "hosts",
                "predefined": {
                  "bad.cn": ["1.1.1.1"],
                  "mapped-bad": ["119.29.29.29"],
                  "good.example": ["8.8.4.4"]
                }
              }
            ]
          }
        }
        """;

        var processed = CustomConfigOverlayService.ApplyPostProcess(json, customOverrides: null, logEnabled: false, isSingbox: true);
        var root = JsonNode.Parse(processed)!.AsObject();
        var dns = root["dns"]!.AsObject();
        var hosts = dns["hosts"]!.AsObject();

        Assert.False(hosts.ContainsKey("dns.pub"));
        Assert.False(hosts.ContainsKey("safe.example"));
        Assert.Single(hosts["mixed.example"]!.AsArray());
        Assert.Equal("1.1.1.1", hosts["mixed.example"]![0]!.GetValue<string>());
        Assert.Equal("8.8.8.8", hosts["ok.example"]!.GetValue<string>());

        var servers = dns["servers"]!.AsArray();
        Assert.Equal("https://cloudflare-dns.com/dns-query", servers[0]!.GetValue<string>());
        Assert.Equal("localhost", servers[1]!["address"]!.GetValue<string>());
        Assert.Equal("https://cloudflare-dns.com/dns-query", servers[2]!["address"]!.GetValue<string>());
        Assert.Equal("cloudflare-dns.com", servers[3]!["server"]!.GetValue<string>());
        Assert.Equal("1.1.1.1", servers[4]!["server"]!.GetValue<string>());

        var predefined = servers[5]!["predefined"]!.AsObject();
        Assert.False(predefined.ContainsKey("bad.cn"));
        Assert.False(predefined.ContainsKey("mapped-bad"));
        Assert.True(predefined.ContainsKey("good.example"));

        // Ensure sing-box post-process does not inject Xray stdout log block
        Assert.Null(root["log"]);
    }

    [Fact]
    public void RepairRulesItem_FixesWildcardsProcessAndExtClassification()
    {
        var rule = new RulesItem
        {
            Process = ["*.ir", "wireguard.exe"],
            Domain = ["*.ir", "*sample*", "https://portal.example.org/path", "ext:iran.dat:ir", "ext:geoip.dat:ir", "10.0.0.0/8"],
            Ip = [],
        };

        var changed = XvpnBootstrapService.RepairRulesItem(rule);

        Assert.True(changed);
        Assert.Equal(["wireguard.exe"], rule.Process);
        Assert.Contains("domain:ir", rule.Domain!);
        Assert.Contains("keyword:sample", rule.Domain!);
        Assert.Contains("portal.example.org", rule.Domain!);
        Assert.Contains("ext:iran.dat:ir", rule.Domain!);
        Assert.DoesNotContain("ext:geoip.dat:ir", rule.Domain!);
        Assert.DoesNotContain("10.0.0.0/8", rule.Domain!);
        Assert.Contains("ext:geoip.dat:ir", rule.Ip!);
        Assert.Contains("10.0.0.0/8", rule.Ip!);
    }

    [Fact]
    public void ExtractPrimaryWithDependencies_RejectsBrokenCyclicAndBlockChains()
    {
        var broken = JsonNode.Parse("""
        [
          { "tag": "main", "protocol": "vless", "streamSettings": { "sockopt": { "dialerProxy": "missing" } } }
        ]
        """)!.AsArray();
        Assert.Empty(CustomConfigOverlayService.ExtractPrimaryWithDependencies(broken));

        var block = JsonNode.Parse("""
        [
          { "tag": "main", "protocol": "vless", "streamSettings": { "sockopt": { "dialerProxy": "block" } } }
        ]
        """)!.AsArray();
        Assert.Empty(CustomConfigOverlayService.ExtractPrimaryWithDependencies(block));

        var cyclic = JsonNode.Parse("""
        [
          { "tag": "a", "protocol": "vless", "streamSettings": { "sockopt": { "dialerProxy": "b" } } },
          { "tag": "b", "protocol": "vless", "streamSettings": { "sockopt": { "dialerProxy": "a" } } }
        ]
        """)!.AsArray();
        Assert.Empty(CustomConfigOverlayService.ExtractPrimaryWithDependencies(cyclic));

        var valid = JsonNode.Parse("""
        [
          { "tag": "a", "protocol": "vless", "streamSettings": { "sockopt": { "dialerProxy": "b" } } },
          { "tag": "b", "protocol": "socks", "streamSettings": { "sockopt": { "dialerProxy": "direct" } } }
        ]
        """)!.AsArray();
        var bundle = CustomConfigOverlayService.ExtractPrimaryWithDependencies(valid);
        Assert.Equal(2, bundle.Count);
    }

    [Fact]
    public void XrayTls_NormalizesBothDirectionsWithoutMutatingSourceOrRemovingTrustSettings()
    {
        var item = JsonNode.Parse("""
            {"protocol":"vless","streamSettings":{"security":"tls",
              "tlsSettings":{"allowInsecure":true,"serverName":"example.org","pinnedPeerCertSha256":"pin"},
              "xhttpSettings":{"extra":{"downloadSettings":{"tlsSettings":{"allowInsecure":true,
                "verifyPeerCertByName":"download.example.org","disableSystemRoot":true}}}}}}
            """)!.AsObject();
        var original = item.ToJsonString();
        var merged = XvpnTestAndScoreService.BuildMergedTestConfig([(20001, new List<JsonObject>{ item })]);
        var live = CustomConfigOverlayService.ApplyPostProcess("{\"outbounds\":[" + original + "]}", null, false);
        foreach (var json in new[] { merged, live })
        {
            var stream = JsonNode.Parse(json)!["outbounds"]![0]!["streamSettings"]!;
            Assert.DoesNotContain("allowInsecure", json);
            Assert.Equal("pin", stream["tlsSettings"]!["pinnedPeerCertSha256"]!.GetValue<string>());
            Assert.Equal("example.org", stream["tlsSettings"]!["serverName"]!.GetValue<string>());
            var nested = stream["xhttpSettings"]!["extra"]!["downloadSettings"]!["tlsSettings"]!;
            Assert.Equal("download.example.org", nested["verifyPeerCertByName"]!.GetValue<string>());
            Assert.True(nested["disableSystemRoot"]!.GetValue<bool>());
        }
        Assert.Equal(original, item.ToJsonString());
    }

    [Theory]
    [InlineData("failed to build outbound config with tag p_55300 > infra/conf", 55300)]
    [InlineData("failed to build outbound config with tag p_23456_d1 > infra/conf", 23456)]
    [InlineData("failed to build outbound config with tag p_23456_other", null)]
    [InlineData("Failed to start: port p_23456 already in use", null)]
    public void StartupError_MapsOnlyExplicitOutboundTag(string error, int? port) =>
        Assert.Equal(port, XvpnTestAndScoreService.RejectedPort(error));

    [Theory]
    [InlineData("example.com", "none", "none", true)]
    [InlineData("192.0.2.1", "none", "tls", false)]
    [InlineData("192.0.2.1", "none", "reality", false)]
    [InlineData("192.0.2.1", "other", "none", false)]
    [InlineData("::1", "none", "none", false)]
    [InlineData("192.168.1.1", "none", "none", false)]
    public void Latency_MatchesPublicPlainVlessInEitherFormat(string host, string encryption, string security, bool skip)
    {
        var json = new JsonObject
        {
            ["protocol"] = "vless",
            ["settings"] = new JsonObject { ["address"] = host, ["encryption"] = encryption },
            ["streamSettings"] = new JsonObject { ["security"] = security }
        };
        Assert.Equal(skip, CustomConfigOverlayService.IsPublicPlainVless(json));
        json["settings"] = new JsonObject { ["vnext"] = new JsonArray(new JsonObject
        {
            ["address"] = host, ["users"] = new JsonArray(new JsonObject { ["encryption"] = encryption })
        })};
        Assert.Equal(skip, CustomConfigOverlayService.IsPublicPlainVless(json));
    }

    [Fact]
    public void BuildMergedTestConfig_SkipsUnresolvedDialerProxyWithoutThrowing()
    {
        var bad = new List<JsonObject>
        {
            JsonNode.Parse("""
            { "tag": "x", "protocol": "vless", "streamSettings": { "sockopt": { "dialerProxy": "missing" } } }
            """)!.AsObject(),
        };
        var good = new List<JsonObject>
        {
            JsonNode.Parse("""{ "tag": "g", "protocol": "vless" }""")!.AsObject(),
        };

        var (json, acceptedIndices) = XvpnTestAndScoreService.BuildMergedTestConfigWithAccepted([(20001, bad), (20002, good)]);
        var root = JsonNode.Parse(json)!.AsObject();
        var inbounds = root["inbounds"]!.AsArray();
        Assert.Single(inbounds);
        Assert.Equal(20002, inbounds[0]!["port"]!.GetValue<int>());
        Assert.Equal([1], acceptedIndices);
    }

    [Fact]
    public async Task SanitizeRuntimeConfigAndRules_ScrubsUnlistedCnDnsInSqliteAndCommaSeparatedRemoteDns()
    {
        var cfg = new Config
        {
            SimpleDNSItem = new SimpleDNSItem
            {
                DirectDNS = "localhost",
                BootstrapDNS = "1.1.1.1",
                RemoteDNS = "https://cloudflare-dns.com/dns-query,https://dns.unlisted-example.cn/dns-query",
            },
            GuiItem = new GUIItem(),
            CoreBasicItem = new CoreBasicItem { Loglevel = "warning" },
        };

        cfg.CoreBasicItem = new() { LogEnabled = true };
        Assert.True(XvpnBootstrapService.SanitizeConfigObject(cfg));
        Assert.False(cfg.CoreBasicItem.LogEnabled);
        Assert.DoesNotContain(".cn", cfg.SimpleDNSItem.RemoteDNS, StringComparison.OrdinalIgnoreCase);

        var dbPath = Path.Combine(_tempRoot, "guiConfigs", "guiNDB.db");
        var db = new SQLiteAsyncConnection(dbPath, storeDateTimeAsTicks: false);
        try
        {
            await db.CreateTableAsync<RoutingItem>();
            await db.CreateTableAsync<DNSItem>();
            await db.InsertAsync(new DNSItem
            {
                Id = "dns-cn-test",
                NormalDNS = """{"servers":["https://dns.unlisted-example.cn/dns-query"]}""",
                TunDNS = """{"servers":[{"type":"https","server":"doh.unlisted-example.cn"}]}""",
                DomainDNSAddress = "8.8.8.8,dns.unlisted-example.cn",
            });
        }
        finally
        {
            await db.CloseAsync();
        }

        await XvpnBootstrapService.SanitizeRuntimeConfigAndRulesAsync(_tempRoot);

        var verify = new SQLiteAsyncConnection(dbPath, SQLiteOpenFlags.ReadOnly, storeDateTimeAsTicks: false);
        try
        {
            var row = await verify.Table<DNSItem>().FirstAsync(d => d.Id == "dns-cn-test");
            Assert.DoesNotContain("unlisted-example.cn", row.NormalDNS, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unlisted-example.cn", row.TunDNS, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unlisted-example.cn", row.DomainDNSAddress, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cloudflare-dns.com", row.NormalDNS, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cloudflare-dns.com", row.TunDNS, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("1.1.1.1", row.DomainDNSAddress, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await verify.CloseAsync();
        }
    }
}
