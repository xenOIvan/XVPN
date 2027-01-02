using ServiceLib.Security;

namespace ServiceLib.Handler;

public static class SubscriptionHandler
{
    public static async Task UpdateProcess(Config config, string subId, bool blProxy, Func<bool, string, Task> updateFunc)
    {
        _ = await UpdateProcessWithSummaryAsync(config, subId, blProxy, updateFunc, CancellationToken.None);
    }

    public static async Task<(int Attempted, int Succeeded, int Failed)> UpdateProcessWithSummaryAsync(
        Config config,
        string subId,
        bool blProxy,
        Func<bool, string, Task> updateFunc,
        CancellationToken cancellationToken = default,
        Action<int, string?, string, Exception?>? onFailure = null,
        Action<int, int>? onProgress = null,
        TimeSpan? downloadTimeout = null)
    {
        await updateFunc?.Invoke(false, ResUI.MsgUpdateSubscriptionStart);
        var subItem = await AppManager.Instance.SubItems();

        if (subItem is not { Count: > 0 })
        {
            await updateFunc?.Invoke(false, ResUI.MsgNoValidSubscription);
            return (0, 0, 0);
        }

        var allowedUrls = subItem
            .SelectMany(s => new[] { s.Url.TrimEx() }
                .Concat((s.MoreUrl.TrimEx().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))))
            .Where(u => u.IsNotEmpty());
        EgressGuard.SetAllowedSubscriptionUrls(allowedUrls);

