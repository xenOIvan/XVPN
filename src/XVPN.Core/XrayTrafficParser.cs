using System.Net;
using System.Text.RegularExpressions;

namespace XVPN.Core;

public sealed partial class XrayTrafficParser
{
    private const int MaxEvents = 300;
    private readonly Lock _lock = new();
    private readonly LinkedList<TrafficEvent> _events = new();
    private readonly LinkedList<TrafficEvent> _errors = new();
    private readonly LinkedList<TrafficEvent> _diagnostics = new();
    private long _nextId;

    [GeneratedRegex(@"^(?:\d{4}[/-]\d{2}[/-]\d{2}\s+)?(?:\d{2}:\d{2}:\d{2}(?:\.\d+)?\s+)?\[(?:Warning|Info|Debug)\]", RegexOptions.IgnoreCase)]
    private static partial Regex DiagnosticRegex();

    [GeneratedRegex(@"^(?:(?:\d{4}[/-]\d{2}[/-]\d{2}\s+))?(?<time>\d{2}:\d{2}:\d{2})", RegexOptions.Compiled)]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"accepted\s+(?:(?<net>tcp|udp):)?(?<dest>[^\s]+)\s+\[(?<in>[^\]]+?)\s*(?:->|>>)\s*(?<out>[^\]]+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AcceptedRegex();

