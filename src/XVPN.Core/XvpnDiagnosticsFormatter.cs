using System.Text.Json;
using System.Text.RegularExpressions;

namespace XVPN.Core;

public static class XvpnDiagnosticsFormatter
{
    private static readonly Dictionary<string, string> _allowedPublicDns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["localhost"] = "localhost",
        ["1.1.1.1"] = "1.1.1.1",
        ["1.0.0.1"] = "1.0.0.1",
        ["8.8.8.8"] = "8.8.8.8",
        ["8.8.4.4"] = "8.8.4.4",
        ["9.9.9.9"] = "9.9.9.9",
        ["https://cloudflare-dns.com/dns-query"] = "https://cloudflare-dns.com/dns-query",
        ["https://1.1.1.1/dns-query"] = "https://1.1.1.1/dns-query",
        ["https://dns.google/dns-query"] = "https://dns.google/dns-query",
        ["https://dns.quad9.net/dns-query"] = "https://dns.quad9.net/dns-query",
    };

    public static string ClassifyDnsField(JsonElement simpleDns, string fieldName, ref int deniedCount)
    {
        if (!simpleDns.TryGetProperty(fieldName, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return "NONE";
        }

        var raw = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return "EMPTY";
        }

        if (XvpnBootstrapService.IsDeniedDnsValue(raw) || XvpnBootstrapService.ContainsDeniedDnsToken(raw))
        {
            deniedCount++;
            return "DENIED";
        }

        if (_allowedPublicDns.TryGetValue(raw, out var canonical))
        {
            return canonical;
        }

        return "CUSTOM_CLEAN_REDACTED";
    }

    // Never pass whole URLs, credentials or profile payloads into the error feed.
    private static readonly Regex Sensitive = new(
        @"(?i)\b[a-z][a-z0-9+.-]*://[^\s]+|[^\s@]+@[^\s@]+|\b(?:authorization|cookie|bearer|(?:(?:refresh|access|id|auth|session)[-_]?)?token|session[-_]?id|password|passwd|pwd|secret|uuid|email|api[-_]?key|private[-_]?key)\b[\s:=""']+[^\r\n]*|[a-zA-Z0-9_\-+/=]{32,}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string RedactError(string message)
    {
        var safe = Sensitive.Replace(message, "[redacted]").Trim();
        return TruncateTrayTooltip(safe, 2048);
    }

    public static string DescribeDownloadFailure(Exception? ex)
    {
        if (ex is HttpRequestException { StatusCode: { } http })
            return http switch
            {
                System.Net.HttpStatusCode.NotFound => "HTTP 404. Check the subscription link with the provider.",
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                    $"HTTP {(int)http}. Check your subscription access.",
                _ => $"HTTP {(int)http}."
            };
        if (ex?.GetBaseException() is System.Net.Sockets.SocketException socket)
            return $"Network error ({socket.SocketErrorCode}).";
        if (ex is OperationCanceledException or TimeoutException) return "The request timed out.";
        return ex == null ? "" : ex.GetBaseException().GetType().Name;
    }

    public static string DescribeException(Exception ex)
    {
        var cause = ex.GetBaseException();
        var status = ex is HttpRequestException { StatusCode: { } http } ? $" HTTP {(int)http}" : "";
        var frame = new System.Diagnostics.StackTrace(cause, false).GetFrames()
            .Select(f => f.GetMethod()?.DeclaringType)
            .FirstOrDefault(t => t?.Namespace?.StartsWith("XVPN.", StringComparison.Ordinal) == true
                || t?.Namespace?.StartsWith("ServiceLib.", StringComparison.Ordinal) == true);
        var location = frame == null ? "" : $" in {frame.DeclaringType?.Name ?? frame.Name}";
        return $"{cause.GetType().Name}{status}{location}";
    }

    public static string FormatSafeDiagnosticError(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex.GetType().Name;
    }

    public static string TruncateTrayTooltip(string? text, int maxChars = 63)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "XVPN";
        }

        if (maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        if (maxChars == 1)
        {
            return "…";
        }

        var cut = maxChars - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), "…");
    }
}
