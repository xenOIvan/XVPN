using ServiceLib.Models.Entities;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

public sealed class AutoBestTests
{
    [Theory]
    [InlineData("setAutoBest")]
    [InlineData("setActivityPanel")]
    public void SwitchesAcceptOnlyBooleanCommands(string command)
    {
        var json = $$"""{"cmd":"{{command}}","enabled":true}""";
        Assert.True(XvpnRpcParser.TryParseCommand(json, out var parsed));
        Assert.True(parsed.BoolValue);
        Assert.False(XvpnRpcParser.TryParseCommand(json.Replace("true","1"), out _));
        Assert.False(XvpnRpcParser.TryParseCommand(json.Replace("true","true,\"extra\":0"), out _));
    }

    [Fact]
    public void RankOnlyThisRunAndPreferActiveOnTies()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), new XvpnController().AutoTestInterval);
        ProfileExItem[] profiles = [
            new() { IndexId = "old", Delay = 1, Speed = 200 },
            new() { IndexId = "failed", Delay = 2, Speed = 100 },
            new() { IndexId = "skipped", Delay = 3, Speed = 100, Message = "xvpn:unsupported" },
            new() { IndexId = "slow", Delay = 15, Speed = 1 },
            new() { IndexId = "fast", Delay = 75, Speed = 28 },
            new() { IndexId = "active", Delay = 75, Speed = 28 }
        ];
        var measured = new Dictionary<string,int> { ["failed"]=0, ["skipped"]=3, ["slow"]=15, ["fast"]=75 };
        Assert.Equal("fast", XvpnController.BestMeasuredServer(profiles, measured, "slow"));
        measured["active"] = 75;
        Assert.Equal("active", XvpnController.BestMeasuredServer(profiles, measured, "active"));
        profiles[^1].Delay = 76;
        measured["active"] = 76;
        Assert.Equal(ScoreCalculator.Compute(75, 28), ScoreCalculator.Compute(76, 28));
        Assert.Equal("active", XvpnController.BestMeasuredServer(profiles, measured, "active"));
        Assert.Null(XvpnController.BestMeasuredServer(profiles, new Dictionary<string,int>(), null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(350)]
    [InlineData(800)]
    public void SustainedPoorHealthAndMeaningfulImprovementAreBothRequired(int delay)
    {
        var policy = new AutoSwitchPolicy();
        var rows = new Dictionary<string, ProfileExItem>
        {
            ["live"] = new() { IndexId = "live", Delay = delay == 0 ? -1 : delay },
            ["alt"] = new() { IndexId = "alt", Delay = 150, Speed = 10 },
            ["cached"] = new() { IndexId = "cached", Delay = 1, Speed = 30 }
        };
        var measured = new Dictionary<string, int> { ["live"] = delay, ["alt"] = 150 };
        string? Pick(long time, int gain = 20, int maxDelay = 0) =>
            policy.Choose(rows, measured, "live", new(MinGain: gain, MaxDelay: maxDelay), time);
        Assert.Null(Pick(0));
        Assert.Null(Pick(29_999));
        Assert.Null(Pick(30_000, gain: 50));
        Assert.Null(Pick(31_000, maxDelay: 100));
        Assert.Equal("alt", Pick(32_000));
        Assert.Null(Pick(33_000)); // a switch consumes the previous evidence
        rows["alt"].Delay = measured["alt"] = 201;
        rows["alt"].Speed = 30;
        Assert.Null(Pick(65_000));
        rows["alt"].Delay = measured["alt"] = 200;
        rows["alt"].Speed = 1;
        Assert.Null(Pick(66_000, gain: 0)); // even old preferences must respect the 20-point floor
    }

    [Fact]
    public void HealthyMissingOrSkippedActiveMeasurementsResetThePoorStreak()
    {
        var policy = new AutoSwitchPolicy();
        var live = new ProfileExItem { IndexId = "live", Delay = 450 };
        var alt = new ProfileExItem { IndexId = "alt", Delay = 25, Speed = 30 };
        var rows = new Dictionary<string, ProfileExItem> { ["live"] = live, ["alt"] = alt };
        var measured = new Dictionary<string, int> { ["live"] = 450, ["alt"] = 25 };
        string? Pick(long time) => policy.Choose(rows, measured, "live", new(), time);
        Assert.Null(Pick(0));
        live.Delay = measured["live"] = 349;
        Assert.Null(Pick(40_000));
        live.Delay = measured["live"] = 450;
        Assert.Null(Pick(80_000));
        measured.Remove("live");
        Assert.Null(Pick(120_000));
        measured["live"] = 450;
        Assert.Null(Pick(160_000));
        live.Message = "xvpn:unsupported";
        Assert.Null(Pick(200_000));
        live.Message = null;
        Assert.Null(Pick(240_000));
        alt.PreviousResult = true;
        Assert.Null(Pick(280_000));
        alt.PreviousResult = false;
        Assert.Equal("alt", Pick(320_000));
    }

    [Fact]
    public void HealthySessionStaysPutEvenWhenAlternativesAreMuchFaster()
    {
        var policy = new AutoSwitchPolicy();
        Assert.False(policy.Observe("a", 450, 0));
        Assert.False(policy.Observe("b", 450, 31_000));
        Assert.False(policy.Observe("b", 130, 62_000));
        Assert.False(policy.Observe("b", 110, 93_000));
        Assert.False(policy.Observe("b", 450, 124_000));
        Assert.True(policy.Observe("b", 450, 155_000));
        policy.Reset();
        Assert.False(policy.Observe("b", 450, 186_000));
    }

    [Fact]
    public void RejectedHandshakeIsNotABlockedDestination()
    {
        var parser = new XrayTrafficParser();
        Assert.Equal("Diagnostic", parser.AddLine("rejected proxy/socks: failed to read request", 0)?.Category);
        Assert.Equal("Block", parser.AddLine("rejected tcp:blocked.example:443 [tun -> block]", 0)?.Category);
    }
}
