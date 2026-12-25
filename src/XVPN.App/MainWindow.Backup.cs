using System.IO;
using System.Security.Cryptography;
using System.Windows;
using XVPN.Core;

namespace XVPN.App;

public partial class MainWindow
{
    private bool _backupBusy;
    private const string BackupFilter = "XVPN configuration (*.xvpn)|*.xvpn";
    private const string PendingRestore = "xvpn-pending-restore.bin";
    private const long FileLimit = 96 * 1024 * 1024;

    private static byte[] ReadProtected(string path, bool pending)
    {
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > FileLimit) throw new InvalidDataException();
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return ProtectedData.Unprotect(bytes, Entropy(pending), DataProtectionScope.CurrentUser);
    }

    // Distinct purposes keep an exported file from doubling as a queued restore.
    private static byte[] Entropy(bool pending) =>
        pending ? "XVPN-confirmed-restore-v1"u8.ToArray() : "XVPN-backup-v1"u8.ToArray();

    private static void WriteProtected(string path, byte[] payload, bool pending)
    {
        var encrypted = ProtectedData.Protect(payload, Entropy(pending), DataProtectionScope.CurrentUser);
        if (encrypted.Length > FileLimit) throw new InvalidDataException();
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: !pending);
        }
        finally { File.Delete(temp); }
    }

    private async Task SaveConfigurationAsync()
    {
        if (_backupBusy) return;
        _backupBusy = true;
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save XVPN configuration for this Windows account",
                Filter = BackupFilter,
                DefaultExt = ".xvpn",
                FileName = $"XVPN-{DateTime.Now:yyyyMMdd-HHmmss}.xvpn",
                OverwritePrompt = true
            };
            if (dialog.ShowDialog(this) != true) return;
            if (!dialog.FileName.EndsWith(".xvpn", StringComparison.OrdinalIgnoreCase))
            {
                PushToast("Choose a filename ending in .xvpn.", "warn");
                return;
            }
            SavePlacement();
            var data = await _controller.CaptureBackupAsync();
            if (data == null)
            {
                PushToast("Wait for the connection change or test to finish, then save again.", "warn");
                return;
            }
            await Task.Run(() => WriteProtected(dialog.FileName, data, pending: false));
            PushToast("Backup saved. Restore it with this Windows account on this PC.", "ok");
        }
        catch
        {
            PushToast("Backup failed. Check your configuration, folder permissions and free space.", "error");
        }
        finally { _backupBusy = false; }
    }

    private async Task LoadConfigurationAsync()
    {
        if (_backupBusy) return;
        _backupBusy = true;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Load XVPN configuration", Filter = BackupFilter, CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true) return;
            var (payload, preview) = await Task.Run(() =>
            {
                var data = ReadProtected(dialog.FileName, pending: false);
                return (data, XvpnBackup.Inspect(_runtimeDir, data));
            });

            var confirm = System.Windows.MessageBox.Show(this,
                $"Replace your current setup with this backup?\n\n" +
                $"{preview.Servers} servers\n{preview.Subscriptions} subscriptions\n" +
                $"{preview.RoutingProfiles} routing profiles\n{preview.Overrides} domain overrides\n\n" +
                "This replaces settings and favorites. Automatic testing stays off until you enable it. XVPN will close now. " +
                "Open it again to apply the backup and stay disconnected.",
                "Restore XVPN configuration", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;

            var path = Path.Combine(_runtimeDir, PendingRestore);
            if (!_controller.TryQueueRestore(() => WriteProtected(path, payload, pending: true)))
            {
                PushToast("Disconnect and wait for any test or import to finish before restoring.", "warn");
                return;
            }
            await _quitAsync();
        }
        catch
        {
            PushToast("Could not load this file. Use a valid XVPN backup made by this Windows account on this PC.", "error");
        }
        finally { _backupBusy = false; }
    }

    // Called with the single-instance mutex held, before SQLite or the proxy core starts.
    internal static bool ApplyPendingRestore(string runtime)
    {
        var path = Path.Combine(runtime, PendingRestore);
        if (!File.Exists(path)) return false;
        try
        {
            var data = ReadProtected(path, pending: true);
            XvpnBackup.Inspect(runtime, data, install: true);
            return true;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
