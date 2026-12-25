using System.Diagnostics;
using System.Text.Json;
using ServiceLib.Enums;
using ServiceLib.Models.Entities;
using ServiceLib.Helper;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Models.Configs;
using SQLite;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

[Collection("StartupPathSerial")]
public sealed class Gate2LifecycleAndProxyTests(IsolatedDbFixture fixture)
{
    private sealed class FakeSysProxyDriver : ISysProxyDriver
    {
        public EffectiveSysProxyState Current { get; set; } = new(false, string.Empty, string.Empty, string.Empty);
        public bool HasReadableState { get; set; } = true;
        public Func<Config, AppliedProxyStamp, SysProxyApplyResult>? OnApply { get; set; }
        public Func<Config, AppliedProxyStamp, SysProxyReleaseResult>? OnRelease { get; set; }
        public int ApplyCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public bool LastSkippedExternal { get; private set; }
        public long? FirstReleaseElapsedMs { get; private set; }
        public Stopwatch? Clock { get; set; }

        public bool TryGetCurrentState(out EffectiveSysProxyState state)
        {
            state = Current;
            return HasReadableState;
        }

        public Task<SysProxyApplyResult> ApplyAsync(Config config, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            ApplyCount++;

            var port = config.Inbound?.FirstOrDefault(i => i.Protocol == nameof(EInboundProtocol.socks))?.LocalPort ?? 10808;
            var mode = config.SystemProxyItem?.SysProxyType ?? ESysProxyType.ForcedClear;
            var stamp = mode == ESysProxyType.Pac
                ? new AppliedProxyStamp(ESysProxyType.Pac, string.Empty, string.Empty, $"http://127.0.0.1:{port + 1}/pac?t=1")
                : new AppliedProxyStamp(ESysProxyType.ForcedChange, $"127.0.0.1:{port}", "<local>;localhost", string.Empty);

            if (OnApply != null)
            {
                return Task.FromResult(OnApply(config, stamp));
            }

            Current = mode == ESysProxyType.Pac
                ? new EffectiveSysProxyState(false, string.Empty, string.Empty, stamp.AutoConfigUrl)
                : new EffectiveSysProxyState(true, stamp.ProxyServer, stamp.ProxyOverride, string.Empty);
            return Task.FromResult(new SysProxyApplyResult(true, stamp, null));
        }

        public Task<SysProxyReleaseResult> ReleaseOwnedAsync(Config config, AppliedProxyStamp ownedStamp, CancellationToken ct = default)
        {
            ReleaseCount++;
            if (FirstReleaseElapsedMs == null && Clock != null)
            {
                FirstReleaseElapsedMs = Clock.ElapsedMilliseconds;
            }

            if (OnRelease != null)
            {
                var custom = OnRelease(config, ownedStamp);
                LastSkippedExternal = custom.SkippedExternalModification;
                return Task.FromResult(custom);
            }

            if (!Current.ProxyEnabled && string.IsNullOrEmpty(Current.AutoConfigUrl))
            {
                LastSkippedExternal = false;
                return Task.FromResult(new SysProxyReleaseResult(true, false));
            }

            if (!SysProxyHandler.MatchesStamp(Current, ownedStamp))
            {
                LastSkippedExternal = true;
                return Task.FromResult(new SysProxyReleaseResult(true, true));
            }

            Current = new EffectiveSysProxyState(false, string.Empty, string.Empty, string.Empty);
            LastSkippedExternal = false;
            return Task.FromResult(new SysProxyReleaseResult(true, false));
        }
    }

    private sealed class FakeCoreSessionAdapter : IXvpnCoreSessionAdapter
    {
        public bool IsSessionHealthy { get; set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public bool FailStop { get; set; }
        public Func<Config, int, CancellationToken, Task<XvpnCoreStartResult>>? OnStart { get; set; }

        public async Task<XvpnCoreStartResult> StartAndVerifyCoreAsync(Config config, int localPort, CancellationToken ct)
        {
            StartCount++;
            if (OnStart != null)
            {
                return await OnStart(config, localPort, ct);
            }

            IsSessionHealthy = true;
            return new XvpnCoreStartResult(true, "Test Node", string.Empty);
        }

        public Task StopCoreAsync()
        {
            StopCount++;
            if (FailStop) throw new InvalidOperationException("Simulated OS failure");
            IsSessionHealthy = false;
            return Task.CompletedTask;
        }
    }

