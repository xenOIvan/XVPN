using ServiceLib.Handler;
using ServiceLib.Manager;

namespace XVPN.Core;

public sealed partial class XvpnController
{
    // Match the lock order used by profile deletion. Avoid queuing a restore
    // behind a connect, subscription refresh, or running test.
    public async Task<byte[]?> CaptureBackupAsync()
    {
        if (!_lifecycleLock.Wait(0)) return null;
        try
        {
            if (!_profileWrites.Wait(0)) return null;
            try
            {
                if (!CanBackUp(restore: false)) return null;
                if (await ConfigHandler.SaveConfig(_config).ConfigureAwait(false) != 0) throw new IOException();
                await SaveMetaAsync().ConfigureAwait(false);
                await ProfileExManager.Instance.SaveTo().ConfigureAwait(false);
                return await Task.Run(() => XvpnBackup.Capture(_runtimeDir)).ConfigureAwait(false);
            }
            finally { _profileWrites.Release(); }
        }
        finally { _lifecycleLock.Release(); }
    }

    private bool CanBackUp(bool restore)
    {
        lock (_jobLock)
            return !_shuttingDown && !_connecting && (!restore || !_connected) && !CleanupPending
                && !_jobActive && !_sourceEditInProgress && _retestsInProgress == 0;
    }

    public bool TryQueueRestore(Action queue)
    {
        if (!_lifecycleLock.Wait(0)) return false;
        try
        {
            if (!_profileWrites.Wait(0)) return false;
            try
            {
                lock (_jobLock)
                {
                    if (!CanBackUp(restore: true)) return false;
                    queue();
                    StopAutoBest();
                    return true;
                }
            }
            finally { _profileWrites.Release(); }
        }
        finally { _lifecycleLock.Release(); }
    }
}
