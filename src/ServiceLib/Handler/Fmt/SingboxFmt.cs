namespace ServiceLib.Handler.Fmt;

public class SingboxFmt : BaseFmt
{
    public static List<ProfileItem> ResolveToCustom(string strData, string? subRemarks)
    {
        var jsonNode = JsonUtils.ParseJson(strData);
        return ResolveCommon(jsonNode, subRemarks, false);
    }

    public static List<ProfileItem> ResolveToCustomOutbound(string strData, string? subRemarks)
    {
        var jsonNode = JsonUtils.ParseJson(strData);
        return ResolveCommon(jsonNode, subRemarks, true);
    }

    private static List<ProfileItem> ResolveCommon(JsonNode? jsonNode, string? subRemarks, bool isOutbound)
    {
        if (jsonNode is JsonArray jsonArray)
        {
            return
            [
                .. jsonArray.Select(item => ResolveCommon(item, subRemarks, isOutbound))
                    .Where(list => list is { Count: > 0 })
                    .SelectMany(list => list),
            ];
        }
        if (jsonNode is not JsonObject jsonObject)
        {
            return [];
        }
        // Process the individual JSON object
        var profileList = new List<ProfileItem>();
        if (!isOutbound)
        {
            var fullProfile = ResolveFull(jsonObject, subRemarks);
            if (fullProfile is not null)
            {
                profileList.Add(fullProfile);
                return profileList;
            }
        }
        profileList.AddRange(ResolveFullToOutbound(jsonObject, subRemarks));
        if (profileList.Count != 0)
        {
            return profileList;
        }
        var outboundProfile = ResolveOutbound(jsonObject, subRemarks);
        if (outboundProfile is not null)
        {
            profileList.Add(outboundProfile);
        }
        return profileList;
    }

    private static ProfileItem? ResolveFull(JsonObject jsonObject, string? subRemarks)
    {
        if (jsonObject?["inbounds"] == null)
        {
            return null;
        }

        var hasUsableOutbound = jsonObject["outbounds"] is JsonArray outboundsArray
            && outboundsArray.Any(IsValidSingboxOutbound);
        var hasUsableEndpoint = jsonObject["endpoints"] is JsonArray endpointsArray
            && endpointsArray.Any(IsValidSingboxEndpoint);
        if (!hasUsableOutbound && !hasUsableEndpoint)
        {
            return null;
        }

        var fileName = WriteAllText(JsonUtils.Serialize(jsonObject));
        var profileItem = new ProfileItem
        {
            ConfigType = EConfigType.Custom,
            CoreType = ECoreType.sing_box,
            Address = fileName,
            Remarks = subRemarks ?? "singbox_custom",
        };

        return profileItem;
    }

    private static List<ProfileItem> ResolveFullToOutbound(JsonObject jsonObject, string? subRemarks)
    {
        if (jsonObject?["outbounds"] is not JsonArray outboundsArray)
        {
            return [];
        }
        List<ProfileItem> lstResult = [];
        foreach (var outbound in outboundsArray)
        {
            if (outbound is not JsonObject outboundObj)
            {
                continue;
            }
            var profileIt = ResolveOutbound(outboundObj, subRemarks);
            if (profileIt != null)
            {
                lstResult.Add(profileIt);
            }
        }
        return lstResult;
    }

    private static ProfileItem? ResolveOutbound(JsonObject jsonObject, string? subRemarks)
    {
        if (!IsValidSingboxOutbound(jsonObject))
        {
            return null;
        }
        var type = jsonObject["type"]?.ToString();
        if (type is null or "direct" or "block" or "dns" or "selector" or "urltest")
        {
            return null;
        }
        var tag = jsonObject["tag"]?.ToString();
        var remarks = $"{type}_{tag}";
        var fileName = WriteAllText(JsonUtils.Serialize(jsonObject));
        var profileItem = new ProfileItem
        {
            ConfigType = EConfigType.Outbound,
            CoreType = ECoreType.sing_box,
            Address = fileName,
            Remarks = remarks,
        };
        return profileItem;
    }

    public static bool IsValidSingboxOutbound(JsonNode? jsonNode)
    {
        if (jsonNode is not JsonObject obj || !TryGetNonEmptyString(obj, "type", out var rawType))
        {
            return false;
        }

        return rawType.Trim().ToLowerInvariant() switch
        {
            "vless" or "vmess" or "tuic" =>
                TryGetNonEmptyString(obj, "server", out _)
                && IsValidPort(obj["server_port"])
                && TryGetNonEmptyString(obj, "uuid", out _),

            "trojan" or "shadowsocks" or "hysteria2" or "anytls" =>
                TryGetNonEmptyString(obj, "server", out _)
                && IsValidPort(obj["server_port"])
                && TryGetNonEmptyString(obj, "password", out _),

            "socks" or "http" or "hysteria" or "naive" or "shadowtls" or "ssh" =>
                TryGetNonEmptyString(obj, "server", out _)
                && IsValidPort(obj["server_port"]),

            "wireguard" =>
                (TryGetNonEmptyString(obj, "server", out _)
                    && IsValidPort(obj["server_port"])
                    && TryGetNonEmptyString(obj, "peer_public_key", out _))
                || (obj["peers"] is JsonArray peers
                    && peers.OfType<JsonObject>().Any(p =>
                        TryGetNonEmptyString(p, "server", out _)
                        && IsValidPort(p["server_port"])
                        && TryGetNonEmptyString(p, "public_key", out _))),

            _ => false,
        };
    }

    public static bool IsValidSingboxEndpoint(JsonNode? jsonNode)
    {
        if (jsonNode is not JsonObject obj || !TryGetNonEmptyString(obj, "type", out var rawType))
        {
            return false;
        }

        return rawType.Trim().ToLowerInvariant() switch
        {
            "wireguard" => obj["peers"] is JsonArray peers
                && peers.OfType<JsonObject>().Any(p =>
                    (TryGetNonEmptyString(p, "address", out _) || TryGetNonEmptyString(p, "server", out _))
                    && (IsValidPort(p["port"]) || IsValidPort(p["server_port"]))
                    && TryGetNonEmptyString(p, "public_key", out _)),

            _ => false,
        };
    }

    private static bool TryGetNonEmptyString(JsonObject obj, string prop, out string value)
    {
        value = string.Empty;
        if (obj[prop] is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
        {
            value = s;
            return true;
        }
        return false;
    }

    private static bool IsValidPort(JsonNode? node)
    {
        return node is JsonValue jv
            && jv.TryGetValue<int>(out var port)
            && port is >= 1 and <= 65535;
    }
}
