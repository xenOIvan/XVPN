using System.Text.Json;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Entities;
using SQLite;

namespace XVPN.Core;

public sealed record BackupSummary(int Servers, int Subscriptions, int RoutingProfiles, int Overrides);

/// <summary>Plaintext exists only in memory or a temporary, local SQLite snapshot.
/// The Windows host protects these bytes before writing any user-selected destination.</summary>
public static class XvpnBackup
{
    private const string Database = "guiNDB.db";
    private const string ConfigFile = "guiNConfig.json";
    private const string Placement = "window-position.json";
    private const int MaxBytes = 64 * 1024 * 1024;
    private static IReadOnlyList<string> OptionalFiles => ServiceLib.Security.SafeConfigPathPolicy.PreferenceFiles;
    private sealed record Archive(int Version, Dictionary<string, byte[]> Files);

    public static byte[] Capture(string runtime)
    {
        var root = Path.Combine(runtime, "guiConfigs");
        CheckDirectory(root);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var remaining = MaxBytes;
        void Include(string name, string file)
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint) || new FileInfo(file).Length > remaining)
                throw new InvalidDataException();
            var content = File.ReadAllBytes(file);
            remaining -= content.Length;
            if (remaining < 0) throw new InvalidDataException();
            files.Add(name, content);
        }

        // VACUUM INTO includes committed WAL pages without copying the journal or free pages.
        var database = Path.Combine(root, Database);
        if (File.GetAttributes(database).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var copy = Path.Combine(runtime, $"backup-{Guid.NewGuid():N}.db");
        try
        {
            using (var db = OpenDatabase(database))
                db.Execute("VACUUM INTO ?", copy);
            Include(Database, copy);
            Include(ConfigFile, Path.Combine(root, ConfigFile));
            foreach (var name in OptionalFiles)
            {
                var file = Path.Combine(root, name);
                if (File.Exists(file)) Include(name, file);
            }
            if (File.Exists(Path.Combine(runtime, Placement))) Include(Placement, Path.Combine(runtime, Placement));
            using var snapshot = OpenDatabase(copy);
            foreach (var name in CustomFiles(snapshot))
                Include(name, Path.Combine(root, name));
            Validate(snapshot, files);
            return JsonSerializer.SerializeToUtf8Bytes(new Archive(1, files));
        }
        finally
        {
            File.Delete(copy);
        }
    }

    private static SQLiteConnection OpenDatabase(string file)
    {
        var db = new SQLiteConnection(file, SQLiteOpenFlags.ReadOnly, storeDateTimeAsTicks: false);
        db.BusyTimeout = TimeSpan.FromSeconds(3);
        db.Execute("PRAGMA trusted_schema = OFF");
        return db;
    }

    private static HashSet<string> CustomFiles(SQLiteConnection db)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var custom = db.Query<ProfileItem>("SELECT Address FROM ProfileItem WHERE ConfigType IN (?, ?)",
            (int)EConfigType.Custom, (int)EConfigType.Outbound);
        foreach (var server in custom)
        {
            var name = server.Address;
            if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || name != Path.GetFileName(name)
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || Path.GetExtension(name).ToLowerInvariant() is not (".json" or ".yaml" or ".yml")
                || name.Equals(ConfigFile, StringComparison.OrdinalIgnoreCase)
                || name.Equals(Placement, StringComparison.OrdinalIgnoreCase)
                || OptionalFiles.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException();
            names.Add(name);
        }
        return names;
    }

    private static BackupSummary Validate(SQLiteConnection db, Dictionary<string, byte[]> files)
    {
        if (db.ExecuteScalar<string>("PRAGMA quick_check") != "ok"
            || db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type IN ('trigger','view')") != 0)
            throw new InvalidDataException();

        var names = CustomFiles(db);
        if (!names.All(files.ContainsKey)) throw new InvalidDataException();
        names.UnionWith(OptionalFiles);
        names.UnionWith([Database, ConfigFile, Placement]);
        if (files.Keys.Any(name => !names.Contains(name))) throw new InvalidDataException();

        var meta = new XvpnMeta();
        foreach (var (name, bytes) in files)
        {
            if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            if (OptionalFiles.Contains(name, StringComparer.OrdinalIgnoreCase) && !OptionalFiles.Contains(name))
                throw new InvalidDataException();
            var text = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            if (JsonUtils.ParseJson(text) is null) throw new InvalidDataException();
            switch (name)
            {
                case ConfigFile:
                    if (JsonUtils.Deserialize<Config>(text)?.CoreBasicItem == null) throw new InvalidDataException();
                    break;
                case "xvpn-meta.json":
                    meta = JsonUtils.Deserialize<XvpnMeta>(text) ?? throw new InvalidDataException();
                    if (meta.Favorites == null || meta.CustomOverrides == null) throw new InvalidDataException();
                    break;
                case "xvpn-settings.json":
                    if (JsonUtils.Deserialize<XvpnDisplayOptions>(text)?.IsValid != true) throw new InvalidDataException();
                    break;
                case "xvpn-tests.json":
                    if (JsonUtils.Deserialize<XvpnTestOptions>(text)?.IsValid != true) throw new InvalidDataException();
                    break;
            }
        }

        return new BackupSummary(db.ExecuteScalar<int>("SELECT COUNT(IndexId) FROM ProfileItem"),
            db.ExecuteScalar<int>("SELECT COUNT(Id) FROM SubItem"),
            db.ExecuteScalar<int>("SELECT COUNT(Id) FROM RoutingItem"), meta.CustomOverrides.Count);
    }

    private static void CheckDirectory(string dir)
    {
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
    }

    public static BackupSummary Inspect(string runtime, byte[] payload, bool install = false)
    {
        var archive = JsonSerializer.Deserialize<Archive>(payload);
        if (archive is not { Version: 1, Files.Count: > 1 and <= 10000 }
            || archive.Files.Values.Any(bytes => bytes == null)
            || archive.Files.Values.Sum(bytes => (long)bytes.Length) > MaxBytes
            || !archive.Files.ContainsKey(ConfigFile) || !archive.Files.ContainsKey(Database))
            throw new InvalidDataException();
        var files = new Dictionary<string, byte[]>(archive.Files, StringComparer.OrdinalIgnoreCase);
        var stage = Directory.CreateTempSubdirectory("xvpn-inspect-").FullName;
        try
        {
            var database = Path.Combine(stage, Database);
            File.WriteAllBytes(database, files[Database]);
            BackupSummary summary;
            using (var db = OpenDatabase(database))
                summary = Validate(db, files);
            if (install) Install(runtime, files);
            return summary;
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    // Only the startup path may replace guiConfigs. A remaining rollback folder means
    // startup did not complete, including a process crash between directory renames.
    private const string RollbackFolder = "xvpn-restore-rollback";
    private const string Journal = ".xvpn-v1";

    private static void CheckJournal(string rollback)
    {
        CheckDirectory(rollback);
        if (!File.Exists(Path.Combine(rollback, Journal))) throw new InvalidDataException();
    }

    private static void Install(string runtime, Dictionary<string, byte[]> files)
    {
        var live = Path.Combine(runtime, "guiConfigs");
        var rollback = Path.Combine(runtime, RollbackFolder);
        if (Directory.Exists(rollback)) throw new IOException();
        var placement = Path.Combine(runtime, Placement);
        var stage = Directory.CreateDirectory(Path.Combine(runtime, $"restore-{Guid.NewGuid():N}")).FullName;
        try
        {
            var incoming = Directory.CreateDirectory(Path.Combine(stage, "incoming")).FullName;
            foreach (var (name, bytes) in files)
            {
                if (!name.Equals(Placement, StringComparison.OrdinalIgnoreCase))
                    File.WriteAllBytes(Path.Combine(incoming, name), bytes);
            }
            Directory.CreateDirectory(live);
            CheckDirectory(live);
            if (File.Exists(placement))
            {
                if (File.GetAttributes(placement).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
                File.Copy(placement, Path.Combine(stage, Placement));
            }
            File.WriteAllText(Path.Combine(stage, Journal), "XVPN");
            Directory.Move(stage, rollback);
            Directory.Move(live, Path.Combine(rollback, "guiConfigs"));
            Directory.Move(Path.Combine(rollback, "incoming"), live);
            if (files.TryGetValue(Placement, out var saved)) File.WriteAllBytes(placement, saved);
            else File.Delete(placement);
        }
        catch
        {
            RecoverInterruptedRestore(runtime);
            throw;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    public static bool RecoverInterruptedRestore(string runtime)
    {
        var rollback = Path.Combine(runtime, RollbackFolder);
        if (!Directory.Exists(rollback)) return false;
        CheckJournal(rollback);
        var previous = Path.Combine(rollback, "guiConfigs");
        if (Directory.Exists(previous))
        {
            CheckDirectory(previous);
            var live = Path.Combine(runtime, "guiConfigs");
            var placement = Path.Combine(runtime, Placement);
            var saved = Path.Combine(rollback, Placement);
            if (File.Exists(saved)) File.Copy(saved, placement, overwrite: true);
            else File.Delete(placement);
            if (Directory.Exists(live))
            {
                CheckDirectory(live);
                Directory.Move(live, Path.Combine(rollback, "failed"));
            }
            Directory.Move(previous, live);
        }
        CommitRestore(runtime);
        return true;
    }

    public static void CommitRestore(string runtime)
    {
        var rollback = Path.Combine(runtime, RollbackFolder);
        CheckJournal(rollback);
        var retired = Path.Combine(runtime, $"restore-retired-{Guid.NewGuid():N}");
        Directory.Move(rollback, retired);
        try { Directory.Delete(retired, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
