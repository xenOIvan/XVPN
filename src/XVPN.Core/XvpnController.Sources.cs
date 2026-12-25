using System.Text.RegularExpressions;
using ServiceLib.Common;
using ServiceLib.Handler;
using ServiceLib.Handler.Fmt;
using ServiceLib.Helper;
using ServiceLib.Manager;
using ServiceLib.Models.Entities;

namespace XVPN.Core;

public sealed partial class XvpnController
{
    private bool _sourceEditInProgress;
    private bool RequiresSubscriptionProxy => _connected || _connecting || CleanupPending;

    public Task ImportLinksAsync(string text) => EditSourcesAsync(async (ct, requireProxy) =>
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024 * 1024)
        {
            Toast?.Invoke("Paste up to 1 MB of connection or subscription links.");
            return;
        }

        text = text.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
            text = Utils.Base64Decode(text);

        static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
        var links = LinkSeparator().Split(text).Where(s => !string.IsNullOrWhiteSpace(s)).Take(1001).ToList();
        if (links.Count > 1000)
        {
            Toast?.Invoke("Paste at most 1,000 links at a time.");
            return;
        }

        var sources = await AppManager.Instance.SubItems().ConfigureAwait(false) ?? [];
        var urls = sources.SelectMany(s => new[] { s.Url }.Concat((s.MoreUrl ?? "").Split(',')))
            .Select(url => SubscriptionUri(url)?.GetLeftPart(UriPartial.Query)).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var profiles = await AppManager.Instance.ProfileItems(string.Empty).ConfigureAwait(false) ?? [];
        var newProfiles = new List<ProfileItem>();
        var newSources = new List<SubItem>();
        int duplicates = 0, invalid = 0;
        var names = sources.Select(s => s.Remarks).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sort = sources.Select(s => s.Sort).DefaultIfEmpty().Max();
        foreach (var raw in links)
        {
            ct.ThrowIfCancellationRequested();
            var link = raw.Trim();
            if (link.Length > 16384 || link.Any(char.IsControl) || link.Contains('\\'))
            {
                invalid++;
                continue;
            }

            var uri = SubscriptionUri(link);
            if (uri != null)
            {
                var url = uri.GetLeftPart(UriPartial.Query);
                if (!urls.Add(url)) { duplicates++; continue; }
                var label = uri.IdnHost;
                for (int suffix = 2; !names.Add(label); suffix++) label = $"{uri.IdnHost} ({suffix})";
                newSources.Add(new SubItem
                {
                    Id = Utils.GetGuid(false), Url = url, Remarks = label,
                    Sort = ++sort, Enabled = true, LinksOnly = true
                });
                continue;
            }

            // Resolve one typed URI, never run pasted content through custom config detection.
            var profile = FmtHandler.ResolveConfig(link, out _);
            if (profile == null || !profile.IsValid() ||
                await ConfigHandler.StageShareLinkAsync(_config, profile).ConfigureAwait(false) != 0)
            {
                invalid++;
                continue;
            }
            if (profiles.Any(p => SameConnection(p, profile))) { duplicates++; continue; }
            profile.IsSub = false;
            profile.Subid = string.Empty;
            if (string.IsNullOrWhiteSpace(profile.Remarks)) profile.Remarks = profile.Address;
            profile.SetProtocolExtra(profile.GetProtocolExtra());
            profiles.Add(profile);
            newProfiles.Add(profile);
        }

        if (newProfiles.Count + newSources.Count == 0)
        {
            Toast?.Invoke(duplicates > 0
                ? $"Nothing added. {Count(duplicates, "duplicate")} and {Count(invalid, "invalid link")} skipped."
                : "Invalid links. Paste a subscription URL or supported connection link, one per line.");
            return;
        }

        await SQLiteHelper.Instance.RunInTransactionAsync(db =>
        {
            foreach (var source in newSources) db.Insert(source);
            foreach (var profile in newProfiles) db.Insert(profile);
            ct.ThrowIfCancellationRequested();
        }).ConfigureAwait(false);

