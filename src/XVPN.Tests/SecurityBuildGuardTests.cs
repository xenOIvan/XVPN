using System.Text.RegularExpressions;
using ServiceLib;
using ServiceLib.Common;
using Xunit;

namespace XVPN.Tests;

public sealed class SecurityBuildGuardTests
{
    private static readonly string[] ForbiddenDnsSubstrings =
    [
        "alidns",
        "223.5.5.5",
        "223.6.6.6",
        "119.29.29.29",
        "1.12.12.12",
        "120.53.53.53",
        "114.114.114",
        "114.114.115",
        "180.76.76.76",
        "doh.pub",
        "dot.pub",
        "dns.pub",
        "dnspod",
        "rubyfish.cn",
        "360.cn",
    ];

    [Fact]
    public void GlobalDnsDefaultsAndSubConvertUrls_AreScrubbed()
    {
        foreach (var entry in Global.DomainDirectDNSAddress
                     .Concat(Global.DomainPureIPDNSAddress)
                     .Concat(Global.DomainRemoteDNSAddress))
        {
            foreach (var bad in ForbiddenDnsSubstrings)
            {
                Assert.DoesNotContain(bad, entry, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.All(Global.SubConvertUrls, url => Assert.True(string.IsNullOrEmpty(url)));
    }

    [Fact]
    public void EmbeddedDnsSamples_ContainNoChinaDnsMarkers()
    {
        string[] sampleNames =
        [
            Global.DNSV2rayNormalFileName,
            Global.DNSSingboxNormalFileName,
            Global.TunSingboxDNSFileName,
        ];

        foreach (var name in sampleNames)
        {
            var text = EmbedUtils.GetEmbedText(name);
            Assert.False(string.IsNullOrWhiteSpace(text), $"Embedded sample '{name}' was empty.");
            foreach (var bad in ForbiddenDnsSubstrings)
            {
                Assert.DoesNotContain(bad, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void UpgradeAppExists_AlwaysDisabled()
    {
        Assert.False(Utils.UpgradeAppExists(out var fileName));
        Assert.True(string.IsNullOrEmpty(fileName));
    }

    [Fact]
    public void IndexHtml_EnforcesStrictNoConnectCsp()
    {
        var repoRoot = FindRepoRoot();
        var indexPath = Path.Combine(repoRoot, "src", "XVPN.App", "wwwroot", "index.html");
        var html = File.ReadAllText(indexPath);

        Assert.Contains("Content-Security-Policy", html, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(new Regex(@"connect-src\s+'none'", RegexOptions.IgnoreCase), html);
        Assert.Matches(new Regex(@"default-src\s+'self'", RegexOptions.IgnoreCase), html);
    }

    internal static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "XVPN.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate XVPN.sln from test base directory.");
    }
}
