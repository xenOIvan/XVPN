using ServiceLib.Enums;
using ServiceLib.Helper;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Entities;
using SQLite;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

[Collection("StartupPathSerial")]
public sealed class CachedRankingTests(IsolatedDbFixture fixture)
{
    private sealed class LocalCore : IXvpnCoreSessionAdapter
    {
        public string? Started { get; private set; }
        public bool IsSessionHealthy => Started != null;
        public Task<XvpnCoreStartResult> StartAndVerifyCoreAsync(Config config, int localPort, CancellationToken ct)
        {
            Started = config.IndexId;
            return Task.FromResult(new XvpnCoreStartResult(true, "Synthetic", ""));
        }
        public Task StopCoreAsync()
        {
            Started = null;
            return Task.CompletedTask;
        }
    }

    private XvpnController NewController(string active, LocalCore? core = null)
    {
        var controller = new XvpnController(null, core ?? new LocalCore());
        controller.InitializeForTesting(new Config
        {
            IndexId = active,
            Inbound = [new InItem { Protocol = "socks", LocalPort = 10808 }],
            SystemProxyItem = new SystemProxyItem { SysProxyType = ESysProxyType.ForcedClear },
            TunModeItem = new TunModeItem { EnableTun = false }
        }, fixture.TempRoot);
        return controller;
    }

    private static ProfileItem Sample() => new()
    {
        IndexId = Guid.NewGuid().ToString("N"), ConfigType = EConfigType.SOCKS,
        Address = "127.0.0.1", Port = 1080, CoreType = ECoreType.Xray
    };

    private static async Task RemoveAsync(IEnumerable<ProfileItem> profiles)
    {
        foreach (var profile in profiles) await SQLiteHelper.Instance.DeleteAsync(profile);
        await ProfileExManager.Instance.Init();
    }

    [Fact]
    public void OldDatabaseMigratesWithoutInventingTimestampsOrDroppingMeasurements()
    {
        using var db = new SQLiteConnection(":memory:");
        db.Execute("CREATE TABLE ProfileExItem (IndexId TEXT PRIMARY KEY, Delay INTEGER, Speed REAL, Sort INTEGER, Message TEXT, IpInfo TEXT)");
        db.Execute("INSERT INTO ProfileExItem VALUES ('legacy', 42, 13.25, 4, '', '')");
        db.CreateTable<ProfileExItem>();
        var legacy = db.Get<ProfileExItem>("legacy");
        Assert.Equal(42, legacy.Delay);
        Assert.Equal(13.25m, legacy.Speed);
        Assert.Null(legacy.TestedUnixMs);
        Assert.Null(legacy.PreviousResult);
    }

    [Fact]
    public async Task RestartRestoresRankAndConnectUsesItWithoutAnUnattendedConnection()
    {
        var profiles = Enumerable.Range(0, 5).Select(_ => Sample()).ToArray();
        await SQLiteHelper.Instance.InsertAllAsync(profiles);
        var ids = profiles.Select(p => p.IndexId).ToArray();
        var cache = ProfileExManager.Instance;
        try
        {
            cache.RecordMeasurement(ids[0], 38, 1, null, firstOfRun: true);
            cache.RecordMeasurement(ids[1], 48, 28, "xvpn:legacy-tls");
            cache.RecordMeasurement(ids[2], 0, 100, null);
            cache.RecordMeasurement(ids[3], 12, 40, "xvpn:unsupported");
            cache.RecordMeasurement(ids[4], 150, 80, null);
            await cache.SaveTo(throwOnFailure: true);
            await cache.Init();

            var core = new LocalCore();
            var app = NewController(ids[2], core);
            await app.SetTestOptionsAsync(new XvpnTestOptions(MaxDelay: 100));
            await app.RestoreCachedRankingAsync();
            var snapshot = await app.GetSnapshotAsync();
            Assert.Equal(ids[1], snapshot.BestIndexId);
            Assert.Equal(ids[1], snapshot.ActiveIndexId);
            Assert.Equal(28d, snapshot.Servers.Single(s => s.IndexId == ids[1]).SpeedMBps);
            Assert.Equal(0, snapshot.Servers.Single(s => s.IndexId == ids[2]).DelayMs);
            Assert.True(snapshot.LastTestUnixMs > 0);
            Assert.Null(core.Started);
            Assert.False(snapshot.JobActive);
            Assert.Equal(0, snapshot.NextAutoTestUnixMs);
            Assert.True(await app.ConnectAsync());
            Assert.Equal(ids[1], core.Started);
            await app.DisconnectAsync();
            Assert.True(await app.ConnectToServerAsync(ids[0]));
            Assert.Equal(ids[0], (await app.GetSnapshotAsync()).ActiveIndexId);
            await app.DisconnectAsync();
        }
        finally
        {
            File.Delete(Path.Combine(fixture.ConfigsDir, "xvpn-tests.json"));
            await RemoveAsync(profiles);
        }
    }