        // A pasted replacement must not become a duplicate if Delete is undone later.
        if (newProfiles.Count > 0)
            RemoveUndoEntries(p => !p.IsSub && newProfiles.Any(n => SameConnection(p, n)));

        var result = new List<string>();
        if (newProfiles.Count > 0) result.Add(Count(newProfiles.Count, "connection") + " added");
        if (newSources.Count > 0)
        {
            result.Add(Count(newSources.Count, "subscription") + " added");
            await RefreshEgressAllowlistAsync().ConfigureAwait(false);
            await EmitSnapshotAsync().ConfigureAwait(false);
            int refreshed = 0, attempted = 0;
            foreach (var source in newSources)
            {
                ct.ThrowIfCancellationRequested();
                Toast?.Invoke($"Refreshing subscription {++attempted} of {newSources.Count}…");
                requireProxy |= RequiresSubscriptionProxy;
                if (await DownloadSourceAsync(source, requireProxy, ct).ConfigureAwait(false)) refreshed++;
            }
            result.Add($"{refreshed} refreshed");
            if (refreshed != newSources.Count)
                result.Add($"{newSources.Count - refreshed} failed. Retry in Settings → Sources");
        }
        if (duplicates > 0) result.Add(Count(duplicates, "duplicate") + " skipped");
        if (invalid > 0) result.Add($"{invalid} invalid");
        Toast?.Invoke(string.Join(" · ", result));
    });

    [GeneratedRegex(@"[\r\n]+|(?<!\s)\s+(?=[a-zA-Z][\w+.-]*://)", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LinkSeparator();

    private static Uri? SubscriptionUri(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (!(text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
              text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) ||
            text.Split('#', 2)[0].Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || uri.Port <= 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return null;
        return uri;
    }

    private static bool SameConnection(ProfileItem a, ProfileItem b) =>
        a.ConfigType == b.ConfigType && a.Port == b.Port &&
        a.Address == b.Address && ConfigHandler.CompareProfileItem(a, b, false) &&
        a.CertSha == b.CertSha && a.VerifyPeerCertByName == b.VerifyPeerCertByName;

    public Task RefreshSourceAsync(string id) => EditSourcesAsync(async (ct, requireProxy) =>
    {
        var source = await FindSourceAsync(id).ConfigureAwait(false);
        if (source == null) return;
        if (!source.Enabled || SubscriptionUri(source.Url) == null)
        {
            Toast?.Invoke("This source is disabled or has no usable subscription URL.");
            return;
        }
        Toast?.Invoke("Refreshing subscription…");
        if (await DownloadSourceAsync(source, requireProxy || RequiresSubscriptionProxy, ct).ConfigureAwait(false))
        {
            var count = (await AppManager.Instance.ProfileItems(id).ConfigureAwait(false))?.Count(p => p.IsSub) ?? 0;
            Toast?.Invoke(count == 1 ? "Subscription refreshed. 1 server." : $"Subscription refreshed. {count} servers.");
        }
        else Toast?.Invoke("Refresh failed. Cached profiles kept. Check the log for details.");
    });

    private async Task<bool> DownloadSourceAsync(SubItem source, bool requireProxy, CancellationToken ct)
    {
        var (_, succeeded, _) = await SubscriptionHandler.UpdateProcessWithSummaryAsync(
            _config, source.Id, requireProxy, (_, _) => Task.CompletedTask, ct,
            (_, _, reason, error) => ReportError("Subscription refresh",
                $"{reason} {XvpnDiagnosticsFormatter.DescribeDownloadFailure(error)} Cached profiles kept."))
            .ConfigureAwait(false);
        if (succeeded == 0) return false;
        _subscriptionRevision++;
        return true;
    }

    public Task RenameSourceAsync(string id, string name) => EditSourcesAsync(async (ct, _) =>
    {
        var source = await FindSourceAsync(id).ConfigureAwait(false);
        if (source == null) return;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl) || name.Contains("://"))
        {
            Toast?.Invoke("Enter a name of up to 120 characters without links.");
            return;
        }
        source.Remarks = name.Trim();
        await SQLiteHelper.Instance.UpdateAsync(source).ConfigureAwait(false);
        Toast?.Invoke("Subscription renamed.");
    });

    public Task RemoveSourceAsync(string id) => EditSourcesAsync(async (ct, _) =>
    {
        var source = await FindSourceAsync(id).ConfigureAwait(false);
        if (source == null) return;
        var profiles = await AppManager.Instance.ProfileItems(id).ConfigureAwait(false) ?? [];
        var removeDefault = profiles.Any(p => p.IsSub && p.IndexId == _config.IndexId);
        if (removeDefault && (_connected || _connecting || CleanupPending))
        {
            Toast?.Invoke("Disconnect or switch servers before removing the active subscription.");
            return;
        }

        await SQLiteHelper.Instance.RunInTransactionAsync(db =>
        {
            db.Execute("DELETE FROM ProfileItem WHERE IsSub = 1 AND Subid = ?", id);
            db.Execute("UPDATE ProfileItem SET Subid = '' WHERE Subid = ?", id);
            db.Delete(source);
            ct.ThrowIfCancellationRequested();
        }).ConfigureAwait(false);
        _subscriptionRevision++;
        RemoveUndoEntries(p => p.Subid == id && p.IsSub);
        foreach (var entry in _deleted.Where(e => e.Profile.Subid == id)) entry.Profile.Subid = "";
        if (removeDefault)
        {
            _config.IndexId = string.Empty;
            await ConfigHandler.SaveConfig(_config).ConfigureAwait(false);
        }
        await RefreshEgressAllowlistAsync().ConfigureAwait(false);
        Toast?.Invoke("Subscription removed.");
    }, removing:true);

    private void RemoveUndoEntries(Func<ProfileItem, bool> remove)
    {
        var keep = _deleted.Where(e => !remove(e.Profile)).Reverse().ToArray();
        _deleted.Clear();
        foreach (var entry in keep) _deleted.Push(entry);
    }

    private async Task<SubItem?> FindSourceAsync(string id)
    {
        var item = string.IsNullOrWhiteSpace(id) ? null : await AppManager.Instance.GetSubItem(id).ConfigureAwait(false);
        if (item == null) Toast?.Invoke("Subscription no longer exists.");
        return item;
    }

    private async Task EditSourcesAsync(Func<CancellationToken, bool, Task> edit, bool removing = false)
    {
        // Never downgrade a connected operation to direct while waiting for locks or providers.
        var requireProxy = RequiresSubscriptionProxy;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_jobLock)
        {
            if (_shuttingDown) return;
            if (_sourceEditInProgress || _jobActive || _retestsInProgress > 0)
            {
                Toast?.Invoke("A refresh or test is running. Please retry when it finishes.");
                return;
            }
            _sourceEditInProgress = true;
            _activeTasks.Add(done.Task);
        }

        var ct = _shutdownCts.Token;
        try
        {
            // Dispatch only after recording the route and reserving the operation.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (removing) await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _profileWrites.WaitAsync(ct).ConfigureAwait(false);
                try { await edit(ct, requireProxy || RequiresSubscriptionProxy).ConfigureAwait(false); }
                finally { _profileWrites.Release(); }
            }
            finally { if (removing) _lifecycleLock.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            const string message = "Could not finish the source change. Check the list and retry.";
            ReportError("Sources", message, ex);
            Toast?.Invoke(message);
        }
        finally
        {
            lock (_jobLock)
            {
                _sourceEditInProgress = false;
                _activeTasks.Remove(done.Task);
            }
            done.TrySetResult();
            if (!_shuttingDown) await EmitSnapshotAsync().ConfigureAwait(false);
        }
    }
}
