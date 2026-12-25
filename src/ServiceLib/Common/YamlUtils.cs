using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ServiceLib.Common;

public partial class YamlUtils
{
    private static readonly string _tag = "YamlUtils";

    #region YAML

    /// <summary>
    /// Deserialize
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="str"></param>
    /// <returns></returns>
    public static T FromYaml<T>(string str)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(PascalCaseNamingConvention.Instance)
            .Build();
        try
        {
            var obj = deserializer.Deserialize<T>(str);
            return obj;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return deserializer.Deserialize<T>("");
        }
    }

    /// <summary>
    /// Serialize
    /// </summary>
    /// <param name="obj"></param>
    /// <returns></returns>
    public static string ToYaml(object? obj)
    {
        var result = string.Empty;
        if (obj == null)
        {
            return result;
        }
        var serializer = new SerializerBuilder()
                .WithNamingConvention(HyphenatedNamingConvention.Instance)
                .Build();

        try
        {
            result = serializer.Serialize(obj);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        return result;
    }

    public static string? PreprocessYaml(string str)
    {
        try
        {
            var mergingParser = new MergingParser(new Parser(new StringReader(str)));
            var obj = new DeserializerBuilder().Build().Deserialize(mergingParser);
            return ToYaml(obj);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return null;
        }
    }

    public static YamlMappingNode? TryLoadSingleMapping(string? yamlText)
    {
        if (string.IsNullOrWhiteSpace(yamlText))
        {
            return null;
        }

        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(yamlText);
            stream.Load(reader);
            return stream.Documents.Count == 1
                ? stream.Documents[0].RootNode as YamlMappingNode
                : null;
        }
        catch
        {
            return null;
        }
    }

    [GeneratedRegex(@"^(?:~|null|Null|NULL|<<|=|true|True|TRUE|false|False|FALSE|y|Y|yes|Yes|YES|n|N|no|No|NO|on|On|ON|off|Off|OFF)$")]
    private static partial Regex YamlNullOrBoolRegex();

    [GeneratedRegex(@"^(?:[-+]?[0-9][0-9_]*|[-+]?0x_*[0-9a-fA-F][0-9a-fA-F_]*|[-+]?0o_*[0-7][0-7_]*|[-+]?0b_*[01][01_]*|[-+]?[1-9][0-9_]*(?::[0-5]?[0-9])+)$")]
    private static partial Regex YamlIntRegex();

    [GeneratedRegex(@"^(?:[-+]?(?:[0-9][0-9_]*\.[0-9_]*|\.[0-9][0-9_]*)(?:[eE][-+]?[0-9][0-9_]*)?|[-+]?[0-9][0-9_]*[eE][-+]?[0-9][0-9_]*|[-+]?[0-9][0-9_]*(?::[0-5]?[0-9])+\.[0-9_]*|[-+]?\.(?:inf|Inf|INF)|\.(?:nan|NaN|NAN))$")]
    private static partial Regex YamlFloatRegex();

    [GeneratedRegex(@"^(?:[0-9]{4}-[0-9]{2}-[0-9]{2}|[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:[Tt]|[ \t]+)[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]*)?(?:[ \t]*(?:Z|[-+][0-9]{1,2}(?::[0-9]{2})?))?)$")]
    private static partial Regex YamlTimestampRegex();

    [GeneratedRegex(@"^[1-9][0-9]{0,4}$")]
    private static partial Regex CanonicalPortRegex();

    public static bool TryGetMappingChild(YamlMappingNode map, string key, out YamlNode? child)
    {
        child = null;
        var matched = false;
        foreach (var kv in map.Children)
        {
            if (kv.Key is YamlScalarNode ks
                && IsTrueStringScalar(ks)
                && string.Equals(ks.Value, key, StringComparison.Ordinal))
            {
                if (matched)
                {
                    child = null;
                    return false;
                }
                child = kv.Value;
                matched = true;
            }
        }

        return matched;
    }

    public static bool IsTrueStringScalar(YamlScalarNode? scalar)
    {
        if (scalar?.Value == null || string.IsNullOrWhiteSpace(scalar.Value))
        {
            return false;
        }

        if (!scalar.Tag.IsEmpty)
        {
            return string.Equals(scalar.Tag.Value, "tag:yaml.org,2002:str", StringComparison.Ordinal)
                || string.Equals(scalar.Tag.Value, "!!str", StringComparison.Ordinal);
        }

        if (scalar.Style is ScalarStyle.SingleQuoted
            or ScalarStyle.DoubleQuoted
            or ScalarStyle.Literal
            or ScalarStyle.Folded)
        {
            return true;
        }

        var v = scalar.Value;
        return !YamlNullOrBoolRegex().IsMatch(v)
            && !YamlIntRegex().IsMatch(v)
            && !YamlFloatRegex().IsMatch(v)
            && !YamlTimestampRegex().IsMatch(v);
    }

    public static bool TryGetTrueString(YamlMappingNode map, string key, out string value)
    {
        if (TryGetMappingChild(map, key, out var child)
            && child is YamlScalarNode scalar
            && IsTrueStringScalar(scalar))
        {
            value = scalar.Value!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    public static bool TryGetValidPort(YamlMappingNode map, string key)
    {
        if (!TryGetMappingChild(map, key, out var child)
            || child is not YamlScalarNode scalar
            || scalar.Value == null
            || scalar.Style != ScalarStyle.Plain)
        {
            return false;
        }

        if (!scalar.Tag.IsEmpty
            && !string.Equals(scalar.Tag.Value, "tag:yaml.org,2002:int", StringComparison.Ordinal)
            && !string.Equals(scalar.Tag.Value, "!!int", StringComparison.Ordinal))
        {
            return false;
        }

        return CanonicalPortRegex().IsMatch(scalar.Value)
            && int.TryParse(scalar.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port is >= 1 and <= 65535;
    }

    #endregion YAML
}
