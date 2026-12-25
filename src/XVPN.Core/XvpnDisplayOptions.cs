using System.Text.Json.Serialization;

namespace XVPN.Core;

// Explicit list of non-secret view preferences. Never persist clipboard or search text here.
public sealed record XvpnDisplayOptions(
    string FontSize, string Spacing, bool Simple, bool ActivityOpen, bool FullLog,
    bool ShowFlags, bool FavoritesFirst, bool ReduceMotion, bool PasteImport,
    bool ShowSpeeds, int ActivityLimit, string SortBy, bool OnlyWorking,
    string DestinationSort, int RouteFilter, int LogFilter, string SrvGroup = "", bool RefreshStale = true)
{
    [JsonIgnore]
    public bool IsValid =>
        SrvGroup is { Length: <= XvpnRpcParser.MaxIdLength } && !SrvGroup.Any(char.IsControl) &&
        FontSize is "100" or "115" or "130" or "150" &&
        Spacing is "compact" or "comfortable" or "roomy" &&
        ActivityLimit is 50 or 100 or 150 or 300 &&
        SortBy is "score" or "ms" or "speed" or "none" &&
        DestinationSort is "count" or "last" &&
        RouteFilter is >= -1 and <= 2 && LogFilter is >= -1 and <= 3;
}