    [GeneratedRegex(@"rejected\s+(?:(?<net>tcp|udp):)?(?<dest>[^\s]+)(?:\s+\[(?<in>[^\]]+?)(?:\s*(?:->|>>)\s*(?<out>[^\]]+))?\])?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RejectedRegex();

    public static bool IsCoreError(string line) =>
        line.Contains("[Error]", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Failed to start:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("[Fatal]", StringComparison.OrdinalIgnoreCase);

    public TrafficEvent? AddLine(string? line, int statePort)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var trimmed = line.Trim();
        // The controller records these separately, even if the message mentions rejected traffic.
        if (IsCoreError(trimmed)) return null;
        var timeMatch = TimestampRegex().Match(trimmed);
        var time = timeMatch.Success ? timeMatch.Groups["time"].Value : DateTime.Now.ToString("HH:mm:ss");

        if (DiagnosticRegex().IsMatch(trimmed))
        {
            return PushEvent(time, "Xray", "", "", "", "Diagnostic", "", trimmed);
        }

        var accepted = AcceptedRegex().Match(trimmed);
        if (accepted.Success)
        {
            var net = accepted.Groups["net"].Value;
            var rawDest = accepted.Groups["dest"].Value;
            var inbound = accepted.Groups["in"].Value.Trim();
            var outbound = accepted.Groups["out"].Value.Trim();

            var (host, port, proto) = ParseDestination(net, rawDest);
            if (IsNoise(host, port, inbound, outbound, statePort))
            {
                return null;
            }

            var category = MapCategory(outbound, rejected: false);
            return PushEvent(time, host, inbound, outbound, proto, category, outbound, trimmed);
        }

        var rejected = RejectedRegex().Match(trimmed);
        if (rejected.Success)
        {
            var net = rejected.Groups["net"].Value;
            var rawDest = rejected.Groups["dest"].Value;
            // "rejected proxy/socks: ..." describes a failed handshake, not a destination.
            if (net.Length == 0 && !rejected.Groups["in"].Success && !rawDest.Contains("://") &&
                (rawDest.Contains('/') || !rawDest.Contains(':')))
                return PushEvent(time, "Xray", "", "", "", "Diagnostic", "", trimmed);
            var inbound = rejected.Groups["in"].Success ? rejected.Groups["in"].Value.Trim() : "-";
            var outbound = rejected.Groups["out"].Success ? rejected.Groups["out"].Value.Trim() : "block";

            var (host, port, proto) = ParseDestination(net, rawDest);
            if (IsNoise(host, port, inbound, outbound, statePort))
            {
                return null;
            }

            return PushEvent(time, host, inbound, outbound, proto, "Block", "rejected", trimmed);
        }

        return null;
    }

    public IReadOnlyList<TrafficEvent> GetSnapshot()
    {
        lock (_lock)
        {
            return _events.Concat(_errors).Concat(_diagnostics).OrderByDescending(ev => ev.Id).ToList();
        }
    }

    public TrafficEvent AddError(string source, string message)
    {
        lock (_lock)
        {
            var ev = new TrafficEvent(++_nextId, DateTime.Now.ToString("HH:mm:ss"), source, "", "",
                "", "Error", "", message);
            _errors.AddFirst(ev);
            if (_errors.Count > 50) _errors.RemoveLast();
            return ev;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _events.Clear();
            _errors.Clear();
            _diagnostics.Clear();
        }
    }

    private TrafficEvent PushEvent(string time, string host, string inbound, string outbound, string proto, string category, string rawRule, string line)
    {
        var safeLine = XvpnDiagnosticsFormatter.RedactError(line);
        lock (_lock)
        {
            var ev = new TrafficEvent(++_nextId, time, host, inbound, outbound, proto, category, rawRule, RawLine: safeLine);
            var buffer = category == "Diagnostic" ? _diagnostics : _events;
            buffer.AddFirst(ev);
            if (buffer.Count > MaxEvents) buffer.RemoveLast();
            return ev;
        }
    }

    private static (string Host, string Port, string Proto) ParseDestination(string netPrefix, string rawDest)
    {
        var dest = rawDest.Trim();
        var scheme = string.Empty;

        if (dest.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "HTTPS";
            dest = dest[8..];
        }
        else if (dest.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "HTTP";
            dest = dest[7..];
        }
        else if (dest.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "TCP";
            dest = dest[6..];
        }
        else if (dest.StartsWith("udp://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "UDP";
            dest = dest[6..];
        }

        var pathIdx = dest.IndexOfAny(['/', '?', '#']);
        if (pathIdx >= 0)
        {
            dest = dest[..pathIdx];
        }

        var userEnd = dest.LastIndexOf('@');
        if (userEnd >= 0) dest = dest[(userEnd + 1)..];
        var host = dest;
        var port = string.Empty;

        if (dest.StartsWith('['))
        {
            var closeIdx = dest.IndexOf(']');
            if (closeIdx > 0)
            {
                host = dest[1..closeIdx];
                if (closeIdx + 1 < dest.Length && dest[closeIdx + 1] == ':')
                {
                    port = dest[(closeIdx + 2)..];
                }
            }
        }
        else
        {
            var lastColon = dest.LastIndexOf(':');
            if (lastColon > 0 && dest.IndexOf(':') == lastColon)
            {
                host = dest[..lastColon];
                port = dest[(lastColon + 1)..];
            }
        }

        var transport = !string.IsNullOrEmpty(netPrefix)
            ? netPrefix.ToUpperInvariant()
            : (!string.IsNullOrEmpty(scheme) ? scheme : "TCP");

        if (string.IsNullOrEmpty(port) && scheme == "HTTP")
        {
            port = "80";
        }
        else if (string.IsNullOrEmpty(port) && scheme == "HTTPS")
        {
            port = "443";
        }

        var proto = string.IsNullOrEmpty(port) ? transport : $"{transport} {port}";
        return (host.TrimEnd('.'), port, proto);
    }

    private static bool IsNoise(string host, string port, string inbound, string outbound, int statePort)
    {
        var isLoopback = string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

        if (!isLoopback)
        {
            return false;
        }

        if (statePort > 0 && string.Equals(port, statePort.ToString(), StringComparison.Ordinal))
        {
            return true;
        }

        if (inbound.Equals("api", StringComparison.OrdinalIgnoreCase)
            || inbound.StartsWith("metrics", StringComparison.OrdinalIgnoreCase)
            || inbound.StartsWith("dns-module", StringComparison.OrdinalIgnoreCase)
            || inbound.StartsWith("direct-dns-", StringComparison.OrdinalIgnoreCase)
            || outbound.Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string MapCategory(string outbound, bool rejected)
    {
        if (rejected)
        {
            return "Block";
        }

        if (outbound.StartsWith("proxy", StringComparison.OrdinalIgnoreCase))
        {
            return "VPN";
        }

        if (outbound.StartsWith("block", StringComparison.OrdinalIgnoreCase))
        {
            return "Block";
        }

        if (outbound.StartsWith("direct", StringComparison.OrdinalIgnoreCase))
        {
            return "Direct";
        }

        return "Direct";
    }
}
