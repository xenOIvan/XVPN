namespace ServiceLib.Handler.Fmt;

public class Hysteria2Fmt : BaseFmt
{
    public static ProfileItem? Resolve(string str, out string msg)
    {
        msg = ResUI.ConfigurationFormatIncorrect;
        ProfileItem item = new()
        {
            ConfigType = EConfigType.Hysteria2
        };

        var url = Utils.TryUri(str);
        if (url == null)
        {
            return null;
        }

        item.Address = url.IdnHost;
        // The URI scheme makes the port optional and defaults it to 443. Uri.Port answers -1 for
        // an unregistered scheme carrying no port, which ProfileItem.IsValid then rejects.
        // Only -1 means "omitted": an explicit ":0" has to stay 0 and be rejected the way it
        // always was, instead of being quietly redirected to a server the link never named.
        item.Port = url.Port == -1 ? 443 : url.Port;
        item.Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped);
        item.Password = Utils.UrlDecode(url.UserInfo);

        var query = Utils.ParseQueryString(url.Query);
        ResolveUriQuery(query, ref item);
        ResolveHy2UriQuery(query, ref item);

        return item;
    }

    public static string? ToUri(ProfileItem? item)
    {
        if (item == null)
        {
            return null;
        }
        var protocolExtraItem = item.GetProtocolExtra();
        if (!protocolExtraItem.Hy2RealmUrl.TrimEx().IsNullOrEmpty())
        {
            return ToUriForRealm(item);
        }

        var remark = string.Empty;
        if (item.Remarks.IsNotEmpty())
        {
            remark = "#" + Utils.UrlEncode(item.Remarks);
        }
        var dicQuery = new Dictionary<string, string>();
        ToUriQueryLite(item, ref dicQuery);
        ToHy2UriQuery(item, ref dicQuery);

        return ToUri(EConfigType.Hysteria2, item.Address, item.Port, item.Password, dicQuery, remark);
    }

    public static ProfileItem? ResolveFull2(string strData, string? subRemarks)
    {
        if (string.IsNullOrWhiteSpace(strData)
            || HtmlPageFmt.IsHtmlPage(strData)
            || !Contains(strData, "server", "auth"))
        {
            return null;
        }

        var isValid = false;
        try
        {
            var trimmed = strData.AsSpan().TrimStart();
            if (!trimmed.IsEmpty && trimmed[0] == '{')
            {
                var docOptions = new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                };
                if (JsonNode.Parse(strData, nodeOptions: null, docOptions) is JsonObject obj)
                {
                    var hasServer = TryGetStrictJsonString(obj, "server", out _);
                    var authNode = obj["auth"];
                    var hasAuth = (authNode is JsonValue av
                            && av.GetValueKind() == JsonValueKind.String
                            && av.TryGetValue<string>(out var authStr)
                            && !string.IsNullOrWhiteSpace(authStr))
                        || (authNode is JsonObject ao && IsValidHy2AuthObjectJson(ao));
                    isValid = hasServer && hasAuth;
                }
            }
            else
            {
                var rootMap = YamlUtils.TryLoadSingleMapping(strData);
                if (rootMap != null
                    && YamlUtils.TryGetTrueString(rootMap, "server", out _)
                    && YamlUtils.TryGetMappingChild(rootMap, "auth", out var authNode))
                {
                    isValid = (authNode is YamlDotNet.RepresentationModel.YamlScalarNode authScalar
                            && YamlUtils.IsTrueStringScalar(authScalar))
                        || (authNode is YamlDotNet.RepresentationModel.YamlMappingNode authMap
                            && IsValidHy2AuthObjectYaml(authMap));
                }
            }
        }
        catch
        {
            return null;
        }

        if (!isValid)
        {
            return null;
        }

        var fileName = WriteAllText(strData);

        var profileItem = new ProfileItem
        {
            CoreType = ECoreType.hysteria2,
            Address = fileName,
            Remarks = subRemarks ?? "hysteria2_custom"
        };
        return profileItem;

        static bool TryGetStrictJsonString(JsonObject obj, string prop, out string value)
        {
            value = string.Empty;
            if (obj[prop] is JsonValue jv
                && jv.GetValueKind() == JsonValueKind.String
                && jv.TryGetValue<string>(out var s)
                && !string.IsNullOrWhiteSpace(s))
            {
                value = s.Trim();
                return true;
            }
            return false;
        }

        static bool IsHttpUri(string candidate)
        {
            return Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
        }

        static bool IsValidHy2AuthObjectJson(JsonObject ao)
        {
            if (!TryGetStrictJsonString(ao, "type", out var type))
            {
                return false;
            }

            return type.ToLowerInvariant() switch
            {
                "password" => TryGetStrictJsonString(ao, "password", out _),
                "userpass" => (ao["userpass"] is JsonObject up
                        && up.Count > 0
                        && up.All(kv => kv.Value is JsonValue v
                            && v.GetValueKind() == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(v.GetValue<string>())))
                    || (TryGetStrictJsonString(ao, "username", out _) && TryGetStrictJsonString(ao, "password", out _)),
                "http" => TryGetStrictJsonString(ao, "url", out var url) && IsHttpUri(url),
                "command" => TryGetStrictJsonString(ao, "command", out _),
                _ => false,
            };
        }

        static bool IsValidHy2AuthObjectYaml(YamlDotNet.RepresentationModel.YamlMappingNode authMap)
        {
            if (!YamlUtils.TryGetTrueString(authMap, "type", out var type))
            {
                return false;
            }

            return type.ToLowerInvariant() switch
            {
                "password" => YamlUtils.TryGetTrueString(authMap, "password", out _),
                "userpass" => (YamlUtils.TryGetMappingChild(authMap, "userpass", out var upNode)
                        && upNode is YamlDotNet.RepresentationModel.YamlMappingNode upMap
                        && upMap.Children.Count > 0
                        && upMap.Children.All(kv => kv.Value is YamlDotNet.RepresentationModel.YamlScalarNode vs
                            && YamlUtils.IsTrueStringScalar(vs)))
                    || (YamlUtils.TryGetTrueString(authMap, "username", out _) && YamlUtils.TryGetTrueString(authMap, "password", out _)),
                "http" => YamlUtils.TryGetTrueString(authMap, "url", out var url) && IsHttpUri(url),
                "command" => YamlUtils.TryGetTrueString(authMap, "command", out _),
                _ => false,
            };
        }
    }

    public static ProfileItem? ResolveRealm(string str, out string msg)
    {
        msg = ResUI.ConfigurationFormatIncorrect;
        ProfileItem item = new()
        {
            ConfigType = EConfigType.Hysteria2
        };
        var realmStr = str["hysteria2+".Length..];
        var result = HyRealm.TryParse(realmStr, out var realm);
        if (!result || realm == null)
        {
            return null;
        }

        var url = Utils.TryUri(str);
        if (url == null)
        {
            return null;
        }

        item.Address = realm.RendezvousHost;
        item.Port = realm.RendezvousPort;
        item.Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped);

        var query = Utils.ParseQueryString(url.Query);
        ResolveUriQuery(query, ref item);
        var authPassword = GetQueryDecoded(query, "auth");
        if (authPassword.IsNullOrEmpty())
        {
            return null;
        }
        item.Password = authPassword;
        ResolveHy2UriQuery(query, ref item);
        item.SetProtocolExtra(item.GetProtocolExtra() with
        {
            Hy2RealmUrl = realm.ToUri(),
        });

        msg = string.Empty;
        return item;
    }

    public static string? ToUriForRealm(ProfileItem? item)
    {
        if (item == null)
        {
            return null;
        }
        var protocolExtraItem = item.GetProtocolExtra();
        var result = HyRealm.TryParse(protocolExtraItem.Hy2RealmUrl, out var realm);
        if (!result || realm == null)
        {
            return null;
        }

        var remark = string.Empty;
        if (item.Remarks.IsNotEmpty())
        {
            remark = "#" + Utils.UrlEncode(item.Remarks);
        }
        var dicQuery = new Dictionary<string, string>();
        ToUriQueryLite(item, ref dicQuery);
        ToHy2UriQuery(item, ref dicQuery);

        dicQuery.Add("auth", Utils.UrlEncode(item.Password));

        var queryBuilder = new StringBuilder();
        queryBuilder.Append('?');
        foreach (var kv in dicQuery)
        {
            queryBuilder.Append(kv.Key);
            queryBuilder.Append('=');
            queryBuilder.Append(kv.Value);
            queryBuilder.Append('&');
        }
        foreach (var stun in realm.StunList)
        {
            queryBuilder.Append("stun=");
            queryBuilder.Append(Utils.UrlEncode(stun));
            queryBuilder.Append('&');
        }
        var query = queryBuilder.ToString().TrimEnd('&');

        var url = $"{Utils.UrlEncode(realm.Token)}@{GetIpv6(realm.RendezvousHost)}:{realm.RendezvousPort}";
        var scheme = realm.IsHttp ? Global.Hysteria2HttpRealmProtocolShare : Global.Hysteria2RealmProtocolShare;
        return $"{scheme}{url}/{realm.RealmName}{query}{remark}";
    }

    private static void ResolveHy2UriQuery(NameValueCollection query, ref ProfileItem item)
    {
        if (GetQueryValue(query, "insecure") == "1")
        {
            item.AllowInsecure = Global.StringTrue;
        }
        if (item.CertSha.IsNullOrEmpty())
        {
            var pinSHA256 = GetQueryDecoded(query, "pinSHA256");
            item.CertSha = pinSHA256;
            if (!pinSHA256.IsNullOrEmpty())
            {
                // NOTE:
                // To accommodate Xray changes,
                // some providers issue self-signed cert links with `insecure = false` and a certificate fingerprint,
                // breaking interoperability between Xray, official Hysteria 2 client, and sing-box.
                // Since this won't compromise the overall security model,
                // `insecure = true` is automatically set when a fingerprint is detected,
                // and the value is restored when generating configurations.
                item.AllowInsecure = Global.StringTrue;
            }
        }
        item.EchConfigList = GetQueryDecoded(query, "ech");
        item.SetProtocolExtra(item.GetProtocolExtra() with
        {
            Ports = GetQueryDecoded(query, "mport"),
            SalamanderPass = GetQueryDecoded(query, "obfs-password"),
            // NOTE: The "PacketSize" parameter is not defined by the official URI Scheme, may remove or rename it in the future.
            GeckoMinPacketSize = GetQueryDecoded(query, "minPacketSize"),
            GeckoMaxPacketSize = GetQueryDecoded(query, "maxPacketSize"),
        });
        if (GetQueryDecoded(query, "obfs") == "gecko")
        {
            // Ensure the "PacketSize" parameters are present for gecko obfs.
            var protocolExtraItem = item.GetProtocolExtra();
            if (protocolExtraItem.GeckoMinPacketSize.IsNullOrEmpty())
            {
                protocolExtraItem = protocolExtraItem with
                {
                    GeckoMinPacketSize = "512",
                };
            }
            if (protocolExtraItem.GeckoMaxPacketSize.IsNullOrEmpty())
            {
                protocolExtraItem = protocolExtraItem with
                {
                    GeckoMaxPacketSize = "1200",
                };
            }
            item.SetProtocolExtra(protocolExtraItem);
        }
    }

    private static void ToHy2UriQuery(ProfileItem item, ref Dictionary<string, string> dicQuery)
    {
        if (item.GetAllowInsecure())
        {
            dicQuery.Add("insecure", "1");
        }
        if (!item.CertSha.IsNullOrEmpty()
            && !item.CertSha.Contains(','))
        {
            var sha = item.CertSha;
            dicQuery.Add("pinSHA256", Utils.UrlEncode(sha));
        }
        else if (!item.Cert.IsNullOrEmpty()
            && CertPemManager.GetLeafCertSha256Thumbprint(item.Cert) is { Length: > 0 } thumbprint)
        {
            dicQuery.Add("pinSHA256", Utils.UrlEncode(thumbprint));
        }
        if (!item.EchConfigList.IsNullOrEmpty())
        {
            dicQuery.Add("ech", Utils.UrlEncode(item.EchConfigList));
        }
        var protocolExtraItem = item.GetProtocolExtra();
        var isGecko = !protocolExtraItem.GeckoMinPacketSize.IsNullOrEmpty() || !protocolExtraItem.GeckoMaxPacketSize.IsNullOrEmpty();
        if (!protocolExtraItem.SalamanderPass.IsNullOrEmpty())
        {
            dicQuery.Add("obfs", isGecko ? "gecko" : "salamander");
            dicQuery.Add("obfs-password", Utils.UrlEncode(protocolExtraItem.SalamanderPass));
            if (isGecko)
            {
                // NOTE: The "PacketSize" parameter is not defined by the official URI Scheme, may remove or rename it in the future.
                dicQuery.Add("minPacketSize", protocolExtraItem.GeckoMinPacketSize);
                dicQuery.Add("maxPacketSize", protocolExtraItem.GeckoMaxPacketSize);
            }
        }
        if (!protocolExtraItem.Ports.IsNullOrEmpty())
        {
            dicQuery.Add("mport", Utils.UrlEncode(protocolExtraItem.Ports.Replace(':', '-')));
        }
    }
}
