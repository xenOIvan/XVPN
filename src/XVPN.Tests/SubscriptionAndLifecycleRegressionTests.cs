using System.Net;
using System.Net.Sockets;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Handler;
using ServiceLib.Handler.Fmt;
using ServiceLib.Helper;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Entities;
using ServiceLib.Security;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

public sealed class IsolatedDbFixture : IAsyncLifetime
{
    public string TempRoot { get; }
    public string ConfigsDir { get; }
    public Config TestConfig { get; private set; } = new();
    private readonly string? _prevStartupPath;

    public IsolatedDbFixture()
    {
        _prevStartupPath = Utils.CustomStartupPath;
        TempRoot = Path.Combine(Path.GetTempPath(), "xvpn-sub-tests-" + Guid.NewGuid().ToString("N"));
        ConfigsDir = Path.Combine(TempRoot, "guiConfigs");
        Directory.CreateDirectory(ConfigsDir);
        Directory.CreateDirectory(Path.Combine(TempRoot, "bin", "xray"));
        Directory.CreateDirectory(Path.Combine(TempRoot, "guiTemps"));
        Utils.CustomStartupPath = TempRoot;
    }

    public async Task InitializeAsync()
    {
        SQLiteHelper.Instance.CreateTable<ProfileItem>();
        SQLiteHelper.Instance.CreateTable<SubItem>();
        SQLiteHelper.Instance.CreateTable<RoutingItem>();
        SQLiteHelper.Instance.CreateTable<ProfileExItem>();
        SQLiteHelper.Instance.CreateTable<ServerStatItem>();
        await ProfileExManager.Instance.Init();

        TestConfig = new Config
        {
            CoreBasicItem = new CoreBasicItem { Loglevel = "warning", DefFingerprint = "chrome" },
            SimpleDNSItem = new SimpleDNSItem
            {
                DirectDNS = "localhost",
                BootstrapDNS = "1.1.1.1",
                RemoteDNS = "https://cloudflare-dns.com/dns-query",
            },
            GuiItem = new GUIItem(),
        };
    }

    public async Task DisposeAsync()
    {
        await SQLiteHelper.Instance.DisposeDbConnectionAsync();
        Utils.CustomStartupPath = _prevStartupPath;
        try
        {
            if (Directory.Exists(TempRoot))
            {
                Directory.Delete(TempRoot, recursive: true);
            }
        }
        catch { }
    }
}

[CollectionDefinition("StartupPathSerial", DisableParallelization = true)]
public sealed class StartupPathSerialCollection : ICollectionFixture<IsolatedDbFixture>
{
}

[Collection("StartupPathSerial")]
public sealed class SubscriptionAndLifecycleRegressionTests(IsolatedDbFixture fixture)
{
    [Fact]
    public async Task RemoveServersViaSubid_BlocksUnsafePathsAndRespectsIsSubFilter()
    {
        var subId = "sub-safe-del-" + Guid.NewGuid().ToString("N");
        var outsideFile = Path.Combine(fixture.TempRoot, "outside-keep.json");
        var reservedFile = Path.Combine(fixture.ConfigsDir, "guiNConfig.json");
        var manualFileName = $"manual-{Guid.NewGuid():N}.json";
        var subFileName = $"sub-{Guid.NewGuid():N}.json";
        var manualFilePath = Path.Combine(fixture.ConfigsDir, manualFileName);
        var subFilePath = Path.Combine(fixture.ConfigsDir, subFileName);

        File.WriteAllText(outsideFile, "{}");
        File.WriteAllText(reservedFile, "{}");
        File.WriteAllText(manualFilePath, "{}");
        File.WriteAllText(subFilePath, "{}");

        await SQLiteHelper.Instance.InsertAllAsync(new List<ProfileItem>
        {
            new() { IndexId = Utils.GetGuid(false), Subid = subId, IsSub = true, ConfigType = EConfigType.Custom, Address = @"..\outside-keep.json" },
            new() { IndexId = Utils.GetGuid(false), Subid = subId, IsSub = true, ConfigType = EConfigType.Custom, Address = "guiNConfig.json" },
            new() { IndexId = Utils.GetGuid(false), Subid = subId, IsSub = false, ConfigType = EConfigType.Custom, Address = manualFileName },
            new() { IndexId = Utils.GetGuid(false), Subid = subId, IsSub = true, ConfigType = EConfigType.Custom, Address = subFileName },
        });

        await ConfigHandler.RemoveServersViaSubid(fixture.TestConfig, subId, isSub: true);

        Assert.True(File.Exists(outsideFile));
        Assert.True(File.Exists(reservedFile));
        Assert.True(File.Exists(manualFilePath));
        Assert.False(File.Exists(subFilePath));

        var remaining = await AppManager.Instance.ProfileItems(subId);
        Assert.NotNull(remaining);
        Assert.Single(remaining!);
        Assert.False(remaining![0].IsSub);
    }