    private static Config MakeConfig(ESysProxyType sysProxyType, int port = 10808)
    {
        return new Config
        {
            Inbound = [new InItem { Protocol = nameof(EInboundProtocol.socks), LocalPort = port }],
            SystemProxyItem = new SystemProxyItem
            {
                SysProxyType = sysProxyType,
                NotProxyLocalAddress = true,
                SystemProxyExceptions = "localhost",
            },
            TunModeItem = new TunModeItem { EnableTun = false },
            CoreBasicItem = new CoreBasicItem { Loglevel = "warning" },
            SimpleDNSItem = new SimpleDNSItem
            {
                DirectDNS = "localhost",
                BootstrapDNS = "1.1.1.1",
                RemoteDNS = "https://cloudflare-dns.com/dns-query",
            },
            GuiItem = new GUIItem(),
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutoSwitch_RetriesPreviousServerWhenStartFails(bool throws)
    {
        var oldId = Guid.NewGuid().ToString();
        var candidate = Guid.NewGuid().ToString();
        await SQLiteHelper.Instance.InsertAsync(new ProfileItem {
            IndexId = oldId, Remarks = "Previous", ConfigType = EConfigType.SOCKS,
            Address = "127.0.0.1", Port = 9876
        });
        var core = new FakeCoreSessionAdapter();
        var controller = new XvpnController(new FakeSysProxyDriver(), core);
        var config = MakeConfig(ESysProxyType.ForcedClear);
        config.IndexId = candidate;
        controller.InitializeForTesting(config, fixture.TempRoot);
        core.OnStart = (cfg, _, _) =>
        {
            core.IsSessionHealthy = cfg.IndexId == oldId;
            if (!core.IsSessionHealthy && throws) throw new IOException("Simulated start failure");
            return Task.FromResult(new XvpnCoreStartResult(core.IsSessionHealthy, "Test", "Failed"));
        };
        try
        {
            var result = await controller.StartWithRecoveryAsync(oldId, 9876, CancellationToken.None);
            Assert.True(result.Success);
            Assert.Equal(2, core.StartCount);
            Assert.Equal(oldId, config.IndexId);
            Assert.True(core.IsSessionHealthy);
        }
        finally { await SQLiteHelper.Instance.DeleteAsync(new ProfileItem { IndexId = oldId }); }
    }

    [Fact]
    public async Task AutoSwitch_UserCancellationNeverRestartsPreviousServer()
    {
        using var cts = new CancellationTokenSource();
        var core = new FakeCoreSessionAdapter();
        var controller = new XvpnController(new FakeSysProxyDriver(), core);
        var config = MakeConfig(ESysProxyType.ForcedClear);
        config.IndexId = "candidate";
        controller.InitializeForTesting(config, fixture.TempRoot);
        core.OnStart = (_, _, _) =>
        {
            cts.Cancel();
            return Task.FromResult(new XvpnCoreStartResult(false, "", "Canceled"));
        };
        var result = await controller.StartWithRecoveryAsync("previous", 9876, cts.Token);
        Assert.False(result.Success);
        Assert.Equal(1, core.StartCount);
    }

    [Fact]
    public async Task FailedStop_ShowsRetryInsteadOfDisconnected()
    {
        var core = new FakeCoreSessionAdapter { FailStop = true };
        var controller = new XvpnController(new FakeSysProxyDriver(), core);
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedClear), fixture.TempRoot);
        var toasts = new List<string>();
        controller.Toast += toasts.Add;
        Assert.True(await controller.ConnectAsync());
        await controller.DisconnectAsync();
        Assert.True((await controller.GetSnapshotAsync()).CleanupPending);
        Assert.DoesNotContain("Disconnected.", toasts);
        Assert.False(await controller.ConnectAsync());
        core.FailStop = false;
        await controller.DisconnectAsync();
        Assert.Equal(2, core.StopCount);
        Assert.False((await controller.GetSnapshotAsync()).CleanupPending);
        Assert.Contains("Disconnected.", toasts);
    }

