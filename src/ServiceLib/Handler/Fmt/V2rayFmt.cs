namespace ServiceLib.Handler.Fmt;

public class V2rayFmt : BaseFmt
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
        if (jsonObject?["inbounds"] == null
            || jsonObject["outbounds"] == null)
        {
            return null;
        }

        if (jsonObject["outbounds"] is JsonArray outboundsArray)
        {
            if (!outboundsArray.Any(IsValidV2rayOutbound))
            {
                return null;
            }
        }
        else
        {
            return null;
        }

        var fileName = WriteAllText(JsonUtils.Serialize(jsonObject));

        var profileItem = new ProfileItem
        {
            ConfigType = EConfigType.Custom,
            CoreType = ECoreType.Xray,
            Address = fileName,
            Remarks = jsonObject["remarks"]?.ToString() ?? subRemarks ?? "v2ray_custom",
        };

        return profileItem;
    }

    public static List<ProfileItem> ResolveFullToOutbound(JsonObject jsonObject, string? subRemarks)
    {
        if (jsonObject["outbounds"] is not JsonArray outboundsArray)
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

    public static ProfileItem? ResolveOutbound(JsonObject jsonObject, string? subRemarks)
    {
        if (!IsValidV2rayOutbound(jsonObject))
        {
            return null;
        }
        var protocol = jsonObject["protocol"]?.ToString();
        if (protocol is null or "freedom" or "blackhole" or "dns" or "loopback")
        {
            return null;
        }
        var tag = jsonObject["tag"]?.ToString();
        var remarks = $"{protocol}_{tag}";
        var fileName = WriteAllText(JsonUtils.Serialize(jsonObject));
        var profileItem = new ProfileItem
        {
            ConfigType = EConfigType.Outbound,
            CoreType = ECoreType.Xray,
            Address = fileName,
            Remarks = remarks,
        };
        return profileItem;
    }

    public static bool IsValidV2rayOutbound(JsonNode? jsonNode)
    {
        if (jsonNode is not JsonObject jsonObject
            || !TryGetNonEmptyString(jsonObject, "protocol", out var rawProto)
            || jsonObject["settings"] is not JsonObject settings)
        {
            return false;
        }

        return rawProto.Trim().ToLowerInvariant() switch
        {
            "vless" or "vmess" => settings["vnext"] is JsonArray vnext
                && vnext.OfType<JsonObject>().Any(v =>
                    TryGetNonEmptyString(v, "address", out _)
                    && IsValidPort(v["port"])
                    && v["users"] is JsonArray users
                    && users.OfType<JsonObject>().Any(u => TryGetNonEmptyString(u, "id", out _))),

            "trojan" => settings["servers"] is JsonArray trojanServers
                && trojanServers.OfType<JsonObject>().Any(s =>
                    TryGetNonEmptyString(s, "address", out _)
                    && IsValidPort(s["port"])
                    && TryGetNonEmptyString(s, "password", out _)),

            "shadowsocks" => settings["servers"] is JsonArray ssServers
                && ssServers.OfType<JsonObject>().Any(s =>
                    TryGetNonEmptyString(s, "address", out _)
                    && IsValidPort(s["port"])
                    && TryGetNonEmptyString(s, "password", out _)
                    && TryGetNonEmptyString(s, "method", out _)),

            "socks" or "http" => settings["servers"] is JsonArray proxyServers
                && proxyServers.OfType<JsonObject>().Any(s =>
                    TryGetNonEmptyString(s, "address", out _)
                    && IsValidPort(s["port"])),

            "wireguard" => settings["peers"] is JsonArray peers
                && peers.OfType<JsonObject>().Any(p =>
                    TryGetNonEmptyString(p, "endpoint", out _)
                    && TryGetNonEmptyString(p, "publicKey", out _)),

            "hysteria" or "hysteria2" =>
                (TryGetNonEmptyString(settings, "address", out _) && IsValidPort(settings["port"]))
                || (settings["servers"] is JsonArray hyServers
                    && hyServers.OfType<JsonObject>().Any(s =>
                        TryGetNonEmptyString(s, "address", out _)
                        && IsValidPort(s["port"]))),

            _ => false,
        };

        static bool TryGetNonEmptyString(JsonObject obj, string prop, out string value)
        {
            value = string.Empty;
            if (obj[prop] is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            {
                value = s;
                return true;
            }
            return false;
        }

        static bool IsValidPort(JsonNode? node)
        {
            return node is JsonValue jv
                && jv.TryGetValue<int>(out var port)
                && port is >= 1 and <= 65535;
        }
    }
}