    [Fact]
    public async Task AddBatchServers_IsNonDestructiveOnCancellationAndInvalidPayload_AndReplacesAtomically()
    {
        var subId = "sub-atomic-" + Guid.NewGuid().ToString("N");
        var oldCustomFile = $"old-{Guid.NewGuid():N}.json";
        var oldCustomPath = Path.Combine(fixture.ConfigsDir, oldCustomFile);
        File.WriteAllText(oldCustomPath, "{}");

        var originalId = Utils.GetGuid(false);
        await SQLiteHelper.Instance.InsertAsync(new ProfileItem
        {
            IndexId = originalId,
            Subid = subId,
            IsSub = true,
            ConfigType = EConfigType.Custom,
            Remarks = "Original Node",
            Address = oldCustomFile,
        });

        const string validReplacement = "vless://00000000-0000-0000-0000-000000000001@example.net:443?security=tls&type=raw#NewNode1";

        // 1. Cancelled import leaves original DB row and custom file intact.
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ConfigHandler.AddBatchServers(fixture.TestConfig, validReplacement, subId, isSub: true, cts.Token));
        }

        Assert.True(File.Exists(oldCustomPath));
        var afterCancel = await AppManager.Instance.ProfileItems(subId);
        Assert.NotNull(afterCancel);
        Assert.Contains(afterCancel!, p => p.IndexId == originalId);

        // 2. Invalid HTML payload leaves original DB row and custom file intact.
        var badCount = await ConfigHandler.AddBatchServers(fixture.TestConfig, "<html>502 Bad Gateway</html>", subId, isSub: true);
        Assert.Equal(-1, badCount);
        Assert.True(File.Exists(oldCustomPath));
        var afterBad = await AppManager.Instance.ProfileItems(subId);
        Assert.NotNull(afterBad);
        Assert.Contains(afterBad!, p => p.IndexId == originalId);

        // 3. Valid replacement commits atomically and deletes obsolete old custom file.
        var okCount = await ConfigHandler.AddBatchServers(fixture.TestConfig, validReplacement, subId, isSub: true);
        Assert.Equal(1, okCount);
        Assert.False(File.Exists(oldCustomPath));
        var afterReplace = await AppManager.Instance.ProfileItems(subId);
        Assert.NotNull(afterReplace);
        Assert.Single(afterReplace!);
        Assert.Equal("NewNode1", afterReplace![0].Remarks);
    }

    [Fact]
    public void EvaluateSessionHealth_RequiresPreCoreWhenPresent()
    {
        Assert.True(CoreManager.EvaluateSessionHealth(mainRunning: true, preRequired: false, preRunning: false));
        Assert.True(CoreManager.EvaluateSessionHealth(mainRunning: true, preRequired: true, preRunning: true));
        Assert.False(CoreManager.EvaluateSessionHealth(mainRunning: true, preRequired: true, preRunning: false));
        Assert.False(CoreManager.EvaluateSessionHealth(mainRunning: false, preRequired: true, preRunning: true));
        Assert.False(CoreManager.EvaluateSessionHealth(mainRunning: false, preRequired: false, preRunning: false));
    }

    [Fact]
    public async Task ProbeSocks5NoAuthAsync_RequiresExact0500TwoByteReply()
    {
        // Truncated 1-byte reply -> false
        Assert.False(await RunServerAndProbeAsync([0x05]));
        // Rejected auth (05 FF) -> false
        Assert.False(await RunServerAndProbeAsync([0x05, 0xFF]));
        // Split 2-chunk valid reply (05, then 00) -> true
        Assert.True(await RunServerAndProbeAsync([0x05], [0x00]));

        static async Task<bool> RunServerAndProbeAsync(byte[] firstChunk, byte[]? secondChunk = null)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverTask = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var reqBuf = new byte[3];
                await stream.ReadExactlyAsync(reqBuf);
                await stream.WriteAsync(firstChunk);
                await stream.FlushAsync();
                if (secondChunk != null)
                {
                    await Task.Delay(20);
                    await stream.WriteAsync(secondChunk);
                    await stream.FlushAsync();
                }
            });

            var result = await XvpnController.ProbeSocks5NoAuthAsync(IPAddress.Loopback, port, 1000, CancellationToken.None);
            await serverTask;
            return result;
        }
    }

    [Fact]
    public void IsLoopbackOrWildcardListenerAddress_MatchesOnlyLoopbackAndWildcard()
    {
        Assert.True(XvpnController.IsLoopbackOrWildcardListenerAddress(IPAddress.Loopback));
        Assert.True(XvpnController.IsLoopbackOrWildcardListenerAddress(IPAddress.Parse("127.0.0.2")));
        Assert.True(XvpnController.IsLoopbackOrWildcardListenerAddress(IPAddress.Any));
        Assert.True(XvpnController.IsLoopbackOrWildcardListenerAddress(IPAddress.IPv6Loopback));
        Assert.True(XvpnController.IsLoopbackOrWildcardListenerAddress(IPAddress.IPv6Any));
        Assert.True(XvpnController.IsLoopbackOrWildcardListenerAddress(IPAddress.Loopback.MapToIPv6()));

        Assert.False(XvpnController.IsLoopbackOrWildcardListenerAddress(IPAddress.Parse("192.168.1.10")));
        Assert.False(XvpnController.IsLoopbackOrWildcardListenerAddress(IPAddress.Parse("10.0.0.5")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialRefresh_PreservesCachedSubscriptionAndReportsFailure(bool timeout)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var id = Guid.NewGuid().ToString("N");
        var cached = new ProfileItem { IndexId = id, Subid = id, IsSub = true, Address = "127.0.0.1", Port = 1234 };
        await SQLiteHelper.Instance.InsertAsync(cached);
        await SQLiteHelper.Instance.InsertAsync(new SubItem
        {
            Id = id, Url = url + "/primary", MoreUrl = url + "/secondary", Remarks = "Loopback"
        });
        await CertPemManager.Instance.Init(fixture.TestConfig);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requestCount = 0;
        var serve = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    using var request = await listener.AcceptTcpClientAsync(cts.Token);
                    using var reader = new StreamReader(request.GetStream());
                    var first = await reader.ReadLineAsync(cts.Token);
                    while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                    var primary = first!.Contains("/primary");
                    requestCount++;
                    if (!primary && timeout)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cts.Token);
                    }
                    var body = primary ? "socks://127.0.0.1:3210#new" : " ";
                    var response = $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}";
                    await request.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(response), cts.Token);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        });
        try
        {
            var failures = 0;
            var progress = new List<(int Current, int Total)>();
            var summary = await SubscriptionHandler.UpdateProcessWithSummaryAsync(fixture.TestConfig, id, false,
                (_, _) => Task.CompletedTask, cts.Token, (_, name, _, error) =>
                {
                    Assert.Equal("Loopback", name);
                    if (timeout) Assert.IsType<TimeoutException>(error);
                    failures++;
                },
                (current, total) => progress.Add((current, total)),
                downloadTimeout: timeout ? TimeSpan.FromSeconds(2) : null);
            Assert.Equal((1, 0, 1), summary);
            Assert.Equal((1, 1), Assert.Single(progress));
            Assert.Equal(1, failures);
            Assert.True(requestCount >= 2);
            var remaining = await SQLiteHelper.Instance.TableAsync<ProfileItem>().Where(x => x.Subid == id).ToListAsync();
            Assert.Equal(1234, Assert.Single(remaining).Port);
        }
        finally
        {
            cts.Cancel();
            await serve;
        }
    }

    [Fact]
    public async Task RetestSingleAsync_ClearsStaleSpeedAndDelayWhenAllLaunchAttemptsFail()
    {
        var stubXray = Path.Combine(fixture.TempRoot, "bin", "xray", Utils.GetExeName("xray"));
        File.WriteAllText(stubXray, "invalid-executable-stub");

        var profile = new ProfileItem
        {
            IndexId = "retest-fail-" + Guid.NewGuid().ToString("N"),
            ConfigType = EConfigType.VLESS,
            CoreType = ECoreType.Xray,
            Address = "example.net",
            Port = 443,
            Password = "00000000-0000-0000-0000-000000000001",
            Network = "raw",
            StreamSecurity = "tls",
            Remarks = "StubFailNode",
        };
        await SQLiteHelper.Instance.InsertAsync(profile);

        ProfileExManager.Instance.SetTestDelay(profile.IndexId, 45);
        ProfileExManager.Instance.SetTestSpeed(profile.IndexId, 22.5m);
        await ProfileExManager.Instance.SaveTo();

        Exception? failure = null;
        var result = await XvpnTestAndScoreService.RetestSingleAsync(profile, fixture.TestConfig, CancellationToken.None,
            error => failure = error);
        Assert.NotNull(failure);
        Assert.Contains("two attempts", failure.Message);

        Assert.Equal((0, (double?)null, 0), result);
        var ex = (await ProfileExManager.Instance.GetProfileExs()).First(x => x.IndexId == profile.IndexId);
        Assert.Equal(-1, ex.Delay);
        Assert.Equal(0m, ex.Speed);
    }

    [Fact]
    public async Task AddBatchServers_WithExplicitCustomCoreType_RejectsHtmlAndMalformedJsonAndPreservesExistingSub()
    {
        var subId = "sub-custom-core-" + Guid.NewGuid().ToString("N");
        await SQLiteHelper.Instance.InsertAsync(new SubItem
        {
            Id = subId,
            Remarks = "CustomXraySub",
            CustomCoreType = ECoreType.Xray,
            Enabled = true,
        });

        var oldCustomFile = $"custom-orig-{Guid.NewGuid():N}.json";
        var oldCustomPath = Path.Combine(fixture.ConfigsDir, oldCustomFile);
        File.WriteAllText(oldCustomPath, """{"outbounds":[{"protocol":"vless","tag":"proxy"}]}""");

        var originalId = Utils.GetGuid(false);
        await SQLiteHelper.Instance.InsertAsync(new ProfileItem
        {
            IndexId = originalId,
            Subid = subId,
            IsSub = true,
            ConfigType = EConfigType.Custom,
            CoreType = ECoreType.Xray,
            Remarks = "OriginalCustom",
            Address = oldCustomFile,
        });

        foreach (var badPayload in new[]
        {
            "<html>Error 502</html>",
            "{broken-json",
            """{"log":{}}""",
            """{"outbounds":[{}]}""",
            """{"outbounds":[{"protocol":"freedom"}]}""",
            """{"outbounds":[{"protocol":"vless"}]}""",
        })
        {
            var res = await ConfigHandler.AddBatchServers(fixture.TestConfig, badPayload, subId, isSub: true);
            Assert.Equal(-1, res);
            Assert.True(File.Exists(oldCustomPath));
            var rows = await AppManager.Instance.ProfileItems(subId);
            Assert.NotNull(rows);
            Assert.Contains(rows!, r => r.IndexId == originalId);
        }

        Assert.False(ConfigHandler.IsValidRawCustomCorePayload("proxies: []", ECoreType.mihomo, out _));
        Assert.False(ConfigHandler.IsValidRawCustomCorePayload("proxies: null", ECoreType.mihomo, out _));
        Assert.False(ConfigHandler.IsValidRawCustomCorePayload("""{"error":"unauthorized"}""", ECoreType.hysteria2, out _));
        Assert.True(ConfigHandler.IsValidRawCustomCorePayload("proxies:\n  - name: n1\n    type: vless\n    server: example.net\n    port: 443", ECoreType.mihomo, out _));

        const string validXray = """{"outbounds":[{"protocol":"vless","tag":"proxy","settings":{"vnext":[{"address":"example.net","port":443,"users":[{"id":"00000000-0000-0000-0000-000000000001"}]}]}}]}""";
        var ok = await ConfigHandler.AddBatchServers(fixture.TestConfig, validXray, subId, isSub: true);
        Assert.Equal(1, ok);
        Assert.False(File.Exists(oldCustomPath));
        var updated = await AppManager.Instance.ProfileItems(subId);
        Assert.NotNull(updated);
        Assert.Single(updated!);
        Assert.NotEqual(originalId, updated![0].IndexId);
    }

    [Fact]
    public async Task AddBatchServers_DoesNotQueueOrphanedSortMetadataOnCancellation()
    {
        var seedId = "sort-seed-" + Guid.NewGuid().ToString("N");
        ProfileExManager.Instance.SetSort(seedId, 50);
        var beforeIds = (await ProfileExManager.Instance.GetProfileExs())
            .Select(x => x.IndexId)
            .ToHashSet(StringComparer.Ordinal);

        var subId = "sub-sort-cancel-" + Guid.NewGuid().ToString("N");
        var existingId = Utils.GetGuid(false);
        await SQLiteHelper.Instance.InsertAsync(new ProfileItem
        {
            IndexId = existingId,
            Subid = subId,
            IsSub = true,
            ConfigType = EConfigType.VLESS,
            Remarks = "KeepExisting",
            Address = "example.net",
            Port = 443,
        });

        const string validPayload = "vless://00000000-0000-0000-0000-000000000002@example.net:443?security=tls&type=raw#CancelSortNode";
        var observedStagedCount = 0;

        using (var cts = new CancellationTokenSource())
        {
            ConfigHandler.AfterStagingBeforeCommitTestHook.Value = count =>
            {
                observedStagedCount = count;
                cts.Cancel();
            };
            try
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    ConfigHandler.AddBatchServers(fixture.TestConfig, validPayload, subId, isSub: true, cts.Token));
            }
            finally
            {
                ConfigHandler.AfterStagingBeforeCommitTestHook.Value = null;
            }
        }

        Assert.Equal(1, observedStagedCount);

        var rows = await AppManager.Instance.ProfileItems(subId);
        Assert.NotNull(rows);
        Assert.Single(rows!);
        Assert.Equal(existingId, rows![0].IndexId);
        Assert.DoesNotContain(rows!, r => r.Remarks == "CancelSortNode");

        var afterIds = (await ProfileExManager.Instance.GetProfileExs())
            .Select(x => x.IndexId)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(beforeIds, afterIds);
    }

    [Fact]
    public void ResolveOwnedProbeAddress_PreventsMismatchedEndpointAndForeignShadowing()
    {
        const int port = 10808;
        const int ownPid = 1001;
        const int foreignPid = 2002;

        // Owned 127.0.0.2 + foreign 127.0.0.1 -> must return null
        Assert.Null(XvpnController.ResolveOwnedProbeAddress(
            port, ownPid, null,
            [
                new(IPAddress.Parse("127.0.0.2"), port, ownPid),
                new(IPAddress.Loopback, port, foreignPid),
            ],
            []));

        // Owned [::1] + foreign 127.0.0.1 -> must return null (system proxy uses IPv4 127.0.0.1)
        Assert.Null(XvpnController.ResolveOwnedProbeAddress(
            port, ownPid, null,
            [new(IPAddress.Loopback, port, foreignPid)],
            [new(IPAddress.IPv6Loopback, port, ownPid)]));

        // Owned [::1] only (no IPv4 listener) -> must return null
        Assert.Null(XvpnController.ResolveOwnedProbeAddress(
            port, ownPid, null,
            [],
            [new(IPAddress.IPv6Loopback, port, ownPid)]));

        // Owned 0.0.0.0 shadowed by foreign 127.0.0.1 -> must return null
        Assert.Null(XvpnController.ResolveOwnedProbeAddress(
            port, ownPid, null,
            [
                new(IPAddress.Any, port, ownPid),
                new(IPAddress.Loopback, port, foreignPid),
            ],
            []));

        // Owned 0.0.0.0 with no 127.0.0.1 shadow -> returns 127.0.0.1
        Assert.Equal(
            IPAddress.Loopback,
            XvpnController.ResolveOwnedProbeAddress(
                port, ownPid, null,
                [new(IPAddress.Any, port, ownPid)],
                []));

        // Owned [::] with no IPv4 listener -> must return null (cannot authorize IPv4 127.0.0.1 proxy)
        Assert.Null(XvpnController.ResolveOwnedProbeAddress(
            port, ownPid, null,
            [],
            [new(IPAddress.IPv6Any, port, ownPid)]));
    }

    [Fact]
    public async Task AddBatchServers_RejectsNonProxyFullConfigsAcrossDefaultAndExplicitCoreImporters()
    {
        const string freedomFull = """{"inbounds":[],"outbounds":[{"protocol":"freedom","tag":"direct","settings":{}}]}""";
        const string directSingboxFull = """{"inbounds":[],"outbounds":[{"type":"direct","tag":"direct"}]}""";
        const string emptyClash = "mixed-port: 7890\nrules: []\nproxies: []";
        const string fakeEndpointDirect = """{"inbounds":[],"endpoints":[{"type":"direct","peers":[{}]}]}""";
        const string fakeEndpointWgEmptyPeer = """{"inbounds":[],"endpoints":[{"type":"wireguard","peers":[{}]}]}""";
        const string unknownV2rayProto = """{"inbounds":[],"outbounds":[{"protocol":"unknown_proto","tag":"p","settings":{"foo":"bar"}}]}""";
        const string mihomoDirectProxy = "mixed-port: 7890\nrules: []\nproxies:\n  - name: d1\n    type: direct\n    server: 127.0.0.1\n    port: 8080";
        const string hy2EmptyAuthSeq = "server: example.net:443\nlisten: 127.0.0.1:1080\nup: 10 mbps\ndown: 50 mbps\nauth: []";
        const string hy2AuthBoolYaml = "server: example.net:443\nlisten: 127.0.0.1:1080\nup: 10 mbps\ndown: 50 mbps\nauth: false";
        const string hy2AuthIntYaml = "server: example.net:443\nlisten: 127.0.0.1:1080\nup: 10 mbps\ndown: 50 mbps\nauth: 123";
        const string hy2AuthBoolJson = """{"server":"example.net:443","listen":"127.0.0.1:1080","up":"10 mbps","down":"50 mbps","auth":false}""";
        const string hy2AuthIntJson = """{"server":"example.net:443","listen":"127.0.0.1:1080","up":"10 mbps","down":"50 mbps","auth":123}""";
        const string hy2AuthInf = "server: example.net:443\nauth: .inf";
        const string hy2AuthNegInf = "server: example.net:443\nauth: -.Inf";
        const string hy2AuthNan = "server: example.net:443\nauth: .nan";
        const string hy2AuthBin = "server: example.net:443\nauth: 0b101";
        const string hy2AuthPaddedKey = "server: example.net:443\n\"auth \": secret";
        const string mihomoBoolTagPort = "mixed-port: 7890\nrules: []\nproxies:\n  - name: n1\n    type: vless\n    server: example.net\n    port: !!bool 443";
        const string mihomoPaddedServerKey = "mixed-port: 7890\nrules: []\nproxies:\n  - name: n1\n    type: vless\n    \"server \": example.net\n    port: 443";
        const string hy2AuthHexUnderscore = "server: example.net:443\nauth: 0x_0A_74_AE";
        const string hy2AuthDateOnly = "server: example.net:443\nauth: 2026-12-25";

        var badPayloads = new[]
        {
            freedomFull,
            directSingboxFull,
            emptyClash,
            fakeEndpointDirect,
            fakeEndpointWgEmptyPeer,
            unknownV2rayProto,
            mihomoDirectProxy,
            hy2EmptyAuthSeq,
            hy2AuthBoolYaml,
            hy2AuthIntYaml,
            hy2AuthBoolJson,
            hy2AuthIntJson,
            hy2AuthInf,
            hy2AuthNegInf,
            hy2AuthNan,
            hy2AuthBin,
            hy2AuthPaddedKey,
            mihomoBoolTagPort,
            mihomoPaddedServerKey,
            hy2AuthHexUnderscore,
            hy2AuthDateOnly,
        };

        var scenarios = new (string Label, ECoreType? CoreType)[]
        {
            ("default", null),
            ("xray", ECoreType.Xray),
            ("singbox", ECoreType.sing_box),
            ("mihomo", ECoreType.mihomo),
        };

        foreach (var (label, coreType) in scenarios)
        {
            var subId = $"sub-bypass-{label}-{Guid.NewGuid():N}";
            await SQLiteHelper.Instance.InsertAsync(new SubItem
            {
                Id = subId,
                Remarks = $"BypassCheck-{label}",
                CustomCoreType = coreType,
                Enabled = true,
            });

            var oldFile = $"keep-{label}-{Guid.NewGuid():N}.json";
            var oldPath = Path.Combine(fixture.ConfigsDir, oldFile);
            const string originalContent = """{"outbounds":[{"protocol":"vless","tag":"proxy","settings":{"vnext":[{"address":"example.net","port":443,"users":[{"id":"00000000-0000-0000-0000-000000000001"}]}]}}]}""";
            File.WriteAllText(oldPath, originalContent);

            var originalId = Utils.GetGuid(false);
            await SQLiteHelper.Instance.InsertAsync(new ProfileItem
            {
                IndexId = originalId,
                Subid = subId,
                IsSub = true,
                ConfigType = EConfigType.Custom,
                CoreType = coreType ?? ECoreType.Xray,
                Remarks = $"Keep-{label}",
                Address = oldFile,
            });

            var expectedFiles = Directory.GetFiles(fixture.ConfigsDir)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var badPayload in badPayloads)
            {
                var res = await ConfigHandler.AddBatchServers(fixture.TestConfig, badPayload, subId, isSub: true);
                Assert.Equal(-1, res);
                Assert.True(File.Exists(oldPath));
                Assert.Equal(originalContent, File.ReadAllText(oldPath));
                var currentFiles = Directory.GetFiles(fixture.ConfigsDir)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                Assert.Equal(expectedFiles, currentFiles);
                var rows = await AppManager.Instance.ProfileItems(subId);
                Assert.NotNull(rows);
                Assert.Single(rows!);
                Assert.Equal(originalId, rows![0].IndexId);
            }
        }

        // Valid quoted numeric and plain string Hysteria2 auth values must still pass.
        Assert.Null(Hysteria2Fmt.ResolveFull2(hy2AuthBoolYaml, "hy2"));
        Assert.Null(Hysteria2Fmt.ResolveFull2(hy2AuthIntYaml, "hy2"));
        var validQuoted = Hysteria2Fmt.ResolveFull2("server: example.net:443\nauth: \"123\"", "hy2");
        Assert.NotNull(validQuoted);
        SafeConfigPathPolicy.TryDeleteTempFile(validQuoted!.Address);
        var validPlain = Hysteria2Fmt.ResolveFull2("server: example.net:443\nauth: secret-token", "hy2");
        Assert.NotNull(validPlain);
        SafeConfigPathPolicy.TryDeleteTempFile(validPlain!.Address);
        var validHexPrefix = Hysteria2Fmt.ResolveFull2("server: example.net:443\nauth: 0x-secret", "hy2");
        Assert.NotNull(validHexPrefix);
        SafeConfigPathPolicy.TryDeleteTempFile(validHexPrefix!.Address);
        var validComma = Hysteria2Fmt.ResolveFull2("server: example.net:443\nauth: 1,234", "hy2");
        Assert.NotNull(validComma);
        SafeConfigPathPolicy.TryDeleteTempFile(validComma!.Address);
        var validDoubleT = Hysteria2Fmt.ResolveFull2("server: example.net:443\nauth: 2026-12-25TT12:00:00", "hy2");
        Assert.NotNull(validDoubleT);
        SafeConfigPathPolicy.TryDeleteTempFile(validDoubleT!.Address);
    }
}