    [Fact]
    public void ResumeIsPerUserAndConsumedOnceOnlyAfterACleanConnectedQuit()
    {
        var flag = new XvpnResumeState(fixture.TempRoot, "test");
        Assert.False(flag.Consume());
        flag.RecordExit(true, false);
        Assert.False(flag.Consume());
        flag.RecordExit(true, true);
        Assert.False(new XvpnResumeState(fixture.TempRoot, "other").Consume());
        Assert.True(new XvpnResumeState(fixture.TempRoot, "test").Consume());
        Assert.False(flag.Consume());
        flag.RecordExit(true, true);
        flag.RecordExit(false, true);
        Assert.False(flag.Consume());
    }

    [Fact]
    public async Task ConnectedQuitResumesBestAndDisconnectOverridesQuitImmediately()
    {
        var slow = Sample();
        var fast = Sample();
        var profiles = new[] { slow, fast };
        await SQLiteHelper.Instance.InsertAllAsync(profiles);
        var cache = ProfileExManager.Instance;
        var first = NewController(slow.IndexId);
        var core = new LocalCore();
        var second = NewController(slow.IndexId, core);
        try
        {
            cache.RecordMeasurement(slow.IndexId, 120, 1, null, firstOfRun: true);
            cache.RecordMeasurement(fast.IndexId, 30, 20, null);
            await cache.SaveTo(throwOnFailure: true);
            Assert.False(first.CanResumeOnQuit);
            Assert.True(await first.ConnectAsync());
            var flag = new XvpnResumeState(fixture.TempRoot, "restart");
            var connected = first.CanResumeOnQuit;
            await first.DisconnectAsync();
            flag.RecordExit(connected, true);

            await cache.Init();
            await second.RestoreCachedRankingAsync();
            // The developer's live XVPN may own 10808. Exercise both port states explicitly.
            var snapshot = (await second.GetSnapshotAsync()) with { LegacyDetected = false };
            Assert.Null(XvpnResumeState.Target(snapshot, false, false));
            Assert.Null(XvpnResumeState.Target(snapshot, true, true));
            Assert.Null(XvpnResumeState.Target(snapshot with { BestIndexId = null }, true, false));
            Assert.Null(XvpnResumeState.Target(snapshot with { LegacyDetected = true }, true, false));
            Assert.Null(XvpnResumeState.Target(snapshot with { CleanupPending = true }, true, false));
            var target = XvpnResumeState.Target(snapshot, flag.Consume(), false);
            Assert.Equal(fast.IndexId, target);
            Assert.True(await second.ConnectToServerAsync(target!));
            Assert.Equal(fast.IndexId, core.Started);
            Assert.True(second.CanResumeOnQuit);
            second.CancelPendingConnect();
            Assert.False(second.CanResumeOnQuit);
            await second.DisconnectAsync();
            flag.RecordExit(second.CanResumeOnQuit, true);
            Assert.False(flag.Consume());
        }
        finally
        {
            await first.DisconnectAsync();
            await second.DisconnectAsync();
            await RemoveAsync(profiles);
        }
    }

    [Fact]
    public async Task AutoStartsEnabledButOnlySchedulesWhileConnectedAndHonorsSessionOptOut()
    {
        var app = NewController("mock", new LocalCore());
        try
        {
            var initial = await app.GetSnapshotAsync();
            Assert.True(initial.AutoBestEnabled);
            Assert.Equal(0, initial.NextAutoTestUnixMs);
            await app.SetAutoBestAsync(false);
            await app.SetAutoBestAsync(true);
            Assert.Equal(0, app.NextAutoTestUnixMs);
            Assert.True(await app.ConnectAsync());
            var connected = await app.GetSnapshotAsync();
            Assert.True(connected.AutoBestEnabled);
            Assert.False(connected.JobActive);
            Assert.True(connected.NextAutoTestUnixMs > DateTimeOffset.UtcNow.AddMinutes(9).ToUnixTimeMilliseconds());
            await app.DisconnectAsync();
            Assert.Equal(0, app.NextAutoTestUnixMs);
            Assert.True((await app.GetSnapshotAsync()).AutoBestEnabled);
            await app.SetAutoBestAsync(false);
            Assert.True(await app.ConnectAsync());
            Assert.False((await app.GetSnapshotAsync()).AutoBestEnabled);
            Assert.Equal(0, app.NextAutoTestUnixMs);
            await app.SetAutoBestAsync(true);
            Assert.True(app.NextAutoTestUnixMs > 0);
            await app.SetAutoBestAsync(false);
            Assert.Equal(0, app.NextAutoTestUnixMs);
            Assert.True(app.IsConnected);
        }
        finally { await app.DisconnectAsync(); }
    }

    [Fact]
    public async Task DelayedBackgroundRefreshDoesNothingAfterDisconnect()
    {
        var app = NewController("");
        var started = false;
        app.JobProgress += (running, _, _) => started |= running;
        await app.RefreshCachedRankingAsync();
        Assert.False(started);
        Assert.Empty(app.LastReport);
    }

