using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

public sealed class XvpnRpcParserTests
{
    [Theory]
    [InlineData("https://xvpn.app/", true)]
    [InlineData("https://xvpn.app/index.html", true)]
    [InlineData("https://xvpn.app:443/styles.css?v=1", true)]
    [InlineData("https://XVPN.APP/app.js", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("http://xvpn.app/", false)]
    [InlineData("https://xvpn.app:8443/", false)]
    [InlineData("https://evil.example/", false)]
    [InlineData("https://xvpn.app.evil.example/", false)]
    [InlineData("https://user@xvpn.app/", false)]
    [InlineData("file:///C:/example/index.html", false)]
    [InlineData("about:blank", false)]
    [InlineData("javascript:alert(1)", false)]
    public void IsAllowedAppUri_EnforcesExactHttpsOrigin(string? rawUri, bool expected)
    {
        Assert.Equal(expected, XvpnRpcParser.IsAllowedAppUri(rawUri));
    }

    [Theory]
    [InlineData("Failed to start Xray core.", "error")]
    [InlineData("Connect error: boom", "error")]
    [InlineData("VPN core process exited unexpectedly.", "error")]
    [InlineData("Partial refresh: 5/6 synced, 1 cached", "warn")]
    [InlineData("Sub sync failed (0/7) · Cached 12/250 working (14:00)", "error")]
    [InlineData("Test cancelled.", "warn")]
    [InlineData("Port :10808 is still in use (elevate XVPN as Admin or close legacy v2rayN).", "warn")]
    [InlineData("No server profile selected.", "warn")]
    [InlineData("Connected: Germany 01", "ok")]
    [InlineData("Disconnected.", "ok")]
    [InlineData("", "ok")]
    [InlineData(null, "ok")]
    public void InferToastLevel_ClassifiesMessagesAccurately(string? msg, string expected)
    {
        Assert.Equal(expected, XvpnRpcParser.InferToastLevel(msg));
    }

    [Theory]
    [InlineData("""{"cmd":"quit"}""", "quit")]
    [InlineData("""{"cmd":"undoDelete"}""", "undoDelete")]
    [InlineData("""{"cmd":"ready"}""", "ready")]
    [InlineData("""{"cmd":"connect"}""", "connect")]
    [InlineData("""{"cmd":"disconnect"}""", "disconnect")]
    [InlineData("""{"cmd":"hideToTray"}""", "hideToTray")]
    [InlineData("""{"cmd":"dragWindow"}""", "dragWindow")]
    [InlineData("""{"cmd":"toggleMaximize"}""", "toggleMaximize")]
    [InlineData("""{"cmd":"takeOverLegacy"}""", "takeOverLegacy")]
    [InlineData("""{"cmd":"restartAsAdmin"}""", "restartAsAdmin")]
    [InlineData("""{"cmd":"runUpdateAndScore"}""", "runUpdateAndScore")]
    [InlineData("""{"cmd":"refreshCachedRanking"}""", "refreshCachedRanking")]
    [InlineData("""{"cmd":"cancelJob"}""", "cancelJob")]
    [InlineData("""{"cmd":"clearTraffic"}""", "clearTraffic")]
    public void TryParseCommand_AcceptsAllParameterlessCommands(string json, string expectedCmd)
    {
        Assert.True(XvpnRpcParser.TryParseCommand(json, out var parsed));
        Assert.Equal(expectedCmd, parsed.Cmd);
    }

    [Fact]
    public void TryParseCommand_AcceptsAllParameterizedCommands()
    {
        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"setTunMode","enabled":true}""", out var tun));
        Assert.Equal("setTunMode", tun.Cmd);
        Assert.True(tun.BoolValue);

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"setSysProxy","enabled":false}""", out var proxy));
        Assert.Equal("setSysProxy", proxy.Cmd);
        Assert.False(proxy.BoolValue);

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"setHideNoTls","hide":true}""", out var hide));
        Assert.Equal("setHideNoTls", hide.Cmd);
        Assert.True(hide.BoolValue);

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"selectServer","indexId":"srv-1"}""", out var sel));
        Assert.Equal("selectServer", sel.Cmd);
        Assert.Equal("srv-1", sel.IdValue);
        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"deleteServer","indexId":"srv-1"}""", out var del));
        Assert.Equal("srv-1", del.IdValue);
        Assert.False(XvpnRpcParser.TryParseCommand("""{"cmd":"deleteServer","indexId":""}""", out _));

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"retestServer","indexId":"srv-2"}""", out var ret));
        Assert.Equal("retestServer", ret.Cmd);
        Assert.Equal("srv-2", ret.IdValue);

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"toggleFavorite","indexId":"srv-3"}""", out var fav));
        Assert.Equal("toggleFavorite", fav.Cmd);
        Assert.Equal("srv-3", fav.IdValue);

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"setRoutingProfile","routingId":"route-1"}""", out var route));
        Assert.Equal("setRoutingProfile", route.Cmd);
        Assert.Equal("route-1", route.IdValue);

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"addTrafficOverride","host":"HTTPS://Example.COM:443/path","target":"proxy"}""", out var addOvr));
        Assert.Equal("addTrafficOverride", addOvr.Cmd);
        Assert.Equal("example.com", addOvr.Host);
        Assert.Equal("proxy", addOvr.Target);

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"addTrafficOverride","host":"example.org.","target":"direct"}""", out var addDir));
        Assert.Equal("example.org", addDir.Host);
        Assert.Equal("direct", addDir.Target);

        Assert.True(XvpnRpcParser.TryParseCommand("""{"cmd":"removeTrafficOverride","host":"Example.COM"}""", out var remOvr));
        Assert.Equal("removeTrafficOverride", remOvr.Cmd);
        Assert.Equal("example.com", remOvr.Host);
    }

    [Fact]
    public void TryParseCommand_RejectsInvalidOversizedDuplicateAndWrongTypeInputs()
    {
        var longId = new string('a', XvpnRpcParser.MaxIdLength + 1);
        var longHost = new string('a', XvpnRpcParser.MaxHostLength + 1) + ".com";
        var oversized = "{\"cmd\":\"ready\",\"pad\":\"" + new string('x', XvpnRpcParser.MaxMessageLength) + "\"}";

        string?[] invalid =
        [
            null,
            "",
            "not-json",
            "[]",
            "123",
            oversized,
            """{}""",
            """{"cmd":123}""",
            """{"cmd":"unknown"}""",
            """{"cmd":"ready","extra":true}""",
            """{"cmd":"ready","cmd":"connect"}""",
            """{"cmd":"setTunMode","enabled":"true"}""",
            """{"cmd":"setSysProxy"}""",
            """{"cmd":"setHideNoTls","hide":1}""",
            """{"cmd":"selectServer","indexId":""}""",
            """{"cmd":"selectServer","indexId":42}""",
            $$"""{"cmd":"selectServer","indexId":"{{longId}}"}""",
            """{"cmd":"selectServer","indexId":"bad\nid"}""",
            """{"cmd":"setRoutingProfile","routingId":"   "}""",
            """{"cmd":"addTrafficOverride","host":"","target":"proxy"}""",
            $$"""{"cmd":"addTrafficOverride","host":"{{longHost}}","target":"proxy"}""",
            """{"cmd":"addTrafficOverride","host":"bad host.com","target":"proxy"}""",
            """{"cmd":"addTrafficOverride","host":"example.com","target":"block"}""",
            """{"cmd":"addTrafficOverride","host":"example.com","target":"drop"}""",
            """{"cmd":"addTrafficOverride","host":"example.com","target":true}""",
            """{"cmd":"removeTrafficOverride","host":"https:///"}""",
            """{"cmd":"removeTrafficOverride","host":"example.com","extra":1}""",
            "{\"cmd\":\"selectServer\",\"indexId\":\"bad\\uD800value\"}",
            "{\"cmd\":\"selectServer\",\"indexId\":\"bad\\uDFFFvalue\"}",
            "{\"\\uD800\":\"ready\",\"cmd\":\"ready\"}",
            "{\"cmd\":\"\\uD800\"}",
        ];

        foreach (var payload in invalid)
        {
            Assert.False(XvpnRpcParser.TryParseCommand(payload, out _));
        }
    }
}
