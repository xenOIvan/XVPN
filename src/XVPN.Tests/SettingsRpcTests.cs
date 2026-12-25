using System.Text.Json;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

public class SettingsRpcTests
{
    [Fact]
    public void RefreshPreferenceMigratesAndCanBeDisabled()
    {
        var options = new XvpnDisplayOptions("115", "comfortable", true, true, false,
            true, false, false, true, true, 150, "score", false, "count", -1, -1, RefreshStale: false);
        var json = JsonSerializer.Serialize(options, XvpnJson.CamelCaseCompact);
        var previous = json.Replace(",\"refreshStale\":false", "");
        Assert.True(JsonSerializer.Deserialize<XvpnDisplayOptions>(previous, XvpnJson.CamelCaseCompact)!.RefreshStale);
        var msg = JsonSerializer.Serialize(new { cmd = "setDisplayOptions", options }, XvpnJson.CamelCaseCompact);
        Assert.True(XvpnRpcParser.TryParseCommand(msg, out var command));
        Assert.False(command.Display!.RefreshStale);
    }

    [Fact]
    public void StrictPreferencesRoundTrip()
    {
        var display = new XvpnDisplayOptions("150", "roomy", true, false, true,
            true, false, true, true, true, 100, "ms", false, "last", 1, -1);
        var msg = JsonSerializer.Serialize(new { cmd = "setDisplayOptions", options = display }, XvpnJson.CamelCaseCompact);
        Assert.True(XvpnRpcParser.TryParseCommand(msg, out var command));
        Assert.Equal(display, command.Display);
        Assert.False(XvpnRpcParser.TryParseCommand(msg.Replace("roomy", "tiny"), out _));
        Assert.False(XvpnRpcParser.TryParseCommand(msg.Replace("\"simple\":true", "\"simple\":false,\"simple\":true"), out _));
        var test = new XvpnTestOptions(15, 25, 10, 100, 6);
        msg = JsonSerializer.Serialize(new { cmd = "setTestOptions", options = test }, XvpnJson.CamelCaseCompact);
        Assert.True(XvpnRpcParser.TryParseCommand(msg, out command));
        Assert.Equal(test, command.Tests);
        Assert.False(XvpnRpcParser.TryParseCommand(msg.Replace("\"interval\":15", "\"interval\":7"), out _));
    }

    [Theory]
    [InlineData("""{"cmd":"saveConfig"}""", true)]
    [InlineData("""{"cmd":"loadConfig","path":"unexpected"}""", false)]
    [InlineData("""{"cmd":"setLocalPort","port":10808}""", true)]
    [InlineData("""{"cmd":"setLocalPort","port":65535}""", false)]
    [InlineData("""{"cmd":"setTestOptions","options":{}}""", false)]
    [InlineData("""{"cmd":"refreshSource","id":"a"}""", true)]
    [InlineData("""{"cmd":"removeSource","id":""}""", false)]
    [InlineData("""{"cmd":"renameSource","id":"a","name":"Travel"}""", true)]
    [InlineData("""{"cmd":"renameSource","id":"a","name":"https://example.test"}""", false)]
    [InlineData("""{"cmd":"importLinks","text":"  "}""", false)]
    public void CommandValidation(string message, bool valid)
        => Assert.Equal(valid, XvpnRpcParser.TryParseCommand(message, out _));

    [Fact]
    public void OnlyPasteAcceptsLargeText()
    {
        var text = new string('a', XvpnRpcParser.MaxMessageLength + 1);
        Assert.True(XvpnRpcParser.TryParseCommand(JsonSerializer.Serialize(new { cmd = "importLinks", text }), out _));
        Assert.False(XvpnRpcParser.TryParseCommand(JsonSerializer.Serialize(new { cmd = "refreshSource", id = text }), out _));
        text = new string('a', XvpnRpcParser.MaxPasteLength + 1);
        Assert.False(XvpnRpcParser.TryParseCommand(JsonSerializer.Serialize(new { cmd = "importLinks", text }), out _));
    }
}
