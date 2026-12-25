using System.Net;
using System.Net.Http;

namespace ServiceLib.Security;

/// <summary>
/// Thread-safe outbound HTTP egress allowlist firewall for XVPN.
/// Validates initial URLs and every redirect hop.
/// </summary>
public static class EgressGuard
{
    public static readonly HttpRequestOptionsKey<bool> CrossHostRedirectKey = new("XVPN.CrossHostRedirect");

    private static readonly HashSet<string> _safeCrossOriginHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "User-Agent",
        "Accept",
        "Accept-Encoding",
        "Accept-Language",
        "Cache-Control",
        "Pragma",
    };

    private static readonly HashSet<string> _safeCrossOriginContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type",
        "Content-Length",
        "Content-Encoding",
        "Content-Language",
    };

    public static bool IsSafeCrossOriginHeader(string? name)
    {
        return !string.IsNullOrEmpty(name) && _safeCrossOriginHeaders.Contains(name);
    }

    public static bool IsSafeCrossOriginContentHeader(string? name)
    {
        return !string.IsNullOrEmpty(name) && _safeCrossOriginContentHeaders.Contains(name);
    }

    private static readonly Lock _lock = new();
    private static long _blockedCount;

    private static readonly string[] _defaultAllowedProbeHosts =
    [
        "www.google.com",
        "www.gstatic.com",
        "cp.cloudflare.com",
        "cachefly.cachefly.net",
        "speed.cloudflare.com",
    ];

    private static readonly string[] _hardDeniedExactOrSuffix =
    [
        "alidns.com",
        "223.5.5.5",
        "223.6.6.6",
        "119.29.29.29",
        "1.12.12.12",
        "120.53.53.53",
        "114.114.114.114",
        "114.114.115.115",
        "180.76.76.76",
        "dnspod.cn",
        "dns.pub",
        "cn",
        "dot.pub",
        "doh.pub",
        "9.234456.xyz",
        "sub.xeton.dev",
        "api.dler.io",
        "api.github.com",
    ];

    private static readonly HashSet<string> _dynamicAllowedHosts = new(StringComparer.OrdinalIgnoreCase);

    public static long BlockedCount => Interlocked.Read(ref _blockedCount);

    public static void SetAllowedSubscriptionUrls(IEnumerable<string> urls)
    {
        ArgumentNullException.ThrowIfNull(urls);

        lock (_lock)
        {
            _dynamicAllowedHosts.Clear();
            foreach (var raw in urls)
            {
                AddAllowedHostCore(raw);
            }
        }
    }

    public static void AddAllowedHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return;
        }

        lock (_lock)
        {
            AddAllowedHostCore(host);
        }
    }

    public static void ResetForTests()
    {
        lock (_lock)
        {
            _dynamicAllowedHosts.Clear();
        }
        Interlocked.Exchange(ref _blockedCount, 0);
    }

    public static void AssertAllowed(string? url)
    {
        if (IsAllowed(url, out var reason, out var host))
        {
            return;
        }

        Interlocked.Increment(ref _blockedCount);
        var target = string.IsNullOrEmpty(host) ? reason : host;
        throw new InvalidOperationException($"Blocked by XVPN EgressGuard: {target}");
    }

    public static bool IsAllowed(string? url, out string reason)
    {
        return IsAllowed(url, out reason, out _);
    }

    public static string RedactUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            return $"{uri.Scheme}://{uri.Host}";
        }

        return "[invalid-url]";
    }

    public static HttpMessageHandler CreateGuardedHttpHandler(
        SocketsHttpHandler innerHandler,
        int maxRedirects = 5,
        Func<HttpMessageHandler, HttpMessageHandler>? wrapInner = null)
    {
        ArgumentNullException.ThrowIfNull(innerHandler);
        innerHandler.AllowAutoRedirect = false;
        innerHandler.UseCookies = false;
        HttpMessageHandler pipeline = wrapInner != null ? wrapInner(innerHandler) : innerHandler;
        return new EgressGuardHttpHandler(pipeline, maxRedirects);
    }

    private static bool IsAllowed(string? url, out string reason, out string host)
    {
        host = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            reason = "empty url";
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            reason = "invalid uri";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"disallowed scheme: {uri.Scheme}";
            return false;
        }

        host = NormalizeHost(uri.Host);
        if (string.IsNullOrEmpty(host))
        {
            reason = "empty host";
            return false;
        }

        if (IsHardDenied(host))
        {
            reason = $"denylisted host: {host}";
            return false;
        }

        if (IsLoopbackHost(host))
        {
            reason = "loopback";
            return true;
        }

        if (_defaultAllowedProbeHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            reason = "probe allowlist";
            return true;
        }

        lock (_lock)
        {
            if (_dynamicAllowedHosts.Contains(host))
            {
                reason = "subscription allowlist";
                return true;
            }
        }

        reason = $"host not in allowlist: {host}";
        return false;
    }

    private static void AddAllowedHostCore(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        var trimmed = input.Trim();
        string candidate;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            candidate = NormalizeHost(uri.Host);
        }
        else
        {
            candidate = NormalizeHost(trimmed);
        }

        if (string.IsNullOrEmpty(candidate) || IsHardDenied(candidate))
        {
            return;
        }

        _dynamicAllowedHosts.Add(candidate);
    }

    private static string NormalizeHost(string rawHost)
    {
        var host = rawHost.Trim().Trim('[', ']').TrimEnd('.');
        return host.ToLowerInvariant();
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }
            return IPAddress.IsLoopback(ip);
        }

        return false;
    }

    private static bool IsHardDenied(string host)
    {
        if (IPAddress.TryParse(host, out var ip) && ip.IsIPv4MappedToIPv6)
        {
            host = ip.MapToIPv4().ToString();
        }

        foreach (var denied in _hardDeniedExactOrSuffix)
        {
            if (string.Equals(host, denied, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + denied, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class EgressGuardHttpHandler(HttpMessageHandler innerHandler, int maxRedirects)
        : DelegatingHandler(innerHandler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AssertAllowed(request.RequestUri?.AbsoluteUri);

            byte[]? bufferedBody = null;
            List<KeyValuePair<string, string[]>>? bufferedContentHeaders = null;
            if (request.Content != null && request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            {
                bufferedBody = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                bufferedContentHeaders = [];
                foreach (var header in request.Content.Headers)
                {
                    bufferedContentHeaders.Add(new KeyValuePair<string, string[]>(header.Key, [.. header.Value]));
                }
            }

            var currentRequest = request;
            var crossHost = false;
            var redirects = 0;

            while (true)
            {
                HttpResponseMessage response;
                try
                {
                    response = await base.SendAsync(currentRequest, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    if (!ReferenceEquals(currentRequest, request))
                    {
                        currentRequest.Dispose();
                    }
                    throw;
                }
                if (!IsRedirectStatus(response.StatusCode) || response.Headers.Location == null || maxRedirects <= 0 || redirects >= maxRedirects)
                {
                    if (!ReferenceEquals(currentRequest, request))
                    {
                        currentRequest.Dispose();
                    }
                    return response;
                }

                HttpRequestMessage? nextRequest = null;
                try
                {
                    var currentUri = currentRequest.RequestUri!;
                    var nextUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentUri, response.Headers.Location);

                    if (string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref _blockedCount);
                        throw new InvalidOperationException("Blocked by XVPN EgressGuard: HTTPS-to-HTTP redirect downgrade");
                    }

                    AssertAllowed(nextUri.AbsoluteUri);

                    var hostChanged = !string.Equals(currentUri.Host, nextUri.Host, StringComparison.OrdinalIgnoreCase)
                        || currentUri.Port != nextUri.Port
                        || !string.Equals(currentUri.Scheme, nextUri.Scheme, StringComparison.OrdinalIgnoreCase);
                    crossHost = crossHost || hostChanged;

                    var nextMethod = response.StatusCode == HttpStatusCode.SeeOther
                        ? (currentRequest.Method == HttpMethod.Head ? HttpMethod.Head : HttpMethod.Get)
                        : ((response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found)
                            && currentRequest.Method == HttpMethod.Post)
                            ? HttpMethod.Get
                            : currentRequest.Method;

                    nextRequest = new HttpRequestMessage(nextMethod, nextUri)
                    {
                        Version = currentRequest.Version,
                        VersionPolicy = currentRequest.VersionPolicy,
                    };

                    foreach (var header in currentRequest.Headers)
                    {
                        if (crossHost && !IsSafeCrossOriginHeader(header.Key))
                        {
                            continue;
                        }
                        nextRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }

                    if (crossHost)
                    {
                        nextRequest.Options.Set(CrossHostRedirectKey, true);
                    }

                    if (nextMethod != HttpMethod.Get && nextMethod != HttpMethod.Head && bufferedBody != null)
                    {
                        var clonedContent = new ByteArrayContent(bufferedBody);
                        if (bufferedContentHeaders != null)
                        {
                            foreach (var contentHeader in bufferedContentHeaders)
                            {
                                if (crossHost && !IsSafeCrossOriginContentHeader(contentHeader.Key))
                                {
                                    continue;
                                }
                                if (string.Equals(contentHeader.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }
                                clonedContent.Headers.TryAddWithoutValidation(contentHeader.Key, contentHeader.Value);
                            }
                        }
                        nextRequest.Content = clonedContent;
                    }
                }
                catch
                {
                    nextRequest?.Dispose();
                    response.Dispose();
                    if (!ReferenceEquals(currentRequest, request))
                    {
                        currentRequest.Dispose();
                    }
                    throw;
                }

                response.Dispose();
                if (!ReferenceEquals(currentRequest, request))
                {
                    currentRequest.Dispose();
                }

                currentRequest = nextRequest;
                redirects++;
            }
        }

        private static bool IsRedirectStatus(HttpStatusCode statusCode)
        {
            return statusCode is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect;
        }
    }
}
