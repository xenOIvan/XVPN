using ServiceLib.Common;

namespace XVPN.Core;

// A one-use flag outside the configuration backup. Never infer intent from a selected server.
public sealed class XvpnResumeState(string runtimeDir, string userSid)
{
    private readonly string _path = Path.Combine(runtimeDir, $"xvpn-resume-{userSid}.flag");

    public bool Consume()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.None,
                bufferSize: 1, FileOptions.DeleteOnClose);
            return file.Length == 1 && file.ReadByte() == 1;
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logging.SaveLog(nameof(XvpnResumeState), ex);
            return false;
        }
    }

    public void RecordExit(bool wasConnected, bool cleanExit)
    {
        try
        {
            if (wasConnected && cleanExit)
            {
                using var file = new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.WriteByte(1);
            }
            else File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logging.SaveLog(nameof(XvpnResumeState), ex);
        }
    }

    public static string? Target(XvpnSnapshot snapshot, bool resume, bool restoring) =>
        resume && !restoring && !snapshot.LegacyDetected && !snapshot.CleanupPending &&
        !snapshot.Connected && !snapshot.Connecting ? snapshot.BestIndexId : null;
}
