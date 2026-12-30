using System.Text.Json;
using SQLite;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

public sealed class CoreLogicAndSqliteTests
{
    [Fact]
    public void SubscriptionFailure_ShowsProviderStatusWithoutPrivateLinks()
    {
        var failure = new HttpRequestException("https://example.org/private", null, System.Net.HttpStatusCode.NotFound);
        var detail = XvpnDiagnosticsFormatter.DescribeDownloadFailure(failure);
        Assert.Contains("HTTP 404", detail);
        Assert.DoesNotContain("private", detail);
        Assert.Contains("ConnectionRefused", XvpnDiagnosticsFormatter.DescribeDownloadFailure(
            new HttpRequestException("unavailable", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused))));
    }

    [Fact]
    public void ServerMetric_UsesOneCaseInsensitiveSpeedProperty()
    {
        var metric = new ServerMetricMessage("test", 81, 2.75, 61);
        var json = JsonSerializer.SerializeToElement(metric, XvpnJson.CamelCaseCompact);
        Assert.Equal("serverMetric", json.GetProperty("type").GetString());
        Assert.Equal(2.75, json.GetProperty("speedMBps").GetDouble());
        Assert.Single(json.EnumerateObject(), p => p.Name.Equals("speedMBps", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ErrorHistory_RedactsSecretsAndSurvivesTrafficUntilCleared()
    {
        var detail = XvpnDiagnosticsFormatter.RedactError("Invalid response at https://localhost/abc?secret=hidden\nAuthorization: Bearer private-key");
        Assert.Contains("Invalid response", detail);
        Assert.DoesNotContain("hidden", detail);
        Assert.DoesNotContain("private-key", detail);
        var log = new XrayTrafficParser();
        for (var n = 0; n < 51; n++) log.AddError("Update", detail);
        for (var n = 0; n < 330; n++) log.AddLine("accepted tcp:localhost:8080 [socks >> proxy]", 0);
        var events = log.GetSnapshot();
        Assert.Equal(350, events.Count);
        Assert.Equal(50, events.Count(ev => ev.Category == "Error"));
        Assert.Equal(detail, events.Last().ErrorDetail);
        log.Clear();
        Assert.Empty(log.GetSnapshot());
    }

    [Theory]
    [InlineData("sessionid=abc123")]
    [InlineData("pwd=abc123")]
    [InlineData("refresh_token=abc123")]
    [InlineData("{\"accessToken\":\"abc123\"}")]
    public void FullLog_MasksShortSecrets(string field)
    {
        var parser = new XrayTrafficParser();
        var entry = parser.AddLine($"[Warning] connection failed {field}", 0);
        Assert.DoesNotContain("abc123", entry!.RawLine);
    }

    [Theory]
    [InlineData("[Error] rejected connection")]
    [InlineData("[Fatal] rejected tcp:example.org:443")]
    [InlineData("Failed to start: rejected configuration")]
    public void FullLog_CoreErrorsHavePriorityOverTraffic(string line)
    {
        Assert.True(XrayTrafficParser.IsCoreError(line));
        var parser = new XrayTrafficParser();
        Assert.Null(parser.AddLine(line, 0));
        Assert.Empty(parser.GetSnapshot());
    }

    [Fact]
    public void FullLog_PreservesRouteAndReasonAndSeparatesCoreMessages()
    {
        var parser = new XrayTrafficParser();
        const string access = "2026/12/25 14:10:02.123 from 127.0.0.1:50001 accepted tcp:example.org:443 [socks >> proxy]";
        Assert.Equal(access, parser.AddLine(access, 0)!.RawLine);
        var rejected = parser.AddLine("rejected udp:example.org:53 [tun -> block] denied by rule email: alice", 0);
        Assert.Contains("denied by rule", rejected!.RawLine);
        Assert.DoesNotContain("alice", rejected.RawLine);
        Assert.Null(parser.AddLine("unstructured profile data", 0));
        for (var n = 0; n < 330; n++)
            parser.AddLine($"2026/12/25 14:10:02.123 [Warning] retry {n} https://localhost/private token=hidden", 0);
        var snapshot = parser.GetSnapshot();
        Assert.Equal(302, snapshot.Count);
        Assert.Equal("Diagnostic", snapshot[0].Category);
        Assert.Contains("retry 329", snapshot[0].RawLine);
        Assert.DoesNotContain("hidden", snapshot[0].RawLine);
        Assert.DoesNotContain("private", snapshot[0].RawLine);
        Assert.Equal(access, snapshot.Last().RawLine);
        parser.Clear();
        Assert.Empty(parser.GetSnapshot());
    }

    [Fact]
    public void ScoreCalculator_MatchesFormulaAndEdgeCases()
    {
        Assert.Equal(-1, ScoreCalculator.Compute(null, null));
        Assert.Equal(0, ScoreCalculator.Compute(0, 25.0));
        Assert.Equal(0, ScoreCalculator.Compute(-1, 25.0));

        var fast = ScoreCalculator.Compute(30, 30.0);
        var slow = ScoreCalculator.Compute(220, 1.5);
        Assert.InRange(fast, 90, 99);
        Assert.InRange(slow, 1, 25);
        Assert.True(fast > slow);
    }

    [Fact]
    public void TrafficParser_RecognizesXrayDefaultOutboundSeparator()
    {
        var parser = new XrayTrafficParser();
        var ev = parser.AddLine("2026/12/25 18:16:01.707979 from tcp:127.0.0.1:55145 accepted tcp:127.0.0.1:80 [socks >> block]", 10810);
        Assert.NotNull(ev);
        Assert.Equal("127.0.0.1", ev.Host);
        Assert.Equal("Block", ev.Category);
        Assert.Equal("socks", ev.Inbound);
    }

    [Fact]
    public void TrafficParser_ParsesAcceptedRejectedAndFiltersNoise()
    {
        var parser = new XrayTrafficParser();

        var noise = parser.AddLine("2026/12/25 14:10:01 from 127.0.0.1:50000 accepted tcp:127.0.0.1:10810 [api -> api]", 10810);
        Assert.Null(noise);

        var vpn = parser.AddLine("2026/12/25 14:10:02 from 127.0.0.1:50001 accepted tcp:api.anthropic.com:443 [socks -> proxy]", 10810);
        Assert.NotNull(vpn);
        Assert.Equal("api.anthropic.com", vpn!.Host);
        Assert.Equal("VPN", vpn.Category);
        Assert.Equal("TCP 443", vpn.Proto);

        var blk = parser.AddLine("2026/12/25 14:10:03 from 127.0.0.1:50002 rejected udp:dns.alidns.com:443 [tun -> block]", 10810);
        Assert.NotNull(blk);
        Assert.Equal("Block", blk!.Category);

        Assert.Equal(2, parser.GetSnapshot().Count);
    }

    [Theory]
    [InlineData("🇬🇧 London 01", "GB")]
    [InlineData("[UK] Fast Node", "GB")]
    [InlineData("United Kingdom - Manchester", "GB")]
    [InlineData("🇩🇪 Frankfurt", "DE")]
    [InlineData("Unknown Server", "UN")]
    public void DetectCountryCode_NormalizesUkToGbAndReadsFlags(string remarks, string expected)
    {
        Assert.Equal(expected, XvpnController.DetectCountryCode(remarks));
    }

    [Fact]
    public void FreshRuntimeWithoutExplicitSourceStartsEmptyAndPreservesExistingFiles()
    {
        var root = Directory.CreateTempSubdirectory("xvpn-fresh-");
        try
        {
            XvpnBootstrapService.EnsureRuntimeSeeded(root.FullName);
            Assert.Empty(Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories));
            var settings = Path.Combine(root.FullName, "guiConfigs", "guiNConfig.json");
            File.WriteAllText(settings, "{}");
            XvpnBootstrapService.EnsureRuntimeSeeded(root.FullName);
            Assert.Equal("{}", File.ReadAllText(settings));
            Assert.Single(Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void CompleteRuntimeDoesNotImportLaterChangesFromTheLegacyApp()
    {
        var root = Directory.CreateTempSubdirectory("xvpn-seed-");
        try
        {
            var runtime = Path.Combine(root.FullName, "runtime");
            var legacy = Path.Combine(root.FullName, "legacy");
            foreach (var relative in new[] { "guiConfigs/guiNDB.db", "guiConfigs/guiNConfig.json",
                         "bin/xray/" + ServiceLib.Common.Utils.GetExeName("xray"), "bin/xray/wintun.dll", "bin/geoip.dat", "bin/geosite.dat" })
            {
                var file = Path.Combine(runtime, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "existing");
            }
            Directory.CreateDirectory(Path.Combine(legacy, "guiConfigs"));
            File.WriteAllText(Path.Combine(legacy, "guiConfigs", "other.json"), "{}");
            XvpnBootstrapService.EnsureRuntimeSeeded(runtime, legacy);
            Assert.False(File.Exists(Path.Combine(runtime, "guiConfigs", "other.json")));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void EnsureRuntimeSeeded_UsesConsistentVacuumIntoSnapshotForWalDb()
    {
        var root = Path.Combine(Path.GetTempPath(), "xvpn-wal-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(root, "src");
        var dstDir = Path.Combine(root, "dst");
        Directory.CreateDirectory(Path.Combine(srcDir, "guiConfigs"));
        var srcDbPath = Path.Combine(srcDir, "guiConfigs", "guiNDB.db");

        try
        {
            using (var conn = new SQLiteConnection(srcDbPath, storeDateTimeAsTicks: false))
            {
                conn.ExecuteScalar<string>("PRAGMA journal_mode=WAL;");
                conn.Execute("CREATE TABLE SampleItem (Id INTEGER PRIMARY KEY, Name TEXT);");
                conn.Execute("INSERT INTO SampleItem (Id, Name) VALUES (1, 'committed-in-wal');");

                // Seed while the WAL writer connection is still open and uncheckpointed.
                XvpnBootstrapService.EnsureRuntimeSeeded(dstDir, srcDir);
            }

            var dstDbPath = Path.Combine(dstDir, "guiConfigs", "guiNDB.db");
            Assert.True(File.Exists(dstDbPath));
            using var dstConn = new SQLiteConnection(dstDbPath, SQLiteOpenFlags.ReadOnly, storeDateTimeAsTicks: false);
            var val = dstConn.ExecuteScalar<string>("SELECT Name FROM SampleItem WHERE Id = 1;");
            Assert.Equal("committed-in-wal", val);
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch { }
        }
    }
}
