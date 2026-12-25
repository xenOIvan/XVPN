using System.IO;
using XVPN.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace XVPN.App;

internal sealed class TrayIconManager : IDisposable
{
    private readonly Drawing.Icon _cleanupIcon;
    private readonly Drawing.Icon _connectedIcon;
    private readonly Drawing.Icon _connectingIcon;
    private readonly Drawing.Icon _disconnectedIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _openItem;
    private readonly Forms.ToolStripMenuItem _powerItem;
    private readonly Forms.ToolStripMenuItem _tunItem;
    private readonly Forms.ToolStripMenuItem _sysProxyItem;
    private readonly Forms.ToolStripMenuItem _quitItem;
    private readonly Forms.NotifyIcon _notifyIcon;

    private readonly Action<string, Exception>? _onActionError;
    private bool _isConnected;
    private bool _isConnecting;
    private bool _tunEnabled;
    private bool _sysProxyEnabled;
    private bool _disposed;

    public TrayIconManager(
        Action onToggleWindow,
        Action onOpenWindow,
        Func<bool, Task> onTogglePowerAsync,
        Func<bool, Task> onToggleTunAsync,
        Func<bool, Task> onToggleSysProxyAsync,
        Func<Task> onQuitAsync,
        Action<string, Exception>? onActionError = null)
    {
        _onActionError = onActionError;
        _connectedIcon = LoadIcon("Connected");
        _connectingIcon = LoadIcon("Connecting");
        _disconnectedIcon = LoadIcon("Disconnected");
        _cleanupIcon = LoadIcon("Cleanup");

        _menu = new Forms.ContextMenuStrip();
        _openItem = new Forms.ToolStripMenuItem("Open XVPN")
        {
            Font = new Drawing.Font(_menu.Font, Drawing.FontStyle.Bold),
        };
        _openItem.Click += (_, _) => onOpenWindow();

        _powerItem = new Forms.ToolStripMenuItem("Connect");
        _powerItem.Click += (_, _) => _ = ExecuteMenuActionAsync("Power toggle", () => onTogglePowerAsync(_isConnected || _isConnecting));

        _tunItem = new Forms.ToolStripMenuItem("Tunnel Entire System")
        {
            CheckOnClick = false,
        };
        _tunItem.Click += (_, _) => _ = ExecuteMenuActionAsync("Tunnel Entire System", () => onToggleTunAsync(!_tunEnabled));

        _sysProxyItem = new Forms.ToolStripMenuItem("System Proxy")
        {
            CheckOnClick = false,
        };
        _sysProxyItem.Click += (_, _) => _ = ExecuteMenuActionAsync("System Proxy", () => onToggleSysProxyAsync(!_sysProxyEnabled));

        _quitItem = new Forms.ToolStripMenuItem("Quit XVPN");
        _quitItem.Click += (_, _) => _ = ExecuteMenuActionAsync("Quit XVPN", onQuitAsync);

        _menu.Items.Add(_openItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(_powerItem);
        _menu.Items.Add(_tunItem);
        _menu.Items.Add(_sysProxyItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(_quitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _disconnectedIcon,
            Text = "XVPN · Disconnected",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                onToggleWindow();
            }
        };
    }

    public void UpdateState(
        bool connected,
        bool connecting,
        bool cleanupPending,
        bool tunEnabled,
        bool sysProxyEnabled,
        string? activeServerName)
    {
        if (_disposed)
        {
            return;
        }

        _isConnected = connected || cleanupPending;
        _isConnecting = connecting;
        _tunEnabled = tunEnabled;
        _sysProxyEnabled = sysProxyEnabled;

        var icon = cleanupPending ? _cleanupIcon : connecting ? _connectingIcon
            : connected ? _connectedIcon : _disconnectedIcon;
        if (_notifyIcon.Icon != icon) _notifyIcon.Icon = icon;

        _powerItem.Text = cleanupPending ? "Retry disconnect" : connecting
            ? "Cancel Connecting"
            : (connected ? "Disconnect" : "Connect");
        _tunItem.Checked = tunEnabled;
        _sysProxyItem.Checked = sysProxyEnabled;

        var tooltip = cleanupPending ? "XVPN · Cleanup incomplete" : connecting
            ? "XVPN · Connecting..."
            : (connected
                ? (string.IsNullOrWhiteSpace(activeServerName) ? "XVPN · Connected" : $"XVPN · Connected · {XvpnDiagnosticsFormatter.RedactError(activeServerName)}")
                : "XVPN · Disconnected");
        _notifyIcon.Text = XvpnDiagnosticsFormatter.TruncateTrayTooltip(tooltip);
    }

    public void ShowNotification(string title, string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Warning)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.ShowBalloonTip(
                4000,
                XvpnDiagnosticsFormatter.TruncateTrayTooltip(title, 63),
                XvpnDiagnosticsFormatter.TruncateTrayTooltip(XvpnDiagnosticsFormatter.RedactError(message), 255),
                icon);
        }
        catch { }
    }

    private async Task ExecuteMenuActionAsync(string actionName, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ShowNotification("XVPN", $"{actionName} failed: {ex.Message}", Forms.ToolTipIcon.Error);
            _onActionError?.Invoke(actionName, ex);
        }
    }

    internal static Drawing.Icon LoadIcon(string name)
    {
        using var stream = typeof(TrayIconManager).Assembly.GetManifestResourceStream($"XVPN.Tray.{name}.ico")
            ?? throw new FileNotFoundException($"Missing XVPN tray icon: {name}");
        using var icon = new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        return (Drawing.Icon)icon.Clone();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch { }

        try
        {
            _openItem.Font?.Dispose();
        }
        catch { }

        try { _menu.Dispose(); } catch { }
        try { _cleanupIcon.Dispose(); } catch { }
        try { _connectedIcon.Dispose(); } catch { }
        try { _connectingIcon.Dispose(); } catch { }
        try { _disconnectedIcon.Dispose(); } catch { }
    }
}
