using static ServiceLib.Handler.SysProxy.ProxySettingWindows.InternetConnectionOption;

namespace ServiceLib.Handler.SysProxy;

[SupportedOSPlatform("windows")]
public static class ProxySettingWindows
{
    public static bool TryQueryLanProxy(out EffectiveSysProxyState state)
    {
        state = new EffectiveSysProxyState(false, string.Empty, string.Empty, string.Empty);
        var options = new InternetConnectionOption[4];
        options[0].m_Option = PerConnOption.INTERNET_PER_CONN_FLAGS;
        options[1].m_Option = PerConnOption.INTERNET_PER_CONN_PROXY_SERVER;
        options[2].m_Option = PerConnOption.INTERNET_PER_CONN_PROXY_BYPASS;
        options[3].m_Option = PerConnOption.INTERNET_PER_CONN_AUTOCONFIG_URL;

        var optSize = Marshal.SizeOf<InternetConnectionOption>();
        var optionsPtr = Marshal.AllocCoTaskMem(optSize * options.Length);
        var ipcoListPtr = nint.Zero;
        var queried = false;
        try
        {
            for (var i = 0; i < options.Length; i++)
            {
                var optPtr = nint.Add(optionsPtr, i * optSize);
                Marshal.StructureToPtr(options[i], optPtr, false);
            }

            var list = new InternetPerConnOptionList
            {
                dwSize = Marshal.SizeOf<InternetPerConnOptionList>(),
                szConnection = nint.Zero,
                dwOptionCount = options.Length,
                dwOptionError = 0,
                options = optionsPtr,
            };

            ipcoListPtr = Marshal.AllocCoTaskMem(list.dwSize);
            Marshal.StructureToPtr(list, ipcoListPtr, false);

            var bufSize = list.dwSize;
            queried = NativeMethods.InternetQueryOption(
                nint.Zero,
                InternetOption.INTERNET_OPTION_PER_CONNECTION_OPTION,
                ipcoListPtr,
                ref bufSize);

            if (queried)
            {
                var flags = 0;
                var proxyServer = string.Empty;
                var proxyOverride = string.Empty;
                var autoConfigUrl = string.Empty;

                for (var i = 0; i < options.Length; i++)
                {
                    var optPtr = nint.Add(optionsPtr, i * optSize);
                    var returned = Marshal.PtrToStructure<InternetConnectionOption>(optPtr);
                    switch (i)
                    {
                        case 0:
                            flags = returned.m_Value.m_Int;
                            break;
                        case 1:
                            if (returned.m_Value.m_StringPtr != nint.Zero)
                            {
                                proxyServer = (Marshal.PtrToStringAuto(returned.m_Value.m_StringPtr) ?? string.Empty).Trim();
                                _ = NativeMethods.GlobalFree(returned.m_Value.m_StringPtr);
                            }
                            break;
                        case 2:
                            if (returned.m_Value.m_StringPtr != nint.Zero)
                            {
                                proxyOverride = (Marshal.PtrToStringAuto(returned.m_Value.m_StringPtr) ?? string.Empty).Trim();
                                _ = NativeMethods.GlobalFree(returned.m_Value.m_StringPtr);
                            }
                            break;
                        case 3:
                            if (returned.m_Value.m_StringPtr != nint.Zero)
                            {
                                autoConfigUrl = (Marshal.PtrToStringAuto(returned.m_Value.m_StringPtr) ?? string.Empty).Trim();
                                _ = NativeMethods.GlobalFree(returned.m_Value.m_StringPtr);
                            }
                            break;
                    }
                }

                var proxyEnabled = (flags & (int)PerConnFlags.PROXY_TYPE_PROXY) != 0;
                var pacEnabled = (flags & (int)PerConnFlags.PROXY_TYPE_AUTO_PROXY_URL) != 0;
                state = new EffectiveSysProxyState(
                    proxyEnabled,
                    proxyServer,
                    proxyOverride,
                    pacEnabled ? autoConfigUrl : string.Empty,
                    (flags & (int)PerConnFlags.PROXY_TYPE_AUTO_DETECT) != 0);
                return true;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ProxySettingWindows.Query", ex);
        }
        finally
        {
            if (ipcoListPtr != nint.Zero)
            {
                Marshal.FreeCoTaskMem(ipcoListPtr);
            }
            if (optionsPtr != nint.Zero)
            {
                Marshal.FreeCoTaskMem(optionsPtr);
            }
        }

        return false;
    }

    internal static bool EqualsTrimmedIgnoreCase(string? left, string? right)
    {
        return string.Equals(
            (left ?? string.Empty).Trim(),
            (right ?? string.Empty).Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    // set to use no proxy
    /// </summary>
    /// <exception cref="ApplicationException">Error message with win32 error code</exception>
    public static bool UnsetProxy(bool restoreAutoDetect = false)
    {
        return SetProxy(null, null, 1, restoreAutoDetect);
    }

    /// <summary>
    /// Set system proxy settings
    /// </summary>
    /// <param name="strProxy"> proxy address</param>
    /// <param name="exceptions">exception addresses that do not use proxy</param>
    /// <param name="type">type of proxy defined in PerConnFlags
    ///     PROXY_TYPE_DIRECT           = 0x00000001, // direct connection (no proxy)
    ///     PROXY_TYPE_PROXY            = 0x00000002, // via named proxy
    ///     PROXY_TYPE_AUTO_PROXY_URL   = 0x00000004, // autoproxy script URL
    ///     PROXY_TYPE_AUTO_DETECT      = 0x00000008  // use autoproxy detection
    /// </param>
    /// <exception cref="ApplicationException">Error message with win32 error code</exception>
    /// <returns>true: one of connection is successfully updated proxy settings</returns>
    public static bool SetProxy(string? strProxy, string? exceptions, int type, bool restoreAutoDetect = false)
    {
        bool lanApplied;
        try
        {
            // set proxy for LAN
            lanApplied = SetLanProxy(strProxy, exceptions, type, restoreAutoDetect);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ProxySettingWindows.LAN", ex);
            return false;
        }

        if (!lanApplied)
        {
            return false;
        }

        if (!TryQueryLanProxy(out var actual))
        {
            return false;
        }

        return type switch
        {
            1 => !actual.ProxyEnabled && string.IsNullOrEmpty(actual.AutoConfigUrl),
            2 => actual.ProxyEnabled
                && string.IsNullOrEmpty(actual.AutoConfigUrl)
                && EqualsTrimmedIgnoreCase(actual.ProxyServer, strProxy)
                && EqualsTrimmedIgnoreCase(actual.ProxyOverride, exceptions),
            4 => !actual.ProxyEnabled && EqualsTrimmedIgnoreCase(actual.AutoConfigUrl, strProxy),
            _ => false,
        };
    }

    private static bool SetLanProxy(string? strProxy, string? exceptions, int type, bool restoreAutoDetect)
    {
        var list = new InternetPerConnOptionList();

        var optionCount = 1;
        if (type == 1) // No proxy
        {
            optionCount = 1;
        }
        else if (type is 2 or 4) // named proxy or autoproxy script URL
        {
            optionCount = type == 2 ? 3 : 2;
        }

        var m_Int = (int)PerConnFlags.PROXY_TYPE_DIRECT;
        if (restoreAutoDetect) m_Int |= (int)PerConnFlags.PROXY_TYPE_AUTO_DETECT;
        var m_Option = PerConnOption.INTERNET_PER_CONN_FLAGS;
        if (type == 2) // named proxy
        {
            m_Int = (int)(PerConnFlags.PROXY_TYPE_DIRECT | PerConnFlags.PROXY_TYPE_PROXY);
            m_Option = PerConnOption.INTERNET_PER_CONN_PROXY_SERVER;
        }
        else if (type == 4) // autoproxy script url
        {
            m_Int = (int)(PerConnFlags.PROXY_TYPE_DIRECT | PerConnFlags.PROXY_TYPE_AUTO_PROXY_URL);
            m_Option = PerConnOption.INTERNET_PER_CONN_AUTOCONFIG_URL;
        }

        var options = new InternetConnectionOption[optionCount];
        // USE a proxy server ...
        options[0].m_Option = PerConnOption.INTERNET_PER_CONN_FLAGS;
        options[0].m_Value.m_Int = m_Int;
        // use THIS proxy server
        if (optionCount > 1)
        {
            options[1].m_Option = m_Option;
            options[1].m_Value.m_StringPtr = Marshal.StringToHGlobalAuto(strProxy); // !! remember to deallocate memory 1
                                                                                    // except for these addresses ...
            if (optionCount > 2)
            {
                options[2].m_Option = PerConnOption.INTERNET_PER_CONN_PROXY_BYPASS;
                options[2].m_Value.m_StringPtr = Marshal.StringToHGlobalAuto(exceptions); // !! remember to deallocate memory 2
            }
        }

        // default stuff
        list.dwSize = Marshal.SizeOf(list);
        list.szConnection = nint.Zero; // Only the LAN entry was inspected.
        list.dwOptionCount = options.Length;
        list.dwOptionError = 0;

        var optSize = Marshal.SizeOf(typeof(InternetConnectionOption));
        // make a pointer out of all that ...
        var optionsPtr = Marshal.AllocCoTaskMem(optSize * options.Length); // !! remember to deallocate memory 4
                                                                           // copy the array over into that spot in memory ...
        for (var i = 0; i < options.Length; ++i)
        {
            if (Environment.Is64BitOperatingSystem)
            {
                var opt = new nint(optionsPtr.ToInt64() + (i * optSize));
                Marshal.StructureToPtr(options[i], opt, false);
            }
            else
            {
                var opt = new nint(optionsPtr.ToInt32() + (i * optSize));
                Marshal.StructureToPtr(options[i], opt, false);
            }
        }

        list.options = optionsPtr;

        // and then make a pointer out of the whole list
        var ipcoListPtr = Marshal.AllocCoTaskMem(list.dwSize); // !! remember to deallocate memory 5
        Marshal.StructureToPtr(list, ipcoListPtr, false);

        // and finally, call the API method!
        var isSuccess = NativeMethods.InternetSetOption(nint.Zero,
           InternetOption.INTERNET_OPTION_PER_CONNECTION_OPTION,
           ipcoListPtr, list.dwSize);
        var returnvalue = 0; // ERROR_SUCCESS
        if (!isSuccess)
        {  // get the error codes, they might be helpful
            returnvalue = Marshal.GetLastPInvokeError();
        }
        else
        {
            // Notify the system that the registry settings have been changed and cause them to be refreshed
            _ = NativeMethods.InternetSetOption(nint.Zero, InternetOption.INTERNET_OPTION_SETTINGS_CHANGED, nint.Zero, 0);
            _ = NativeMethods.InternetSetOption(nint.Zero, InternetOption.INTERNET_OPTION_REFRESH, nint.Zero, 0);
        }

        // FREE the data ASAP
        if (optionCount > 1)
        {
            Marshal.FreeHGlobal(options[1].m_Value.m_StringPtr); // release mem 1
            if (optionCount > 2)
            {
                Marshal.FreeHGlobal(options[2].m_Value.m_StringPtr); // release mem 2
            }
        }
        Marshal.FreeCoTaskMem(optionsPtr); // release mem 4
        Marshal.FreeCoTaskMem(ipcoListPtr); // release mem 5
        if (returnvalue != 0)
        {
            // throw the error codes, they might be helpful
            throw new ApplicationException($"Set Internet Proxy failed with error code: {returnvalue}");
        }

        return true;
    }

    #region WinInet structures

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    public struct InternetPerConnOptionList
    {
        public int dwSize;               // size of the INTERNET_PER_CONN_OPTION_LIST struct
        public nint szConnection;         // connection name to set/query options
        public int dwOptionCount;        // number of options to set/query
        public int dwOptionError;           // on error, which option failed

        //[MarshalAs(UnmanagedType.)]
        public nint options;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    public struct InternetConnectionOption
    {
        private static readonly int Size;
        public PerConnOption m_Option;
        public InternetConnectionOptionValue m_Value;

        static InternetConnectionOption()
        {
            Size = Marshal.SizeOf(typeof(InternetConnectionOption));
        }

        // Nested Types
        [StructLayout(LayoutKind.Explicit)]
        public struct InternetConnectionOptionValue
        {
            // Fields
            [FieldOffset(0)]
            public System.Runtime.InteropServices.ComTypes.FILETIME m_FileTime;

            [FieldOffset(0)]
            public int m_Int;

            [FieldOffset(0)]
            public nint m_StringPtr;
        }

    }

    #endregion WinInet structures

    #region WinInet enums

    //
    // options manifests for Internet{Query|Set}Option
    //
    public enum InternetOption : uint
    {
        INTERNET_OPTION_PER_CONNECTION_OPTION = 75,
        INTERNET_OPTION_REFRESH = 37,
        INTERNET_OPTION_SETTINGS_CHANGED = 39
    }

    //
    // Options used in INTERNET_PER_CONN_OPTON struct
    //
    public enum PerConnOption
    {
        INTERNET_PER_CONN_FLAGS = 1, // Sets or retrieves the connection type. The Value member will contain one or more of the values from PerConnFlags
        INTERNET_PER_CONN_PROXY_SERVER = 2, // Sets or retrieves a string containing the proxy servers.
        INTERNET_PER_CONN_PROXY_BYPASS = 3, // Sets or retrieves a string containing the URLs that do not use the proxy server.
        INTERNET_PER_CONN_AUTOCONFIG_URL = 4//, // Sets or retrieves a string containing the URL to the automatic configuration script.
    }

    //
    // PER_CONN_FLAGS
    //
    [Flags]
    public enum PerConnFlags
    {
        PROXY_TYPE_DIRECT = 0x00000001,  // direct to net
        PROXY_TYPE_PROXY = 0x00000002,  // via named proxy
        PROXY_TYPE_AUTO_PROXY_URL = 0x00000004,  // autoproxy URL
        PROXY_TYPE_AUTO_DETECT = 0x00000008   // use autoproxy detection
    }

    #endregion WinInet enums

    internal static class NativeMethods
    {
        [DllImport("WinInet.dll", SetLastError = true, CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool InternetSetOption(nint hInternet, InternetOption dwOption, nint lpBuffer, int dwBufferLength);

        [DllImport("WinInet.dll", SetLastError = true, CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool InternetQueryOption(nint hInternet, InternetOption dwOption, nint lpBuffer, ref int lpdwBufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern nint GlobalFree(nint hMem);

    }
}
