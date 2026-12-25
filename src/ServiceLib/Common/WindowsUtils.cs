using Microsoft.Win32;

namespace ServiceLib.Common;

[SupportedOSPlatform("windows")]
internal static class WindowsUtils
{
    private static readonly string _tag = "WindowsUtils";

    public static string? RegReadValue(string path, string name, string def)
    {
        RegistryKey? regKey = null;
        try
        {
            regKey = Registry.CurrentUser.OpenSubKey(path, false);
            var value = regKey?.GetValue(name) as string;
            return value.IsNullOrEmpty() ? def : value;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        finally
        {
            regKey?.Close();
        }
        return def;
    }

    public static bool TryReadCurrentInternetSettings(
        out int proxyEnable,
        out string proxyServer,
        out string proxyOverride,
        out string autoConfigUrl)
    {
        proxyEnable = 0;
        proxyServer = string.Empty;
        proxyOverride = string.Empty;
        autoConfigUrl = string.Empty;

        const string internetSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        RegistryKey? regKey = null;
        try
        {
            regKey = Registry.CurrentUser.OpenSubKey(internetSettingsPath, false);
            if (regKey == null)
            {
                return false;
            }

            var rawEnable = regKey.GetValue("ProxyEnable");
            proxyEnable = rawEnable switch
            {
                int i => i,
                byte[] b when b.Length >= 4 => BitConverter.ToInt32(b, 0),
                byte[] b when b.Length > 0 => b[0],
                IConvertible c => Convert.ToInt32(c),
                _ => 0,
            };

            proxyServer = (regKey.GetValue("ProxyServer")?.ToString() ?? string.Empty).Trim();
            proxyOverride = (regKey.GetValue("ProxyOverride")?.ToString() ?? string.Empty).Trim();
            autoConfigUrl = (regKey.GetValue("AutoConfigURL")?.ToString() ?? string.Empty).Trim();
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return false;
        }
        finally
        {
            regKey?.Close();
        }
    }

    public static bool TryRegWriteValue(string path, string name, object value)
    {
        RegistryKey? regKey = null;
        try
        {
            regKey = Registry.CurrentUser.CreateSubKey(path);
            if (regKey == null)
            {
                return false;
            }

            if (value is string s && string.IsNullOrEmpty(s))
            {
                regKey.DeleteValue(name, false);
            }
            else if (value.ToString().IsNullOrEmpty())
            {
                regKey.DeleteValue(name, false);
            }
            else
            {
                regKey.SetValue(name, value);
            }

            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return false;
        }
        finally
        {
            regKey?.Close();
        }
    }

    public static void RegWriteValue(string path, string name, object value)
    {
        _ = TryRegWriteValue(path, name, value);
    }

    public static async Task RemoveTunDevice()
    {
        var tunNameList = new List<string> { "wintunsingbox_tun", "xray_tun" };
        foreach (var tunName in tunNameList)
        {
            try
            {
                var sum = MD5.HashData(Encoding.UTF8.GetBytes(tunName));
                var guid = new Guid(sum);
                var pnpUtilPath = @"C:\Windows\System32\pnputil.exe";
                var arg = $$""" /remove-device  "SWD\Wintun\{{{guid}}}" """;

                // Try to remove the device
                _ = await Utils.GetCliWrapOutput(pnpUtilPath, arg);
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
            }
        }
    }
}
