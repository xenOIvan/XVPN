namespace XVPN.Core;

public static class LinuxTunSetup
{
    private const string Helper = "/usr/local/libexec/xvpn-tun";

    public static string? Error()
    {
        if (!OperatingSystem.IsLinux()) return null;
        if (!File.Exists("/dev/net/tun")) return "TUN unavailable. Enable /dev/net/tun on this system.";
        if (!File.Exists("/usr/sbin/ip") || !File.Exists("/usr/bin/pkexec"))
            return "Install iproute2 and pkexec, then try Tunnel Entire System again.";
        if (!File.Exists(Helper) || (File.GetUnixFileMode(Helper) & UnixFileMode.OtherExecute) == 0)
            return "Install the TUN helper from your XVPN folder. See Settings → Network.";
        return null;
    }

    // Check the actual descriptor held by our core, not just the existence of a device with this name.
    public static bool IsAttached(int? pid)
    {
        if (pid is not > 0 || !Directory.Exists("/sys/class/net/xvpn0")) return false;
        try
        {
            foreach (var fd in Directory.EnumerateFiles($"/proc/{pid}/fd"))
            {
                if (new FileInfo(fd).LinkTarget != "/dev/net/tun") continue;
                var info = $"/proc/{pid}/fdinfo/{Path.GetFileName(fd)}";
                if (File.ReadLines(info).Any(line => line.StartsWith("iff:", StringComparison.Ordinal)
                    && line[4..].Trim() == "xvpn0")) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }
}
