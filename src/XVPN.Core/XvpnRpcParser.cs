using System.Text.Json;

namespace XVPN.Core;

public sealed record XvpnRpcCommand(
    string Cmd,
    bool? BoolValue = null,
    string? IdValue = null,
    string? Host = null,
    string? Target = null,
    int? Port = null,
    XvpnTestOptions? Tests = null,
    XvpnDisplayOptions? Display = null,
    string? Text = null);

public static class XvpnRpcParser
{
    public const int MaxMessageLength = 8192;
    public const int MaxPasteLength = 1024 * 1024;
    public const int MaxIdLength = 128;
    public const int MaxHostLength = 253;

    public static bool IsAllowedAppUri(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "xvpn.app", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo);
    }

    public static string InferToastLevel(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "ok";
        }

        var lower = message.ToLowerInvariant();
        if (message.StartsWith("Connected:", StringComparison.Ordinal)) return "ok";
        if (lower.Contains("error", StringComparison.Ordinal)
            || lower.Contains("fail", StringComparison.Ordinal)
            || lower.Contains("exited unexpectedly", StringComparison.Ordinal)
            || lower.Contains("could not", StringComparison.Ordinal)
            || lower.Contains("invalid", StringComparison.Ordinal))
        {
            return "error";
        }

        if (message.StartsWith("Partial refresh", StringComparison.Ordinal) ||
            message.StartsWith("Connection blocked", StringComparison.Ordinal) ||
            message.EndsWith(" skipped.", StringComparison.Ordinal)) return "warn";
        if (lower.Contains("warn", StringComparison.Ordinal)
            || lower.Contains("cancel", StringComparison.Ordinal)
            || lower.Contains("still in use", StringComparison.Ordinal)
            || lower.Contains("no server profile", StringComparison.Ordinal)
            || lower.Contains("admin", StringComparison.Ordinal)
            || lower.Contains("elevat", StringComparison.Ordinal)
            || lower.Contains("legacy", StringComparison.Ordinal)
            || lower.Contains("denied", StringComparison.Ordinal))
        {
            return "warn";
        }

        return "ok";
    }

    public static bool TryParseCommand(string? rawJson, out XvpnRpcCommand command)
    {
        command = new XvpnRpcCommand(string.Empty);
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson.Length > MaxPasteLength * 6 + 128)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in root.EnumerateObject())
            {
                if (!props.TryAdd(prop.Name, prop.Value))
                {
                    return false;
                }
            }

            if (!props.TryGetValue("cmd", out var cmdEl) || cmdEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var cmd = cmdEl.GetString();
            if (string.IsNullOrEmpty(cmd) || (rawJson.Length > MaxMessageLength && cmd != "importLinks"))
            {
                return false;
            }

            switch (cmd)
            {
                case "resetWindow":
                case "homePainted":
                case "saveConfig":
                case "loadConfig":
                case "ready":
                case "connect":
                case "disconnect":
                case "quit":
                case "undoDelete":
                case "hideToTray":
                case "toggleMaximize":
                case "dragWindow":
                case "takeOverLegacy":
                case "restartAsAdmin":
                case "runUpdateAndScore":
                case "refreshCachedRanking":
                case "cancelJob":
                case "clearTraffic":
                    if (props.Count != 1)
                    {
                        return false;
                    }
                    command = new XvpnRpcCommand(cmd);
                    return true;

                case "setAutoBest":
                case "setActivityPanel":
                case "setTunMode":
                case "setSysProxy":
                    if (props.Count != 2 || !TryGetBool(props, "enabled", out var enabled))
                    {
                        return false;
                    }
                    command = new XvpnRpcCommand(cmd, BoolValue: enabled);
                    return true;

                case "setLocalPort":
                    if (props.Count != 2 || !props.TryGetValue("port", out var port) ||
                        !port.TryGetInt32(out var value) || value is < 1 or > XvpnController.MaxLocalPort)
                        return false;
                    command = new(cmd, Port: value);
                    return true;

                case "setTestOptions":
                    if (ParseOptions<XvpnTestOptions>(props) is not { IsValid: true } tests)
                        return false;
                    command = new(cmd, Tests: tests);
                    return true;

                case "setDisplayOptions":
                    if (ParseOptions<XvpnDisplayOptions>(props) is not { IsValid: true } display)
                        return false;
                    command = new(cmd, Display: display);
                    return true;

                case "importLinks":
                    if (props.Count != 2 || !props.TryGetValue("text", out var links) ||
                        links.GetString() is not { Length: > 0 and <= MaxPasteLength } text ||
                        string.IsNullOrWhiteSpace(text) || text.Contains('\0'))
                        return false;
                    command = new(cmd, Text: text);
                    return true;

                case "renameSource":
                case "removeSource":
                case "refreshSource":
                    if (!TryGetId(props, "id", out var id)) return false;
                    if (cmd == "renameSource")
                    {
                        if (props.Count != 3 || !TryGetId(props, "name", out var name) ||
                            name.Length > 120 || name.Contains("://")) return false;
                        command = new(cmd, IdValue: id, Text: name);
                    }
                    else
                    {
                        if (props.Count != 2) return false;
                        command = new(cmd, IdValue: id);
                    }
                    return true;

                case "setHideNoTls":
                    if (props.Count != 2 || !TryGetBool(props, "hide", out var hide))
                    {
                        return false;
                    }
                    command = new XvpnRpcCommand(cmd, BoolValue: hide);
                    return true;

                case "deleteServer":
                case "selectServer":
                case "retestServer":
                case "toggleFavorite":
                    if (props.Count != 2 || !TryGetId(props, "indexId", out var indexId))
                    {
                        return false;
                    }
                    command = new XvpnRpcCommand(cmd, IdValue: indexId);
                    return true;

                case "setRoutingProfile":
                    if (props.Count != 2 || !TryGetId(props, "routingId", out var routingId))
                    {
                        return false;
                    }
                    command = new XvpnRpcCommand(cmd, IdValue: routingId);
                    return true;

                case "addTrafficOverride":
                    if (props.Count != 3
                        || !TryGetHost(props, out var addHost)
                        || !TryGetOverrideTarget(props, out var target))
                    {
                        return false;
                    }
                    command = new XvpnRpcCommand(cmd, Host: addHost, Target: target);
                    return true;

                case "removeTrafficOverride":
                    if (props.Count != 2 || !TryGetHost(props, out var removeHost))
                    {
                        return false;
                    }
                    command = new XvpnRpcCommand(cmd, Host: removeHost);
                    return true;

                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is JsonException
            or InvalidOperationException
            or FormatException
            or ArgumentException
            or System.Text.DecoderFallbackException)
        {
            command = new XvpnRpcCommand(string.Empty);
            return false;
        }
    }

    private static readonly JsonSerializerOptions SettingsJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    private static T? ParseOptions<T>(Dictionary<string, JsonElement> props) where T : class
    {
        if (props.Count != 2 || !props.TryGetValue("options", out var options)
            || options.ValueKind != JsonValueKind.Object) return null;
        var result = options.Deserialize<T>(SettingsJson);
        // Optional constructor arguments must also be present in commands.
        return result != null && options.GetPropertyCount() ==
            JsonSerializer.SerializeToElement(result, SettingsJson).GetPropertyCount() ? result : null;
    }

    private static bool TryGetBool(Dictionary<string, JsonElement> props, string name, out bool value)
    {
        value = false;
        if (!props.TryGetValue(name, out var el))
        {
            return false;
        }

        if (el.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (el.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        return false;
    }

    private static bool TryGetId(Dictionary<string, JsonElement> props, string name, out string value)
    {
        value = string.Empty;
        if (!props.TryGetValue(name, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxIdLength || raw.Any(char.IsControl))
        {
            return false;
        }

        value = raw;
        return true;
    }

    private static bool TryGetHost(Dictionary<string, JsonElement> props, out string host)
    {
        host = string.Empty;
        if (!props.TryGetValue("host", out var el) || el.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = el.GetString();
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl))
        {
            return false;
        }

        var normalized = CustomConfigOverlayService.NormalizeOverrideHost(raw);
        if (string.IsNullOrEmpty(normalized)
            || normalized.Length > MaxHostLength
            || normalized.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return false;
        }

        host = normalized;
        return true;
    }

    private static bool TryGetOverrideTarget(Dictionary<string, JsonElement> props, out string target)
    {
        target = string.Empty;
        if (!props.TryGetValue("target", out var el) || el.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = el.GetString();
        var normalized = CustomConfigOverlayService.NormalizeOverrideTarget(raw);
        if (normalized is not ("proxy" or "direct"))
        {
            return false;
        }

        target = normalized;
        return true;
    }
}
