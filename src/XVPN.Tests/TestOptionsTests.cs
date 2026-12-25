using System.Net;
using System.Net.Sockets;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Entities;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

[Collection("StartupPathSerial")]
public sealed class TestOptionsTests(IsolatedDbFixture fixture)
{
    [Fact]
    public void OnlySupportedChoicesCanBeSaved()
    {
        Assert.True(new XvpnTestOptions().IsValid);
        Assert.Equal(20, new XvpnTestOptions().MinGain);
        Assert.True(new XvpnTestOptions(MinGain: 50).IsValid);
        Assert.True(new XvpnTestOptions(60, 100, 20, 500, 48).IsValid);
        Assert.False(new XvpnTestOptions(Interval: 0).IsValid);
        Assert.False(new XvpnTestOptions(SpeedWeight: 45).IsValid);
        Assert.False(new XvpnTestOptions(MinGain: -1).IsValid);
        Assert.False(new XvpnTestOptions(MaxDelay: 1000).IsValid);
        Assert.False(new XvpnTestOptions(TestBatch: 500).IsValid);
    }

    [Fact]
    public async Task SettingsRoundTripAndInvalidFileFallsBackToDefaults()
    {
        var controller = new XvpnController();
        controller.InitializeForTesting(new Config(), fixture.TempRoot);
        var options = new XvpnTestOptions(30, 75, 5, 200, 24);
        await controller.SetTestOptionsAsync(options);
        Assert.Equal(options, controller.TestOptions);
        Assert.Equal(TimeSpan.FromMinutes(30), controller.AutoTestInterval);
        Assert.Equal(options, await XvpnController.LoadTestOptionsAsync(fixture.TempRoot));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            controller.SetTestOptionsAsync(options with { Interval = 0 }));
        Assert.Equal(options, controller.TestOptions);
        var path = Path.Combine(fixture.ConfigsDir, "xvpn-tests.json");
        await File.WriteAllTextAsync(path, """{"interval":-1}""");
        Assert.Equal(new XvpnTestOptions(), await XvpnController.LoadTestOptionsAsync(fixture.TempRoot));
        await File.WriteAllTextAsync(path, "{");
        Assert.Equal(new XvpnTestOptions(), await XvpnController.LoadTestOptionsAsync(fixture.TempRoot));
        File.Delete(path);
    }

    [Fact]
    public void WeightsThresholdsAndDelayLimitApplyToCurrentResultsOnly()
    {
        ProfileExItem[] results = [
            new() { IndexId = "active", Delay = 90, Speed = 24 },
            new() { IndexId = "quick", Delay = 70, Speed = 6 },
            new() { IndexId = "fast", Delay = 280, Speed = 30 },
            new() { IndexId = "stale", Delay = 1, Speed = 120 }
        ];
        var measured = new Dictionary<string, int> { ["active"] = 90, ["quick"] = 70, ["fast"] = 280 };
        string? Pick(XvpnTestOptions options) =>
            XvpnController.BestMeasuredServer(results, measured, "active", options);

        Assert.Equal("fast", Pick(new(SpeedWeight: 100, MinGain: 0)));
        Assert.Equal("active", Pick(new(SpeedWeight: 100)));
        Assert.Equal("active", Pick(new(SpeedWeight: 100, MaxDelay: 200)));
        Assert.Equal("quick", Pick(new(SpeedWeight: 0, MinGain: 5)));
        Assert.Equal("active", Pick(new(SpeedWeight: 0, MinGain: 10)));
        measured["active"] = 0;
        Assert.Equal("quick", Pick(new(SpeedWeight: 100, MinGain: 20, MaxDelay: 100)));
        measured["quick"] = 0;
        Assert.Null(Pick(new(MaxDelay: 100)));
    }

    [Fact]
    public async Task DisconnectedPortChangeRejectsOccupiedPortAndInvalidRanges()
    {
        var controller = new XvpnController();
        var inbound = new InItem { Protocol = "socks", LocalPort = 10808 };
        var config = new Config { Inbound = [inbound] };
        controller.InitializeForTesting(config, fixture.TempRoot);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => controller.SetLocalPortAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => controller.SetLocalPortAsync(XvpnController.MaxLocalPort + 1));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var occupied = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (occupied > XvpnController.MaxLocalPort) return;
        await controller.SetLocalPortAsync(occupied);
        Assert.Equal(10808, inbound.LocalPort);
        listener.Stop();
        await controller.SetLocalPortAsync(occupied);
        Assert.Equal(occupied, inbound.LocalPort);
    }

    [Fact]
    public void TrafficCountersKeepFirstSampleAfterRestartAndHandleIndividualResets()
    {
        var counters = new ServiceLib.Services.Statistics.TrafficCounters();
        counters.Next(1, new() { ProxyUp = 100, ProxyDown = 30, DirectUp = 10, DirectDown = 70 });
        var next = counters.Next(1, new() { ProxyUp = 2, ProxyDown = 32, DirectUp = 15, DirectDown = 1 });
        Assert.Equal((2L, 2L, 5L, 1L), (next.ProxyUp, next.ProxyDown, next.DirectUp, next.DirectDown));
        var restarted = counters.Next(2, new() { ProxyUp = 80, ProxyDown = 60, DirectUp = 70, DirectDown = 90 });
        Assert.Equal((80L, 60L, 70L, 90L), (restarted.ProxyUp, restarted.ProxyDown, restarted.DirectUp, restarted.DirectDown));
        Assert.Equal(1, counters.Next(2, new() { ProxyUp = 81 }).ProxyUp);
    }

    [Fact]
    public void HistoryKeepsUpToThreeHundredRequestsAndDiagnosticsIndependently()
    {
        var parser = new XrayTrafficParser();
        for (var n = 0; n < 310; n++)
        {
            parser.AddLine($"accepted tcp:host{n}.example:443 [socks -> proxy]", 0);
            parser.AddLine($"[Info] sample {n}", 0);
        }
        var snapshot = parser.GetSnapshot();
        Assert.Equal(600, snapshot.Count);
        Assert.Equal(300, snapshot.Count(item => item.Category == "Diagnostic"));
        Assert.DoesNotContain(snapshot, item => item.Host == "host0.example");
        Assert.Contains(snapshot, item => item.Host == "host309.example");
    }
}
