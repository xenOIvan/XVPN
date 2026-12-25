using System.Text.Json;

namespace XVPN.Core;

public static class XvpnJson
{
    public static readonly JsonSerializerOptions CamelCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static readonly JsonSerializerOptions CamelCaseCompact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };
}

public sealed record XvpnSnapshot(
    bool Connected,
    bool Connecting,
    bool CleanupPending,
    string ActiveIndexId,
    long SessionSeconds,
    double DlMBps,
    double UlMBps,
    int LocalPort,
    bool TunEnabled,
    bool SysProxyEnabled,
    bool IsAdmin,
    bool LegacyDetected,
    bool HideNoTls,
    string ActiveRoutingId,
    string LastReport,
    long BlockedEgressCount,
    bool JobActive,
    string JobLabel,
    int JobPercent,
    IReadOnlyList<SubscriptionDto> Subscriptions,
    IReadOnlyList<RoutingProfileDto> RoutingProfiles,
    IReadOnlyList<ServerDto> Servers,
    IReadOnlyDictionary<string, string> Overrides,
    IReadOnlyList<TrafficEvent> Traffic,
    long NextAutoTestUnixMs = 0,
    long ProxyKiB = 0,
    long DirectKiB = 0,
    IReadOnlyList<string>? TestedIds = null,
    XvpnTestOptions? TestOptions = null,
    long LastTestUnixMs = 0,
    string? BestIndexId = null,
    bool AutoBestEnabled = true);

public sealed record SubscriptionDto(
    string Id,
    string Remarks,
    int Count);

public sealed record RoutingProfileDto(
    string Id,
    string Remarks,
    bool IsActive,
    int RuleCount);

public sealed record ServerDto(
    string IndexId,
    string Remarks,
    string CountryCode,
    string SubId,
    string SubRemarks,
    string ProtocolLabel,
    bool Encrypted,
    bool IsCustomJson,
    int? DelayMs,
    double? SpeedMBps,
    int Score,
    bool IsFavorite,
    string? TestNote = null);

public sealed record ServerMetricMessage(string IndexId, int? DelayMs, double? SpeedMBps, int Score, string? TestNote = null)
{
    public string Type => "serverMetric";
}

public sealed record TrafficEvent(
    long Id,
    string Time,
    string Host,
    string Inbound,
    string Outbound,
    string Proto,
    string Category,
    string RawRule,
    string? ErrorDetail = null,
    string? RawLine = null);

public sealed class XvpnMeta
{
    public HashSet<string> Favorites { get; set; } = new(StringComparer.Ordinal);
    public bool HideNoTls { get; set; }
    public Dictionary<string, string> CustomOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