    [Fact]
    public async Task InterruptedBatchKeepsOldNumbersButOnlyCompletedRowsCanWinAfterRestart()
    {
        var old = Sample();
        var fresh = Sample();
        var failed = Sample();
        var profiles = new[] { old, fresh, failed };
        await SQLiteHelper.Instance.InsertAllAsync(profiles);
        var cache = ProfileExManager.Instance;
        try
        {
            cache.RecordMeasurement(old.IndexId, 5, 80, null, firstOfRun: true);
            cache.RecordMeasurement(failed.IndexId, 20, 70, null);
            await cache.SaveTo();
            cache.RecordMeasurement(fresh.IndexId, 45, 0, null, firstOfRun: true);
            cache.RecordMeasurement(failed.IndexId, 0, 0, null);
            await cache.SaveTo();
            await cache.Init();
            var app = NewController(old.IndexId);
            await app.RestoreCachedRankingAsync();
            var restored = await app.GetSnapshotAsync();
            Assert.Equal(fresh.IndexId, restored.BestIndexId);
            Assert.Equal(80d, restored.Servers.Single(s => s.IndexId == old.IndexId).SpeedMBps);
            Assert.DoesNotContain(old.IndexId, restored.TestedIds!);
            Assert.Null(restored.Servers.Single(s => s.IndexId == failed.IndexId).SpeedMBps);

            app.JobProgress += (running, _, _) => { if (running) app.CancelJob(); };
            await app.RunUpdateTestAndScoreAsync();
            var cancelled = await app.GetSnapshotAsync();
            Assert.Equal(fresh.IndexId, cancelled.BestIndexId);
            Assert.Contains("cancelled", cancelled.LastReport);

            cache.RecordMeasurement(fresh.IndexId, 0, 0, "xvpn:unsupported");
            await cache.SaveTo();
            await cache.Init();
            var next = NewController(failed.IndexId);
            await next.RestoreCachedRankingAsync();
            var none = await next.GetSnapshotAsync();
            Assert.Null(none.BestIndexId);
            Assert.Equal(failed.IndexId, none.ActiveIndexId);
        }
        finally { await RemoveAsync(profiles); }
    }

    [Fact]
    public async Task CachedLegacyLatencyCannotPromotePublicPlainVlessOrUnsupportedEngine()
    {
        var plain = Sample();
        plain.ConfigType = EConfigType.VLESS;
        plain.Address = "192.0.2.1";
        var custom = Sample();
        custom.ConfigType = EConfigType.Custom;
        custom.Address = Guid.NewGuid().ToString("N") + ".json";
        var file = Path.Combine(fixture.ConfigsDir, custom.Address);
        File.WriteAllText(file, """{"outbounds":[{"protocol":"vless","settings":{"address":"example.invalid","encryption":"none"}}]}""");
        var otherEngine = Sample();
        otherEngine.CoreType = ECoreType.sing_box;
        var working = Sample();
        var profiles = new[] { plain, custom, otherEngine, working };
        await SQLiteHelper.Instance.InsertAllAsync(profiles);
        var cache = ProfileExManager.Instance;
        try
        {
            foreach (var profile in profiles)
                await SQLiteHelper.Instance.InsertAsync(new ProfileExItem { IndexId = profile.IndexId, Delay = profile == working ? 60 : 1 });
            await cache.Init();
            var app = NewController(plain.IndexId);
            await app.RestoreCachedRankingAsync();
            var snapshot = await app.GetSnapshotAsync();
            Assert.Equal(working.IndexId, snapshot.BestIndexId);
            Assert.Equal("plain-vless", snapshot.Servers.Single(s => s.IndexId == plain.IndexId).TestNote);
            Assert.Equal("plain-vless", snapshot.Servers.Single(s => s.IndexId == custom.IndexId).TestNote);
            Assert.Equal("singbox", snapshot.Servers.Single(s => s.IndexId == otherEngine.IndexId).TestNote);
        }
        finally
        {
            File.Delete(file);
            await RemoveAsync(profiles);
        }
    }

    [Fact]
    public async Task ParallelMeasurementsAndCheckpointsAreDurableWithoutDuplicateRows()
    {
        var profiles = Enumerable.Range(0, 120).Select(_ => Sample()).ToArray();
        await SQLiteHelper.Instance.InsertAllAsync(profiles);
        var cache = ProfileExManager.Instance;
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, profiles.Length), async (i, _) =>
            {
                cache.RecordMeasurement(profiles[i].IndexId, i + 1, 0, null);
                if (i % 12 == 0) await cache.SaveTo(throwOnFailure: true);
                cache.RecordMeasurement(profiles[i].IndexId, i + 1, 2.5m, null);
            });
            await cache.SaveTo(throwOnFailure: true);
            await cache.Init();
            var rows = (await cache.GetProfileExs()).ToDictionary(row => row.IndexId);
            for (var i = 0; i < profiles.Length; i++)
            {
                var row = rows[profiles[i].IndexId];
                Assert.Equal(i + 1, row.Delay);
                Assert.Equal(2.5m, row.Speed);
            }
        }
        finally { await RemoveAsync(profiles); }
    }
}
