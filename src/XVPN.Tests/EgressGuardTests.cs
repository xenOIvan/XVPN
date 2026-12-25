using System.Net;
using System.Net.Http;
using System.Text;
using ServiceLib.Helper;
using ServiceLib.Security;
using Xunit;

namespace XVPN.Tests;

[CollectionDefinition("EgressGuardSerial", DisableParallelization = true)]
public sealed class EgressGuardSerialCollection;

[Collection("EgressGuardSerial")]
public sealed class EgressGuardTests : IDisposable
{
    public EgressGuardTests()
    {
        EgressGuard.ResetForTests();
    }

    public void Dispose()
    {
        EgressGuard.ResetForTests();
    }

    [Theory]
    [InlineData("https://dns.alidns.com/dns-query")]
    [InlineData("https://223.5.5.5/dns-query")]
    [InlineData("https://dns.pub/dns-query")]
    [InlineData("https://doh.pub/dns-query")]
    [InlineData("https://example.dnspod.cn/sub")]
    [InlineData("https://evil.cn/sub")]
    [InlineData("https://[::ffff:223.5.5.5]/dns-query")]
    [InlineData("https://api.github.com/repos/2dust/v2rayN")]
    [InlineData("https://unlisted.example.org/sub")]
    public void IsAllowed_BlocksDeniedAndUnlistedHosts(string url)
    {
        Assert.False(EgressGuard.IsAllowed(url, out _));
        Assert.Throws<InvalidOperationException>(() => EgressGuard.AssertAllowed(url));
    }

    [Fact]
    public async Task Downloader_CreatesTransportWithAutomaticRedirectsDisabled()
    {
        await ServiceLib.Manager.CertPemManager.Instance.Init(new ServiceLib.Models.Configs.Config { GuiItem = new() });
        using var handler = DownloaderHelper.GetSocketsHttpHandler(new Downloader.RequestConfiguration { ConnectTimeout = 5000 });
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public void IsAllowed_PermitsAllowlistedSubscriptionAndProbes()
    {
        EgressGuard.SetAllowedSubscriptionUrls(["https://sub.example.net/feed?token=secret"]);
        Assert.True(EgressGuard.IsAllowed("https://sub.example.net/feed", out _));
        Assert.True(EgressGuard.IsAllowed("https://www.google.com/generate_204", out _));
        Assert.True(EgressGuard.IsAllowed("http://127.0.0.1:10808/", out _));
        Assert.Equal("https://sub.example.net", EgressGuard.RedactUrl("https://sub.example.net/feed?token=secret"));
    }

    [Fact]
    public async Task RedirectToDeniedTarget_ThrowsAndDisposesResponse()
    {
        EgressGuard.SetAllowedSubscriptionUrls(["https://origin.example.net/start"]);
        var stubResponse = new TrackingResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://dns.alidns.com/leak") },
        };

        using var handler = EgressGuard.CreateGuardedHttpHandler(
            new SocketsHttpHandler(),
            maxRedirects: 5,
            _ => new StubHandler((_, _) => Task.FromResult<HttpResponseMessage>(stubResponse)));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetAsync("https://origin.example.net/start"));

