using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ServiceLib.Enums;
using ServiceLib.Handler;
using ServiceLib.Manager;

namespace XVPN.Core;

public sealed partial class XvpnController
{
    // ServiceLib derives additional listener ports from the base port.
    public const int MaxLocalPort = IPEndPoint.MaxPort - (int)EInboundProtocol.speedtest;
    private volatile XvpnTestOptions _testOptions = new();
    public XvpnTestOptions TestOptions => _testOptions;

    private static string TestOptionsPath(string runtimeDir) =>
        Path.Combine(runtimeDir, "guiConfigs", "xvpn-tests.json");

    internal static async Task<XvpnTestOptions> LoadTestOptionsAsync(string runtimeDir)
    {
        try
        {
            var file = new FileInfo(TestOptionsPath(runtimeDir));
            if (!file.Exists || file.Length > 4096) return new();
            var json = await File.ReadAllTextAsync(file.FullName).ConfigureAwait(false);
            var options = JsonSerializer.Deserialize<XvpnTestOptions>(json, XvpnJson.CamelCase);
            return options is { IsValid: true } ? options : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public async Task SetTestOptionsAsync(XvpnTestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsValid) throw new ArgumentOutOfRangeException(nameof(options));

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_shuttingDown || _testOptions == options) return;
            var path = TestOptionsPath(_runtimeDir);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            try
            {
                var json = JsonSerializer.Serialize(options, XvpnJson.CamelCase);
                await File.WriteAllTextAsync(temp, json).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Notify("Failed to save test settings. Check the configuration folder and retry.");
                return;
            }
            lock (_jobLock)
            {
                var previous = _testOptions;
                _testOptions = options;
                if (_autoTimer != null && previous.Interval != options.Interval)
                    ScheduleTests();
            }
        }
        finally
        {
            _lifecycleLock.Release();
            if (!_shuttingDown) await EmitSnapshotAsync().ConfigureAwait(false);
        }
    }

    public async Task SetLocalPortAsync(int port)
    {
        if (port is < 1 or > MaxLocalPort) throw new ArgumentOutOfRangeException(nameof(port));
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_shuttingDown || port == GetLocalProxyPort()) return;
            if (_connected || _connecting || CleanupPending)
            {
                Notify("Disconnect before changing the local proxy port.");
                return;
            }
            if (!await _profileWrites.WaitAsync(0).ConfigureAwait(false))
            {
                Notify("Profiles are being updated. Retry the port change after the update.");
                return;
            }
            try
            {
                var inbound = _config.Inbound?.FirstOrDefault(i => i.Protocol == nameof(EInboundProtocol.socks));
                if (inbound == null)
                {
                    Notify("Failed to change port. The local proxy configuration is missing.");
                    return;
                }
                var listeners = new List<int> { port };
                if (inbound.SecondLocalPortEnabled) listeners.Add(port + (int)EInboundProtocol.socks2);
                if (inbound.AllowLANConn && inbound.NewPort4LAN) listeners.Add(port + (int)EInboundProtocol.socks3);
                foreach (var listener in listeners)
                {
                    if (PortAvailable(listener, inbound.UdpEnabled)) continue;
                    Notify($"Port {listener} is in use or unavailable. Choose a different local proxy port.");
                    return;
                }
                var previous = inbound.LocalPort;
                inbound.LocalPort = port;
                if (await ConfigHandler.SaveConfig(_config).ConfigureAwait(false) != 0)
                {
                    inbound.LocalPort = previous;
                    Notify("Failed to save the local proxy port. Check the configuration folder and retry.");
                }
            }
            finally { _profileWrites.Release(); }
        }
        finally
        {
            _lifecycleLock.Release();
            if (!_shuttingDown) await EmitSnapshotAsync().ConfigureAwait(false);
        }
    }

    private bool PortAvailable(int port, bool udp)
    {
        // The statistics API ports may have been allocated before disconnect.
        var app = AppManager.Instance;
        if (_config == app.Config && (port == app.StatePort || port == app.StatePort2)) return false;
        try
        {
            var endpoint = new IPEndPoint(IPAddress.Loopback, port);
            using var tcpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            tcpSocket.Bind(endpoint);
            if (udp)
            {
                using var udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
                udpSocket.Bind(endpoint);
            }
            return true;
        }
        catch (SocketException) { return false; }
    }
}
