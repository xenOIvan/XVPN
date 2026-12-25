using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using ServiceLib.Enums;
using ServiceLib.Handler;
using ServiceLib.Handler.Builder;
using ServiceLib.Helper;
using ServiceLib.Manager;
using XVPN.Core;

internal static class ProfileCheck
{
    // Offline by default. The opt-in subscription check downloads into the temporary copy only.
    internal static async Task<int> RunAsync(bool checkSubscriptions = false, bool checkXray = false)
    {
        var root = Directory.CreateTempSubdirectory("xvpn-profiles-").FullName;
        var controller = new XvpnController();
        try
        {
            XvpnBootstrapService.SeedConfigOnlyWorkspace(root, XvpnBootstrapService.PeekRuntimeDirectoryPath());
            await controller.InitializeAsync(false, root, root);
            var config = AppManager.Instance.Config;
            if (checkSubscriptions)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var before = (await AppManager.Instance.ProfileItems(string.Empty) ?? []).Select(p => p.IndexId).ToHashSet();
                var report = await SubscriptionHandler.UpdateProcessWithSummaryAsync(config, "", true,
                    (_, _) => Task.CompletedTask, deadline.Token, (number, _, reason, error) =>
                        Console.WriteLine($"Subscription #{number} {reason} {XvpnDiagnosticsFormatter.DescribeDownloadFailure(error)}"));
                var updated = await AppManager.Instance.ProfileItems(string.Empty) ?? [];
                Console.WriteLine($"Attempted={report.Attempted} Synced={report.Succeeded} Failed={report.Failed} Profiles={updated.Count} RetainedIds={updated.Count(p => before.Contains(p.IndexId))}");
                return report.Attempted > 0 && report.Failed == 0 ? 0 : 1;
            }
            var profiles = await AppManager.Instance.ProfileItems(string.Empty) ?? [];
            if (checkXray)
            {
                var snapshot = await controller.GetSnapshotAsync();
                var ready = snapshot.Servers.Count(s => s.DelayMs > 0);
                var selected = snapshot.BestIndexId != null && snapshot.ActiveIndexId == snapshot.BestIndexId;
                Console.WriteLine($"SavedResponses={ready} BestSelected={selected} Connected={snapshot.Connected} Testing={snapshot.JobActive}");
                if (snapshot.Connected || snapshot.JobActive || snapshot.BestIndexId != null && !selected) return 1;
                var bin = Path.Combine(XvpnBootstrapService.PeekRuntimeDirectoryPath(), "bin");
                int accepted = 0, legacy = 0, failed = 0, batches = 0;
                var sources = new HashSet<string>();
                int plain = 0;
                foreach (var chunk in profiles.Chunk(50))
                {
                    var targets = new List<(int, List<JsonObject>)>();
                    foreach (var profile in chunk)
                    {
                        var bundle = await CustomConfigOverlayService.ExtractOutboundBundleAsync(profile, config);
                        if (bundle.Any(x => x["streamSettings"]?["tlsSettings"]?["allowInsecure"] != null))
                        {
                            legacy++;
                            sources.Add(profile.Subid ?? "");
                        }
                        if (bundle.Any(CustomConfigOverlayService.IsPublicPlainVless)) plain++;
                        targets.Add((20000 + targets.Count, bundle));
                    }
                    var (json, indices) = XvpnTestAndScoreService.BuildMergedTestConfigWithAccepted(targets);
                    if (indices.Count == 0) continue;
                    accepted += indices.Count;
                    batches++;
                    var start = new ProcessStartInfo(Path.Combine(bin, "xray", "xray.exe"), "run -test -c stdin: -format json")
                    {
                        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = bin,
                        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    start.Environment["XRAY_LOCATION_ASSET"] = bin;
                    using var proc = Process.Start(start)!;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    try
                    {
                        var stdout = proc.StandardOutput.ReadToEndAsync();
                        var stderr = proc.StandardError.ReadToEndAsync();
                        await proc.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(json), timeout.Token);
                        proc.StandardInput.Close();
                        await proc.WaitForExitAsync(timeout.Token);
                        var output = await stdout + await stderr;
                        if (proc.ExitCode != 0)
                        {
                            failed++;
                            Console.WriteLine($"Batch {batches} rejected. Legacy TLS={output.Contains("allowInsecure")}, VLESS={output.Contains("vless without TLS")}");
                        }
                    }
                    finally { if (!proc.HasExited) proc.Kill(true); }
                }
                Console.WriteLine($"Profiles={profiles.Count} Accepted={accepted} PlainVless={plain} LegacyTLS={legacy} LegacyGroups={sources.Count} Batches={batches} Failed={failed}");
                return accepted > 0 && failed == 0 ? 0 : 1;
            }
            var summary = new Dictionary<string, int>();
            var active = "Absent";
            foreach (var profile in profiles)
            {
                string status;
                try
                {
                    var build = await CoreConfigContextBuilder.BuildAll(config, profile);
                    var main = build.MainResult.Context;
                    if (!build.Success) status = "Invalid";
                    else if (main.RunCoreType != ECoreType.Xray || build.PreSocksResult?.Context.RunCoreType is { } pre && pre != ECoreType.Xray)
                        status = $"OtherCoreRequired-{profile.ConfigType}-{main.RunCoreType}-{build.PreSocksResult?.Context.RunCoreType}";
                    else
                    {
                        var generated = await CoreConfigHandler.GenerateClientConfig(main, null);
                        if (!generated.Success || generated.Data is null) status = "GenerationFailed";
                        else
                        {
                            using var json = JsonDocument.Parse(generated.Data.ToString()!);
                            status = json.RootElement.GetProperty("outbounds").GetArrayLength() > 0
                                ? "Generated" : "Empty";
                        }
                    }
                }
                catch (Exception e) { status = e.GetType().Name; }
                if (profile.IndexId == config.IndexId) active = status;
                summary[status] = summary.GetValueOrDefault(status) + 1;
            }
            Console.WriteLine($"Profiles={profiles.Count} Active={active} TUN={config.TunModeItem.EnableTun}");
            foreach (var pair in summary) Console.WriteLine($"{pair.Key}={pair.Value}");
            return profiles.Count > 0 && summary.GetValueOrDefault("Generated") == profiles.Count ? 0 : 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetType().Name);
            return 1;
        }
        finally
        {
            await controller.ShutdownAsync();
            await SQLiteHelper.Instance.DisposeDbConnectionAsync();
            NLog.LogManager.Shutdown();
            Directory.Delete(root, recursive: true);
        }
    }
}