        var attempted = 0;
        var successCount = 0;
        var failedCount = 0;
        var total = onProgress != null ? subItem.Count(item => item.Enabled != false && IsValidSubscription(item, subId)) : 0;
        foreach (var item in subItem)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!IsValidSubscription(item, subId))
                {
                    continue;
                }

                var hashCode = $"{item.Remarks}->";
                if (item.Enabled == false)
                {
                    await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgSkipSubscriptionUpdate}");
                    continue;
                }

                attempted++;
                onProgress?.Invoke(attempted, total);
                // Create download handler
                var downloadHandle = CreateDownloadHandler(item, hashCode, updateFunc);
                Exception? downloadError = null;
                downloadHandle.Error += (_, args) => downloadError ??= args.GetException();
                await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgStartGettingSubscriptions}");

                // Get all subscription content (main subscription + additional subscriptions)
                using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (downloadTimeout is { } timeout) downloadCts.CancelAfter(timeout);
                string result;
                try
                {
                    result = await DownloadAllSubscriptions(config, item, blProxy, downloadHandle, downloadCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && downloadCts.IsCancellationRequested)
                {
                    result = string.Empty;
                    downloadError = new TimeoutException();
                }

                // Process download result
                if (await ProcessDownloadResult(config, item.Id, result, hashCode, updateFunc, cancellationToken))
                {
                    successCount++;
                }
                else
                {
                    failedCount++;
                    var empty = result.IsNullOrEmpty();
                    onFailure?.Invoke(attempted, item.Remarks, empty ? (blProxy ? "VPN download failed. Check your connection and retry." : "Download failed or returned no data.") : "No usable profiles in response.",
                        empty ? downloadError : null);
                }

                await updateFunc?.Invoke(false, "-------------------------------------------------------");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedCount++;
                onFailure?.Invoke(attempted, item.Remarks, blProxy && ex is HttpRequestException
                    ? "VPN download failed. Reconnect and retry." : "Subscription refresh failed.", ex);
                var hashCode = $"{item.Remarks}->";
                Logging.SaveLog("UpdateSubscription", ex);
                await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgFailedImportSubscription}: {ex.Message}");
                await updateFunc?.Invoke(false, "-------------------------------------------------------");
            }
        }

        await updateFunc?.Invoke(successCount > 0, $"{ResUI.MsgUpdateSubscriptionEnd}");
        return (attempted, successCount, failedCount);
    }

    private static bool IsValidSubscription(SubItem item, string subId)
    {
        var id = item.Id.TrimEx();
        var url = item.Url.TrimEx();

        if (id.IsNullOrEmpty() || url.IsNullOrEmpty())
        {
            return false;
        }

        if (subId.IsNotEmpty() && item.Id != subId)
        {
            return false;
        }

        if (!url.StartsWith(Global.HttpsProtocol) && !url.StartsWith(Global.HttpProtocol))
        {
            return false;
        }

        return true;
    }

    private static DownloadService CreateDownloadHandler(SubItem item, string hashCode, Func<bool, string, Task> updateFunc)
    {
        if (!HttpRequestHeadersHelper.TryParse(item.RequestHeaders, out var requestHeaders))
        {
            throw new FormatException(ResUI.SubRequestHeadersInvalid);
        }

        var downloadHandle = new DownloadService
        {
            AcceptHeader = "*/*",
            RequestHeaders = requestHeaders
        };
        downloadHandle.Error += (sender2, args) =>
        {
            updateFunc?.Invoke(false, $"{hashCode}{args.GetException().Message}");
        };
        return downloadHandle;
    }

    private static async Task<string> DownloadSubscriptionContent(DownloadService downloadHandle, string url, bool blProxy, string userAgent, CancellationToken cancellationToken)
    {
        var result = await downloadHandle.TryDownloadString(url, blProxy, userAgent, cancellationToken);

        // A connected refresh must never retry outside the chosen proxy.
        return result ?? string.Empty;
    }

    private static async Task<string> DownloadAllSubscriptions(Config config, SubItem item, bool blProxy, DownloadService downloadHandle, CancellationToken cancellationToken)
    {
        // Download main subscription content
        var result = await DownloadMainSubscription(config, item, blProxy, downloadHandle, cancellationToken);

        // A refresh replaces the entire subscription. Never commit a partial download.
        if (string.IsNullOrWhiteSpace(result)) return string.Empty;

        // Process additional subscription links (if any)
        if (item.ConvertTarget.IsNullOrEmpty() && item.MoreUrl.TrimEx().IsNotEmpty())
        {
            result = await DownloadAdditionalSubscriptions(item, result, blProxy, downloadHandle, cancellationToken);
        }

        return result;
    }

    private static async Task<string> DownloadMainSubscription(Config config, SubItem item, bool blProxy, DownloadService downloadHandle, CancellationToken cancellationToken)
    {
        // Prepare subscription URL and download directly; never forward to third-party SubConvertUrls
        var url = Utils.GetPunycode(item.Url.TrimEx());

        // Download and return result directly
        return await DownloadSubscriptionContent(downloadHandle, url, blProxy, item.UserAgent, cancellationToken);
    }

    private static async Task<string> DownloadAdditionalSubscriptions(SubItem item, string mainResult, bool blProxy, DownloadService downloadHandle, CancellationToken cancellationToken)
    {
        var result = mainResult;

        // If main subscription result is Base64 encoded, decode it first
        if (result.IsNotEmpty() && Utils.IsBase64String(result))
        {
            result = Utils.Base64Decode(result);
            if (string.IsNullOrWhiteSpace(result)) return string.Empty;
        }

        // Process additional URL list
        var lstUrl = item.MoreUrl.TrimEx().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var it in lstUrl)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url2 = Utils.GetPunycode(it);
            if (url2.IsNullOrEmpty()) return string.Empty;
            var content = await DownloadSubscriptionContent(downloadHandle, url2, blProxy, item.UserAgent, cancellationToken);
            if (string.IsNullOrWhiteSpace(content)) return string.Empty;
            if (Utils.IsBase64String(content)) content = Utils.Base64Decode(content);
            if (string.IsNullOrWhiteSpace(content)) return string.Empty;
            result += Environment.NewLine + content;
        }

        return result;
    }

    private static async Task<bool> ProcessDownloadResult(Config config, string id, string result, string hashCode, Func<bool, string, Task> updateFunc, CancellationToken cancellationToken = default)
    {
        if (result.IsNullOrEmpty())
        {
            await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgSubscriptionDecodingFailed}");
            return false;
        }

        await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgGetSubscriptionSuccessfully}");
        await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgStartParsingSubscription}");

        cancellationToken.ThrowIfCancellationRequested();

        // Add servers to configuration
        var ret = await ConfigHandler.AddBatchServers(config, result, id, true, cancellationToken);
        if (ret <= 0)
        {
            Logging.SaveLog($"FailedImportSubscription: subId={id}, length={result.Length}");
        }

        // Update completion message
        await updateFunc?.Invoke(false, ret > 0
                ? $"{hashCode}{ResUI.MsgUpdateSubscriptionEnd}"
                : $"{hashCode}{ResUI.MsgFailedImportSubscription}");

        return ret > 0;
    }
}