    [Fact]
    public async Task WindowsDriver_PartialWriteDoesNotDiscardCleanupOrClearWithoutExactMatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var config = MakeConfig(ESysProxyType.ForcedChange);
        var current = new EffectiveSysProxyState(false, "", "", "");
        var clears = 0;
        var driver = new SystemSysProxyDriver(
            (out EffectiveSysProxyState state) => { state = current; return true; },
            (server, _) => { current = new(true, server, "other", ""); return false; },
            _ => { clears++; return true; });
        var failed = await driver.ApplyAsync(config);
        Assert.False(failed.Success);
        var stamp = Assert.IsType<AppliedProxyStamp>(failed.ResidualDirtyStamp);
        Assert.False((await driver.ReleaseOwnedAsync(config, stamp)).Success);
        Assert.Equal(0, clears);
    }

    [Fact]
    public async Task WindowsDriver_UnknownReadbackKeepsStamp_AndNeverClearsAnExternalReplacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        var config = MakeConfig(ESysProxyType.ForcedChange);
        var current = new EffectiveSysProxyState(false, "", "", "", AutoDetect: true);
        var readable = true;
        var clears = 0;
        var writes = 0;
        var driver = new SystemSysProxyDriver(
            (out EffectiveSysProxyState state) => { state = current; return readable; },
            (server, bypass) =>
            {
                writes++;
                current = new(true, server, bypass, "");
                readable = false;
                return true;
            },
            _ => { clears++; return true; });

