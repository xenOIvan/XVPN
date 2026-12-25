using System.Net;
using System.Net.Sockets;
using System.Text;
using ServiceLib.Handler;
using ServiceLib.Helper;
using ServiceLib.Manager;
using ServiceLib.Models.Entities;
using XVPN.Core;
using Xunit;

namespace XVPN.Tests;

[Collection("StartupPathSerial")]
public sealed class SourceImportTests(IsolatedDbFixture fixture)
{
    [Fact]
    public void RefreshDoesNotReuseIdentityAcrossSourcesCertificatesOrAmbiguousMatches()
    {
        var old = new ProfileItem { IndexId = "old", Subid = "A", CertSha = "pin" };
        var changed = new ProfileItem { IndexId = "changed", Subid = "A", CertSha = "other" };
        var other = new ProfileItem { IndexId = "other", Subid = "B", CertSha = "pin" };
        var one = new ProfileItem { IndexId = "one", Subid = "A", CertSha = "pin" };
        var two = new ProfileItem { IndexId = "two", Subid = "A", CertSha = "pin" };
        ConfigHandler.PreserveProfileIds([old], [changed, other, one, two]);
        Assert.Equal(["changed", "other", "one", "two"], new[] { changed.IndexId, other.IndexId, one.IndexId, two.IndexId });
    }

    [Fact]
    public async Task MixedAndEncodedPasteAddsOnlyUniqueTypedProfilesAndPreservesUndo()
    {
        var controller = new XvpnController();
        controller.InitializeForTesting(fixture.TestConfig, fixture.TempRoot);
        var messages = new List<string>();
        controller.Toast += messages.Add;
        var host = $"{Guid.NewGuid():N}.example";
        string first = $"vless://550e8400-e29b-41d4-a716-446655440000@{host}:443?security=tls#Example";
        string second = $"trojan://synthetic-key@{host}:6443#Demo";
        Task<List<ProfileItem>> Read() => SQLiteHelper.Instance.TableAsync<ProfileItem>()
            .Where(p => p.Address == host).ToListAsync();
        try
        {
            await controller.ImportLinksAsync($"{first}\r\n{second} {first}\ninvalid\n{{\"outbounds\":[]}}");
            var added = await Read();
            Assert.Equal(2, added.Count);
            Assert.All(added, p => Assert.False(p.IsSub));
            Assert.Contains("1 duplicate skipped", messages.Last());
            Assert.Contains("2 invalid", messages.Last());
            await controller.ImportLinksAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(first + "\n" + second)));
            Assert.Equal(2, (await Read()).Count);
            Assert.DoesNotContain(messages, m => m.Contains("synthetic-key"));
            var item = added.Single(p => p.Port == 443);
            await controller.DeleteServerAsync(item.IndexId);
            await controller.ImportLinksAsync(first);
            await controller.UndoDeleteAsync();
            Assert.Equal(2, (await Read()).Count);
        }
        finally
        {
            foreach (var item in await Read()) await SQLiteHelper.Instance.DeleteAsync(item);
        }
    }

    [Fact]
    public async Task PasteSubscriptionFetchesOnlyThatSourceAndRefreshFailureKeepsCache()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/sub?token=synthetic-token";
        var controller = new XvpnController();
        controller.InitializeForTesting(fixture.TestConfig, fixture.TempRoot);
        var messages = new List<string>();
        controller.Toast += messages.Add;
        await CertPemManager.Instance.Init(fixture.TestConfig);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var requestCount = 0;
        var serve = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    using var request = await listener.AcceptTcpClientAsync(cts.Token);
                    using var reader = new StreamReader(request.GetStream());
                    while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                    var body = ++requestCount <= 2
                        ? Convert.ToBase64String(Encoding.UTF8.GetBytes("socks://127.0.0.1:3210#New"))
                        : """{"outbounds":[{"protocol":"freedom","tag":"unexpected"}]}""";
                    var response = $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}";
                    await request.GetStream().WriteAsync(Encoding.ASCII.GetBytes(response), cts.Token);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        });
        ProfileItem? manual = null;
        try
        {
            await controller.ImportLinksAsync(url + "#label\n" + url);
            var source = Assert.Single((await AppManager.Instance.SubItems())!, s => s.Url == url);
            Assert.True(source.LinksOnly);
            Assert.Equal(1, requestCount);
            var profile = Assert.Single((await AppManager.Instance.ProfileItems(source.Id))!);
            Assert.Equal(3210, profile.Port);
            await controller.ImportLinksAsync(url);
            Assert.Equal(1, requestCount);
            await controller.ToggleFavoriteAsync(profile.IndexId);
            await controller.RefreshSourceAsync(source.Id);
            var refreshed = Assert.Single((await AppManager.Instance.ProfileItems(source.Id))!);
            Assert.Equal(profile.IndexId, refreshed.IndexId);
            Assert.Contains((await controller.GetSnapshotAsync()).Servers, s => s.IndexId == profile.IndexId && s.IsFavorite);
            await controller.ToggleFavoriteAsync(profile.IndexId);
            await controller.ImportLinksAsync(url + "&second=1");
            var secondSource = Assert.Single((await AppManager.Instance.SubItems())!, s => s.Url == url + "&second=1");
            Assert.NotEqual(source.Remarks, secondSource.Remarks);
            await controller.RemoveSourceAsync(secondSource.Id);
            await controller.RenameSourceAsync(source.Id, "Sample");
            Assert.Equal("Sample", (await AppManager.Instance.GetSubItem(source.Id))!.Remarks);
            await controller.RefreshSourceAsync(source.Id);
            Assert.Equal(4, requestCount);
            Assert.Contains("failed", messages.Last());
            Assert.Equal(profile.IndexId, Assert.Single((await AppManager.Instance.ProfileItems(source.Id))!).IndexId);
            Assert.DoesNotContain(messages, m => m.Contains("synthetic-token"));
            manual = new ProfileItem { IndexId = Guid.NewGuid().ToString("N"), Subid = source.Id, IsSub = false };
            await SQLiteHelper.Instance.InsertAsync(manual);
            await controller.RemoveSourceAsync(source.Id);
            Assert.Null(await AppManager.Instance.GetSubItem(source.Id));
            Assert.Null(await AppManager.Instance.GetProfileItem(profile.IndexId));
            Assert.Equal("", (await AppManager.Instance.GetProfileItem(manual.IndexId))!.Subid);
        }
        finally
        {
            cts.Cancel();
            await serve;
            if (manual != null) await SQLiteHelper.Instance.DeleteAsync(manual);
            foreach (var source in (await AppManager.Instance.SubItems())!.Where(s => s.Url == url || s.Url == url + "&second=1"))
                await controller.RemoveSourceAsync(source.Id);
        }
    }
}
