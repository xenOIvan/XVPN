using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ServiceLib.Enums;
using ServiceLib.Models.Entities;
using SQLite;
using Xunit;
using XVPN.Core;

namespace XVPN.Tests;

public sealed class XvpnBackupTests : IDisposable
{
    private readonly string _runtime = Directory.CreateTempSubdirectory("xvpn-backup-tests-").FullName;
    private string Root => Path.Combine(_runtime, "guiConfigs");
    private string Placement => Path.Combine(_runtime, "window-position.json");
    private string TestPath => Path.Combine(Root, "xvpn-tests.json");

    public XvpnBackupTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "guiNConfig.json"), """{"CoreBasicItem":{"Loglevel":"warning"}}""");
        File.WriteAllText(TestPath, JsonSerializer.Serialize(new XvpnTestOptions(30)));
        File.WriteAllText(Path.Combine(Root, "xvpn-settings.json"), JsonSerializer.Serialize(
            new XvpnDisplayOptions("115", "comfortable", true, true, false, true, false, true, true, true,
                150, "score", false, "count", -1, -1)));
        File.WriteAllText(Path.Combine(Root, "xvpn-meta.json"), """{"Favorites":["a"],"CustomOverrides":{"example.org":"proxy"}}""");
        File.WriteAllText(Path.Combine(Root, "custom.json"), """{"outbounds":[]}""");
        File.WriteAllText(Path.Combine(Root, "configTest1.json"), "not included");
        File.WriteAllText(Path.Combine(Root, "secret.log"), "not included");
        File.WriteAllText(Path.Combine(Root, "program.exe"), "not included");
        File.WriteAllText(Placement, """{"Left":10,"Right":420,"Top":10,"Bottom":720}""");
        using var db = Open();
        db.CreateTable<ProfileItem>();
        db.CreateTable<RoutingItem>();
        db.CreateTable<SubItem>();
        db.Insert(new ProfileItem { IndexId = "a", Subid = "one", Address = "custom.json", ConfigType = EConfigType.Custom });
        db.Insert(new SubItem { Id = "one", Url = "https://example.org/test" });
        db.Insert(new RoutingItem { Id = "all" });
    }

    private SQLiteConnection Open() => new(Path.Combine(Root, "guiNDB.db"), storeDateTimeAsTicks: false);

    [Fact]
    public void SnapshotIncludesWalAndOnlyConfigurationFiles()
    {
        byte[] payload;
        using (var db = Open())
        {
            db.ExecuteScalar<string>("PRAGMA journal_mode=WAL");
            db.Insert(new ProfileItem { IndexId = "b", Subid = "one", Address = "example.org", ConfigType = EConfigType.VLESS });
            payload = XvpnBackup.Capture(_runtime);
        }
        var files = JsonNode.Parse(payload)!["Files"]!.AsObject();
        Assert.Equal(7, files.Count);
        Assert.True(files.ContainsKey("custom.json"));
        Assert.True(files.ContainsKey("xvpn-settings.json"));
        Assert.True(files.ContainsKey("window-position.json"));
        Assert.False(files.ContainsKey("program.exe"));
        Assert.False(files.ContainsKey("configTest1.json"));
        Assert.False(files.ContainsKey("secret.log"));
        Assert.Equal(new BackupSummary(2, 1, 1, 1), XvpnBackup.Inspect(_runtime, payload));
        File.Delete(Placement);
        File.Delete(TestPath);
        using (var db = Open()) db.DeleteAll<ProfileItem>();
        XvpnBackup.Inspect(_runtime, payload, install: true);
        XvpnBackup.CommitRestore(_runtime);
        Assert.False(XvpnBackup.RecoverInterruptedRestore(_runtime));
        using var restored = Open();
        Assert.Equal(2, restored.Table<ProfileItem>().Count());
        Assert.Equal("https://example.org/test", restored.Table<SubItem>().First().Url);
        Assert.True(File.Exists(Placement));
        Assert.True(File.Exists(TestPath));
    }

    [Fact]
    public void InterruptedStartupRestoresOriginalDatabaseSettingsAndPlacement()
    {
        var payload = XvpnBackup.Capture(_runtime);
        File.Delete(Placement);
        File.Delete(TestPath);
        using (var db = Open()) db.DeleteAll<ProfileItem>();
        XvpnBackup.Inspect(_runtime, payload, install: true);
        Assert.True(File.Exists(Placement));
        Assert.True(XvpnBackup.RecoverInterruptedRestore(_runtime));
        Assert.False(File.Exists(Placement));
        Assert.False(File.Exists(TestPath));
        using var restored = Open();
        Assert.Empty(restored.Table<ProfileItem>().ToList());
        Assert.False(XvpnBackup.RecoverInterruptedRestore(_runtime));
    }

    [Theory]
    [InlineData("../program.exe", "{}")]
    [InlineData("bad.json", "{}")]
    [InlineData("xvpn-tests.json", "{\"Interval\":-1}")]
    [InlineData("xvpn-settings.json", "{}")]
    [InlineData("guiNConfig.json", "{}")]
    public void InvalidPayloadDoesNotTouchLiveData(string name, string content)
    {
        var data = JsonNode.Parse(XvpnBackup.Capture(_runtime))!;
        data["Files"]![name] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content));
        var payload = JsonSerializer.SerializeToUtf8Bytes(data);
        Assert.Throws<InvalidDataException>(() => XvpnBackup.Inspect(_runtime, payload, install: true));
        Assert.False(File.Exists(Path.Combine(_runtime, "program.exe")));
        Assert.False(XvpnBackup.RecoverInterruptedRestore(_runtime));
        Assert.True(File.Exists(TestPath));
    }

    [Fact]
    public void CannotIncludeFilesOutsideGuiConfigs()
    {
        using (var db = Open()) db.Execute("UPDATE ProfileItem SET Address = '../private.json'");
        Assert.Throws<InvalidDataException>(() => XvpnBackup.Capture(_runtime));
    }

    public void Dispose() => Directory.Delete(_runtime, recursive: true);
}