        Assert.True(stubResponse.Disposed);
        Assert.True(EgressGuard.BlockedCount >= 1);
    }

    [Fact]
    public async Task RedirectHttpsToHttpDowngrade_ThrowsAndDisposesResponse()
    {
        EgressGuard.SetAllowedSubscriptionUrls([
            "https://origin.example.net/start",
            "http://origin.example.net/plain",
        ]);
        var stubResponse = new TrackingResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("http://origin.example.net/plain") },
        };

        using var handler = EgressGuard.CreateGuardedHttpHandler(
            new SocketsHttpHandler(),
            maxRedirects: 5,
            _ => new StubHandler((_, _) => Task.FromResult<HttpResponseMessage>(stubResponse)));
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetAsync("https://origin.example.net/start"));

        Assert.Contains("downgrade", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(stubResponse.Disposed);
    }

    [Fact]
    public async Task CrossOriginRedirect_StripsSensitiveHeadersAndCustomRequestHeaders()
    {
        EgressGuard.SetAllowedSubscriptionUrls([
            "https://origin.example.net/a",
            "https://cdn.example.org/b",
        ]);

        HttpRequestMessage? secondHop = null;
        var customHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Bearer injected-token",
            ["Cookie"] = "session=injected",
            ["X-API-Key"] = "top-secret-key",
            ["Accept-Language"] = "en-US",
        };

        using var handler = EgressGuard.CreateGuardedHttpHandler(
            new SocketsHttpHandler(),
            maxRedirects: 5,
            _ => HttpRequestHeadersHelper.CreateHandler(new StubHandler((req, _) =>
            {
                if (req.RequestUri!.Host == "origin.example.net")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
                    {
                        Headers = { Location = new Uri("https://cdn.example.org/b") },
                    });
                }

                secondHop = req;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("ok"),
                });
            }), customHeaders));

        using var client = new HttpClient(handler);
        using var initial = new HttpRequestMessage(HttpMethod.Get, "https://origin.example.net/a");
        initial.Headers.Add("Authorization", "Bearer initial");
        initial.Headers.Add("Cookie", "sid=123");
        initial.Headers.Add("X-API-Key", "abc");
        initial.Headers.Add("User-Agent", "XVPN-Test/1.0");

        using var resp = await client.SendAsync(initial);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.NotNull(secondHop);
        Assert.False(secondHop!.Headers.Contains("Authorization"));
        Assert.False(secondHop.Headers.Contains("Cookie"));
        Assert.False(secondHop.Headers.Contains("X-API-Key"));
        Assert.True(secondHop.Headers.Contains("User-Agent"));
        Assert.True(secondHop.Headers.Contains("Accept-Language"));
        Assert.Null(secondHop.Content);
    }

    [Fact]
    public async Task Redirect303_PreservesHeadAndConvertsPostToGet()
    {
        EgressGuard.SetAllowedSubscriptionUrls(["https://origin.example.net/"]);

        HttpMethod? seenAfterHead = null;
        HttpMethod? seenAfterPost = null;
        var call = 0;

        using var handler = EgressGuard.CreateGuardedHttpHandler(
            new SocketsHttpHandler(),
            maxRedirects: 5,
            _ => new StubHandler((req, _) =>
            {
                call++;
                if (req.RequestUri!.AbsolutePath == "/head")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.SeeOther)
                    {
                        Headers = { Location = new Uri("https://origin.example.net/head-done") },
                    });
                }
                if (req.RequestUri.AbsolutePath == "/head-done")
                {
                    seenAfterHead = req.Method;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }
                if (req.RequestUri.AbsolutePath == "/post")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.SeeOther)
                    {
                        Headers = { Location = new Uri("https://origin.example.net/post-done") },
                    });
                }
                seenAfterPost = req.Method;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }));

        using var client = new HttpClient(handler);
        using var r1 = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "https://origin.example.net/head"));
        using var r2 = await client.PostAsync("https://origin.example.net/post", new StringContent("payload"));

        Assert.Equal(HttpMethod.Head, seenAfterHead);
        Assert.Equal(HttpMethod.Get, seenAfterPost);
        Assert.True(call >= 4);
    }

    [Fact]
    public async Task Repeated307And308Redirects_PreserveBodyWithoutDisposedContent()
    {
        EgressGuard.SetAllowedSubscriptionUrls(["https://origin.example.net/"]);

        string? hop2Body = null;
        string? hop3Body = null;

        using var handler = EgressGuard.CreateGuardedHttpHandler(
            new SocketsHttpHandler(),
            maxRedirects: 5,
            _ => new StubHandler(async (req, ct) =>
            {
                var body = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : null;
                return req.RequestUri!.AbsolutePath switch
                {
                    "/1" => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                    {
                        Headers = { Location = new Uri("https://origin.example.net/2") },
                    },
                    "/2" => CaptureAndRedirect(body, v => hop2Body = v, HttpStatusCode.PermanentRedirect, "https://origin.example.net/3"),
                    "/3" => CaptureAndOk(body, v => hop3Body = v),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                };
            }));

        using var client = new HttpClient(handler);
        using var resp = await client.PostAsync(
            "https://origin.example.net/1",
            new StringContent("{\"hello\":\"xvpn\"}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("{\"hello\":\"xvpn\"}", hop2Body);
        Assert.Equal("{\"hello\":\"xvpn\"}", hop3Body);

        static HttpResponseMessage CaptureAndRedirect(string? body, Action<string?> setter, HttpStatusCode code, string location)
        {
            setter(body);
            return new HttpResponseMessage(code) { Headers = { Location = new Uri(location) } };
        }

        static HttpResponseMessage CaptureAndOk(string? body, Action<string?> setter)
        {
            setter(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task RedirectTransportException_DisposesIntermediateRequestAndClonedContent()
    {
        EgressGuard.SetAllowedSubscriptionUrls(["https://origin.example.net/"]);

        HttpRequestMessage? hop2Request = null;
        HttpContent? hop2Content = null;

        using var handler = EgressGuard.CreateGuardedHttpHandler(
            new SocketsHttpHandler(),
            maxRedirects: 5,
            _ => new StubHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/hop1")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                    {
                        Headers = { Location = new Uri("https://origin.example.net/hop2") },
                    });
                }

                hop2Request = req;
                hop2Content = req.Content;
                throw new HttpRequestException("Simulated transport failure on hop 2");
            }));

        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PostAsync("https://origin.example.net/hop1", new StringContent("body-data")));

        Assert.NotNull(hop2Request);
        Assert.NotNull(hop2Content);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => hop2Content!.ReadAsStringAsync());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class TrackingResponseMessage(HttpStatusCode statusCode) : HttpResponseMessage(statusCode)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