        var apply = await driver.ApplyAsync(config);
        Assert.False(apply.Success);
        var stamp = Assert.IsType<AppliedProxyStamp>(apply.ResidualDirtyStamp);
        Assert.True(stamp.RestoreAutoDetect);
        Assert.False((await driver.ReleaseOwnedAsync(config, stamp)).Success);
        Assert.False((await driver.ApplyAsync(config)).Success);
        readable = true;
        current = new(true, "127.0.0.1:2222", "", "");
        Assert.True((await driver.ReleaseOwnedAsync(config, stamp)).SkippedExternalModification);
        Assert.False((await driver.ApplyAsync(config)).Success);
        current = new(false, "", "", "http://localhost/other.pac");
        Assert.False((await driver.ApplyAsync(config)).Success);
        Assert.Equal(1, writes);
        Assert.Equal(0, clears);
    }

    [Fact]
    public async Task WindowsDriver_FailedAutoDetectRestore_RemainsUnresolvedOnRetry()
    {
        if (!OperatingSystem.IsWindows()) return;
        var config = MakeConfig(ESysProxyType.ForcedChange);
        var current = new EffectiveSysProxyState(false, "", "", "", true);
        var driver = new SystemSysProxyDriver(
            (out EffectiveSysProxyState state) => { state = current; return true; },
            (server, bypass) => { current = new(true, server, bypass, ""); return true; },
            _ => { current = new(false, "", "", "", false); return true; });
        var stamp = Assert.IsType<AppliedProxyStamp>((await driver.ApplyAsync(config)).AppliedStamp);
        Assert.False((await driver.ReleaseOwnedAsync(config, stamp)).Success);
        Assert.False((await driver.ReleaseOwnedAsync(config, stamp)).Success);
        current = current with { AutoDetect = true };
        Assert.True((await driver.ReleaseOwnedAsync(config, stamp)).Success);
    }

    [Fact]
    public async Task WindowsDriver_ReconnectReusesOwnership_AndRestoresAutoDetect()
    {
        if (!OperatingSystem.IsWindows()) return;
        var before = new EffectiveSysProxyState(false, "", "", "", AutoDetect: true);
        var current = before;
        var writes = 0;
        var driver = new SystemSysProxyDriver(
            (out EffectiveSysProxyState state) => { state = current; return true; },
            (server, bypass) => { writes++; current = new(true, server, bypass, ""); return true; },
            auto => { current = new(false, "", "", "", auto); return true; });
        var controller = new XvpnController(driver, new FakeCoreSessionAdapter());
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedChange), fixture.TempRoot);
        Assert.True(await controller.ConnectAsync());
        Assert.True(await controller.ConnectAsync());
        Assert.Equal(1, writes);
        await controller.DisconnectAsync();
        Assert.Equal(before, current);
        Assert.False(controller.HasOwnedSystemProxy);
    }

    [Fact]
    public async Task UnownedExternalProxy_PreservedAcrossConnectDisconnectUnexpectedExitAndShutdown()
    {
        var external = new EffectiveSysProxyState(true, "127.0.0.1:7890", "<local>", string.Empty);
        var driver = new FakeSysProxyDriver { Current = external };
        var core = new FakeCoreSessionAdapter();
        var controller = new XvpnController(driver, core);
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedClear), fixture.TempRoot);

        // Disconnected disconnect RPC must not touch external proxy.
        await controller.DisconnectAsync();
        Assert.Equal(external, driver.Current);
        Assert.Equal(0, driver.ReleaseCount);

        // Connect with System Proxy disabled preserves external proxy.
        Assert.True(await controller.ConnectAsync());
        Assert.False(controller.HasOwnedSystemProxy);
        Assert.Equal(external, driver.Current);
        Assert.Equal(0, driver.ApplyCount);

        // Unexpected core exit preserves external proxy.
        core.IsSessionHealthy = false;
        controller.TriggerCoreExitedForTesting();
        await Task.Delay(120);
        Assert.Equal(external, driver.Current);
        Assert.Equal(0, driver.ReleaseCount);

        // Reconnect then disconnect and shutdown preserve external proxy.
        Assert.True(await controller.ConnectAsync());
        await controller.DisconnectAsync();
        var shutdown = await controller.ShutdownAsync();

        Assert.True(shutdown.MandatoryClean);
        Assert.Equal(external, driver.Current);
        Assert.Equal(0, driver.ApplyCount);
        Assert.Equal(0, driver.ReleaseCount);
    }

    [Fact]
    public async Task FailedProxyApply_NeverClaimsOwnership_AndResidualDirtyStampRetriesCleanup()
    {
        var driver = new FakeSysProxyDriver
        {
            OnApply = (_, _) => new SysProxyApplyResult(false, null, null),
        };
        var core = new FakeCoreSessionAdapter();
        var controller = new XvpnController(driver, core);
        var toasts = new List<string>();
        controller.Toast += msg => toasts.Add(msg);
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedChange), fixture.TempRoot);

        // Failed apply during ConnectAsync stops core and never claims ownership.
        Assert.False(await controller.ConnectAsync());
        Assert.False(controller.IsConnected);
        Assert.False(controller.HasOwnedSystemProxy);
        Assert.True(core.StopCount >= 1);
        Assert.Contains(toasts, t => t.Contains("Failed to apply", StringComparison.OrdinalIgnoreCase));

        // Connect without proxy, then fail SetSysProxyAsync(true) -> reverts config.
        var cfg = MakeConfig(ESysProxyType.ForcedClear);
        controller = new XvpnController(driver, core);
        toasts.Clear();
        controller.Toast += msg => toasts.Add(msg);
        controller.InitializeForTesting(cfg, fixture.TempRoot);
        Assert.True(await controller.ConnectAsync());
        await controller.SetSysProxyAsync(true);
        Assert.Equal(ESysProxyType.ForcedClear, cfg.SystemProxyItem.SysProxyType);
        Assert.False(controller.HasOwnedSystemProxy);
        Assert.Contains(toasts, t => t.Contains("Failed to enable", StringComparison.OrdinalIgnoreCase));

        // Residual dirty partial apply retains ownership if immediate release fails, then cleans on shutdown.
        var releaseAttempts = 0;
        var dirtyDriver = new FakeSysProxyDriver
        {
            OnApply = (_, stamp) =>
            {
                return new SysProxyApplyResult(false, null, stamp);
            },
            OnRelease = (_, _) =>
            {
                releaseAttempts++;
                return releaseAttempts == 1
                    ? new SysProxyReleaseResult(false, false)
                    : new SysProxyReleaseResult(true, false);
            },
        };
        var dirtyController = new XvpnController(dirtyDriver, new FakeCoreSessionAdapter());
        dirtyController.InitializeForTesting(MakeConfig(ESysProxyType.ForcedChange), fixture.TempRoot);

        Assert.False(await dirtyController.ConnectAsync());
        Assert.True(dirtyController.HasOwnedSystemProxy);

        var shutdown = await dirtyController.ShutdownAsync();
        Assert.True(shutdown.ProxyClean);
        Assert.False(dirtyController.HasOwnedSystemProxy);
        Assert.True(releaseAttempts >= 2);
    }

    [Fact]
    public async Task PartialProxyEnableShowsOwnershipUntilUserRetriesRemoval()
    {
        var canRelease = false;
        var driver = new FakeSysProxyDriver
        {
            OnApply = (_, stamp) => new SysProxyApplyResult(false, null, stamp),
            OnRelease = (_, _) => new SysProxyReleaseResult(canRelease, false)
        };
        var controller = new XvpnController(driver, new FakeCoreSessionAdapter());
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedClear), fixture.TempRoot);
        Assert.True(await controller.ConnectAsync());
        await controller.SetSysProxyAsync(true);
        Assert.True((await controller.GetSnapshotAsync()).SysProxyEnabled);
        canRelease = true;
        await controller.SetSysProxyAsync(false);
        Assert.False((await controller.GetSnapshotAsync()).SysProxyEnabled);
        await controller.ShutdownAsync();
    }

    [Fact]
    public async Task FailedProxyRemoval_PreservesOwnershipUntilShutdownRetrySucceeds()
    {
        var allowRelease = false;
        var driver = new FakeSysProxyDriver
        {
            OnRelease = (_, _) => allowRelease
                ? new SysProxyReleaseResult(true, false)
                : new SysProxyReleaseResult(false, false),
        };
        var core = new FakeCoreSessionAdapter();
        var toasts = new List<string>();
        var controller = new XvpnController(driver, core);
        controller.Toast += msg => toasts.Add(msg);
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedChange), fixture.TempRoot);

        Assert.True(await controller.ConnectAsync());
        Assert.True(controller.HasOwnedSystemProxy);

        await controller.SetSysProxyAsync(false);
        Assert.True(controller.HasOwnedSystemProxy);
        Assert.True((await controller.GetSnapshotAsync()).SysProxyEnabled);

        await controller.DisconnectAsync();
        Assert.True(controller.HasOwnedSystemProxy);
        Assert.Contains(toasts, t => t.Contains("Failed to clear", StringComparison.OrdinalIgnoreCase));

        allowRelease = true;
        var shutdown = await controller.ShutdownAsync();
        Assert.True(shutdown.ProxyClean);
        Assert.False(controller.HasOwnedSystemProxy);
    }

    [Fact]
    public async Task ExternalProxyReplacement_IsSkippedWithoutClearingExternalSettings()
    {
        EffectiveSysProxyState[] replacements =
        [
            new(true, "127.0.0.1:7890", "<local>;localhost", string.Empty),
            new(false, string.Empty, string.Empty, "http://corp.local/proxy.pac"),
            new(true, "127.0.0.1:10808", "<local>;*.corp.local", string.Empty),
        ];

        foreach (var replacement in replacements)
        {
            var driver = new FakeSysProxyDriver();
            var core = new FakeCoreSessionAdapter();
            var controller = new XvpnController(driver, core);
            controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedChange), fixture.TempRoot);

            Assert.True(await controller.ConnectAsync());
            Assert.True(controller.HasOwnedSystemProxy);

            // External app replaces proxy settings while XVPN is connected.
            driver.Current = replacement;

            await controller.DisconnectAsync();
            Assert.True(driver.LastSkippedExternal);
            Assert.False(controller.HasOwnedSystemProxy);
            Assert.Equal(replacement, driver.Current);
        }
    }

    [Fact]
    public async Task DisconnectDuringPendingConnect_CancelsImmediatelyWithoutApplyingProxyOrConnectedToast()
    {
        var enteredConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var core = new FakeCoreSessionAdapter
        {
            OnStart = async (_, _, ct) =>
            {
                enteredConnect.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new XvpnCoreStartResult(true, "ShouldNotReach", string.Empty);
            },
        };
        var driver = new FakeSysProxyDriver();
        var toasts = new List<string>();
        var controller = new XvpnController(driver, core);
        controller.Toast += msg => toasts.Add(msg);
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedChange), fixture.TempRoot);

        var connectTask = controller.ConnectAsync();
        await enteredConnect.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var sw = Stopwatch.StartNew();
        await controller.DisconnectAsync();
        var connected = await connectTask.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.False(connected);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(0, driver.ApplyCount);
        Assert.False(controller.IsConnected);
        Assert.False(controller.IsConnecting);
        Assert.DoesNotContain(toasts, t => t.StartsWith("Connected:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShutdownAsync_PrioritizesProxyAndCoreAheadOfSlowBackgroundTask()
    {
        var sw = new Stopwatch();
        var driver = new FakeSysProxyDriver { Clock = sw };
        var core = new FakeCoreSessionAdapter();
        var controller = new XvpnController(driver, core);
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedChange), fixture.TempRoot);

        Assert.True(await controller.ConnectAsync());
        controller.AddBackgroundTaskForTesting(Task.Delay(TimeSpan.FromSeconds(5)));

        sw.Start();
        var result = await controller.ShutdownAsync(
            lockTimeout: TimeSpan.FromSeconds(2),
            backgroundDrainTimeout: TimeSpan.FromMilliseconds(150));

        Assert.True(result.MandatoryClean);
        Assert.False(result.BackgroundDrained);
        Assert.False(result.FullyQuiesced);
        Assert.False(controller.HasOwnedSystemProxy);
        Assert.NotNull(driver.FirstReleaseElapsedMs);
        Assert.True(driver.FirstReleaseElapsedMs!.Value < 500);
        Assert.True(core.StopCount >= 1);
    }

    [Fact]
    public async Task ShutdownAsync_WhenLifecycleLockWedged_PerformsEmergencyCleanup()
    {
        var driver = new FakeSysProxyDriver();
        var core = new FakeCoreSessionAdapter();
        var controller = new XvpnController(driver, core);
        controller.InitializeForTesting(MakeConfig(ESysProxyType.ForcedChange), fixture.TempRoot);

        Assert.True(await controller.ConnectAsync());
        Assert.True(controller.HasOwnedSystemProxy);

        await controller.LifecycleLockForTesting.WaitAsync();
        try
        {
            var result = await controller.ShutdownAsync(
                lockTimeout: TimeSpan.FromMilliseconds(80),
                backgroundDrainTimeout: TimeSpan.FromMilliseconds(50));

            Assert.False(result.LockAcquired);
            Assert.True(result.MandatoryClean);
            Assert.False(result.FullyQuiesced);
            Assert.False(controller.HasOwnedSystemProxy);
            Assert.True(core.StopCount >= 1);
        }
        finally
        {
            controller.LifecycleLockForTesting.Release();
        }
    }

    [Fact]
    public void DiagnosticsFormatter_RedactsPrivateDnsAndErrors_AndTruncatesSurrogatesSafely()
    {
        using var doc = JsonDocument.Parse("""
            {
              "PublicLocal": "localhost",
              "PublicCf": "https://cloudflare-dns.com/dns-query",
              "ChinaDns": "https://dns.alidns.com/dns-query",
              "ChinaIp": "223.5.5.5",
              "PrivateDoH": "https://doh.private.example/dns-query?token=supersecret123",
              "Empty": "   "
            }
            """);

        var denied = 0;
        Assert.Equal("localhost", XvpnDiagnosticsFormatter.ClassifyDnsField(doc.RootElement, "PublicLocal", ref denied));
        Assert.Equal("https://cloudflare-dns.com/dns-query", XvpnDiagnosticsFormatter.ClassifyDnsField(doc.RootElement, "PublicCf", ref denied));
        Assert.Equal("DENIED", XvpnDiagnosticsFormatter.ClassifyDnsField(doc.RootElement, "ChinaDns", ref denied));
        Assert.Equal("DENIED", XvpnDiagnosticsFormatter.ClassifyDnsField(doc.RootElement, "ChinaIp", ref denied));
        var privateResult = XvpnDiagnosticsFormatter.ClassifyDnsField(doc.RootElement, "PrivateDoH", ref denied);
        Assert.Equal("CUSTOM_CLEAN_REDACTED", privateResult);
        Assert.DoesNotContain("supersecret", privateResult, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("EMPTY", XvpnDiagnosticsFormatter.ClassifyDnsField(doc.RootElement, "Empty", ref denied));
        Assert.Equal("NONE", XvpnDiagnosticsFormatter.ClassifyDnsField(doc.RootElement, "Missing", ref denied));
        Assert.Equal(2, denied);

        var errText = XvpnDiagnosticsFormatter.FormatSafeDiagnosticError(new InvalidOperationException("token=secret-xyz"));
        Assert.Equal("InvalidOperationException", errText);
        Assert.DoesNotContain("secret-xyz", errText, StringComparison.Ordinal);

        // Place a surrogate pair (🇩🇪 = 4 UTF-16 code units, first high surrogate at index 61).
        var longWithFlag = new string('a', 61) + "🇩🇪-Node-Extra";
        var truncated = XvpnDiagnosticsFormatter.TruncateTrayTooltip(longWithFlag, 63);
        Assert.True(truncated.Length <= 63);
        Assert.EndsWith("…", truncated, StringComparison.Ordinal);
        for (var i = 0; i < truncated.Length; i++)
        {
            if (char.IsHighSurrogate(truncated[i]))
            {
                Assert.True(i + 1 < truncated.Length && char.IsLowSurrogate(truncated[i + 1]));
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(truncated[i]));
            }
        }
    }

    [Fact]
    public void SeedConfigOnlyWorkspace_LeavesSourceUntouched()
    {
        var root = Path.Combine(Path.GetTempPath(), "xvpn-seed-" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "src");
        var targetDir = Path.Combine(root, "dst");
        var srcGui = Path.Combine(sourceDir, "guiConfigs");
        Directory.CreateDirectory(srcGui);

        try
        {
            var srcDb = Path.Combine(srcGui, "guiNDB.db");
            using (var conn = new SQLiteConnection(srcDb, storeDateTimeAsTicks: false))
            {
                conn.Execute("CREATE TABLE Sample (Id INTEGER PRIMARY KEY, Value TEXT);");
                conn.Execute("INSERT INTO Sample (Id, Value) VALUES (1, 'ok');");
            }

            var cfgPath = Path.Combine(srcGui, "guiNConfig.json");
            var metaPath = Path.Combine(srcGui, "xvpn-meta.json");
            var customPath = Path.Combine(srcGui, "custom-node.json");
            var testSkipPath = Path.Combine(srcGui, "configTest99.json");

            File.WriteAllText(cfgPath, """{"test":1}""");
            File.WriteAllText(metaPath, """{"favorites":[]}""");
            File.WriteAllText(customPath, """{"outbounds":[]}""");
            File.WriteAllText(testSkipPath, """{"skip":true}""");

            var beforeWrites = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
            {
                [srcDb] = File.GetLastWriteTimeUtc(srcDb),
                [cfgPath] = File.GetLastWriteTimeUtc(cfgPath),
                [metaPath] = File.GetLastWriteTimeUtc(metaPath),
                [customPath] = File.GetLastWriteTimeUtc(customPath),
            };

            XvpnBootstrapService.SeedConfigOnlyWorkspace(targetDir, sourceDir);

            Assert.True(File.Exists(Path.Combine(targetDir, "guiConfigs", "guiNDB.db")));
            Assert.True(File.Exists(Path.Combine(targetDir, "guiConfigs", "guiNConfig.json")));
            Assert.True(File.Exists(Path.Combine(targetDir, "guiConfigs", "xvpn-meta.json")));
            Assert.True(File.Exists(Path.Combine(targetDir, "guiConfigs", "custom-node.json")));
            Assert.False(File.Exists(Path.Combine(targetDir, "guiConfigs", "configTest99.json")));

            foreach (var kv in beforeWrites)
            {
                Assert.Equal(kv.Value, File.GetLastWriteTimeUtc(kv.Key));
            }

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

    [Fact]
    public void VerifyMutex_RejectsConcurrentHolder()
    {
        var name = $@"Local\XVPN_TestVerify_{Guid.NewGuid():N}";
        using var held = new Mutex(true, name, out var createdNew);
        Assert.True(createdNew);
        try
        {
            // A synchronous wait on Task.Run can inline the work on the owning thread.
            bool? acquired = null;
            var contender = new Thread(() =>
            {
                using var second = Mutex.OpenExisting(name);
                acquired = second.WaitOne(0);
                if (acquired == true) second.ReleaseMutex();
            }) { IsBackground = true };
            contender.Start();
            Assert.True(contender.Join(TimeSpan.FromSeconds(5)));
            Assert.False(acquired);
        }
        finally
        {
            held.ReleaseMutex();
        }
    }

    [Fact]
    public async Task ElevationHandoffCoordinator_CoversAliveAckAbortAndTimeoutPaths()
    {
        var id = Guid.NewGuid().ToString("N");
        Assert.True(ElevationHandoffCoordinator.IsValidHandoffId(id));
        Assert.False(ElevationHandoffCoordinator.IsValidHandoffId("not-a-guid"));

        // Alive signaled before exit -> true
        var aliveTicks = 0;
        Assert.True(await ElevationHandoffCoordinator.WaitForChildAliveAsync(
            () => ++aliveTicks >= 2,
            () => false,
            TimeSpan.FromSeconds(1),
            pollMs: 10));

        // Child exits before alive -> false
        Assert.False(await ElevationHandoffCoordinator.WaitForChildAliveAsync(
            () => false,
            () => true,
            TimeSpan.FromSeconds(1),
            pollMs: 10));

        // Acquire succeeds
        var acquireTicks = 0;
        Assert.Equal(ChildTakeoverOutcome.Acquired, await ElevationHandoffCoordinator.TryAcquireWithAbortAsync(
            () => ++acquireTicks >= 2,
            () => false,
            TimeSpan.FromSeconds(1),
            pollMs: 10));

        // Parent aborts
        Assert.Equal(ChildTakeoverOutcome.ParentAborted, await ElevationHandoffCoordinator.TryAcquireWithAbortAsync(
            () => false,
            () => true,
            TimeSpan.FromSeconds(1),
            pollMs: 10));

        // Acquire times out
        Assert.Equal(ChildTakeoverOutcome.TimedOut, await ElevationHandoffCoordinator.TryAcquireWithAbortAsync(
            () => false,
            () => false,
            TimeSpan.FromMilliseconds(40),
            pollMs: 10));

        // Ack succeeds vs child exit / timeout
        Assert.True(await ElevationHandoffCoordinator.WaitForChildAckAsync(
            () => true,
            () => false,
            TimeSpan.FromSeconds(1),
            pollMs: 10));
        Assert.False(await ElevationHandoffCoordinator.WaitForChildAckAsync(
            () => false,
            () => true,
            TimeSpan.FromSeconds(1),
            pollMs: 10));
        Assert.False(await ElevationHandoffCoordinator.WaitForChildAckAsync(
            () => false,
            () => false,
            TimeSpan.FromMilliseconds(40),
            pollMs: 10));
    }
}
