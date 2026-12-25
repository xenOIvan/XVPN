namespace ServiceLib.Manager;

public class ProfileExManager
{
    private static readonly Lazy<ProfileExManager> _instance = new(() => new());
    public static ProfileExManager Instance => _instance.Value;

    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private Dictionary<string, ProfileExItem> _items = new(StringComparer.Ordinal);

    public async Task Init()
    {
        await _writes.WaitAsync().ConfigureAwait(false);
        try
        {
            await SQLiteHelper.Instance.ExecuteAsync("DELETE FROM ProfileExItem WHERE IndexId NOT IN (SELECT IndexId FROM ProfileItem)").ConfigureAwait(false);
            var rows = await SQLiteHelper.Instance.TableAsync<ProfileExItem>().ToListAsync().ConfigureAwait(false);
            lock (_sync)
            {
                _items = rows.ToDictionary(row => row.IndexId, StringComparer.Ordinal);
                _dirty.Clear();
            }
        }
        finally { _writes.Release(); }
    }

    public Task<ProfileExItem[]> GetProfileExs()
    {
        lock (_sync) return Task.FromResult(_items.Values.Select(item => item.Snapshot()).ToArray());
    }

    public ProfileExItem? GetResult(string indexId)
    {
        lock (_sync) return _items.GetValueOrDefault(indexId)?.Snapshot();
    }

    private ProfileExItem Edit(string indexId)
    {
        _dirty.Add(indexId);
        if (!_items.TryGetValue(indexId, out var item))
            _items[indexId] = item = new ProfileExItem { IndexId = indexId, Message = string.Empty };
        return item;
    }

    public async Task ClearAll()
    {
        await _writes.WaitAsync().ConfigureAwait(false);
        try
        {
            await SQLiteHelper.Instance.ExecuteAsync("DELETE FROM ProfileExItem").ConfigureAwait(false);
            lock (_sync)
            {
                _items.Clear();
                _dirty.Clear();
            }
        }
        finally { _writes.Release(); }
    }

    // Probe callbacks write concurrently. Persist immutable snapshots in one transaction
    // and leave any updates made during the write queued for the next checkpoint.
    public async Task SaveTo(bool throwOnFailure = false)
    {
        await _writes.WaitAsync().ConfigureAwait(false);
        try
        {
            ProfileExItem[] rows;
            lock (_sync)
            {
                if (_dirty.Count == 0) return;
                rows = _dirty.Select(id => _items[id].Snapshot()).ToArray();
                _dirty.Clear();
            }
            try
            {
                await SQLiteHelper.Instance.RunInTransactionAsync(db =>
                {
                    foreach (var row in rows) db.InsertOrReplace(row);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (_sync) _dirty.UnionWith(rows.Select(row => row.IndexId));
                if (throwOnFailure) throw;
                Logging.SaveLog(nameof(ProfileExManager), ex);
            }
        }
        finally { _writes.Release(); }
    }

    public void RecordMeasurement(string indexId, int delay, decimal speed, string? message, bool firstOfRun = false)
    {
        lock (_sync)
        {
            // A cancelled refresh that yielded nothing must leave the last ranking intact.
            if (firstOfRun)
            {
                foreach (var prior in _items.Values)
                {
                    if (prior.Delay == 0 || prior.PreviousResult == true) continue;
                    prior.PreviousResult = true;
                    _dirty.Add(prior.IndexId);
                }
            }

            var row = Edit(indexId);
            row.Delay = delay > 0 ? delay : -1;
            row.Speed = delay > 0 ? speed : 0;
            row.Message = message;
            row.TestedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            row.PreviousResult = false;
        }
    }

    public void SetTestDelay(string indexId, int delay)
    {
        lock (_sync) Edit(indexId).Delay = delay;
    }

    public void SetTestSpeed(string indexId, decimal speed)
    {
        lock (_sync) Edit(indexId).Speed = speed;
    }

    public void SetTestMessage(string indexId, string message)
    {
        lock (_sync) Edit(indexId).Message = message;
    }

    public void SetTestIpInfo(string indexId, string ipInfo)
    {
        lock (_sync) Edit(indexId).IpInfo = ipInfo;
    }

    public void SetSort(string indexId, int sort)
    {
        lock (_sync) Edit(indexId).Sort = sort;
    }

    public int GetSort(string indexId)
    {
        lock (_sync) return _items.GetValueOrDefault(indexId)?.Sort ?? 0;
    }

    public int GetMaxSort()
    {
        lock (_sync) return _items.Count == 0 ? 0 : _items.Values.Max(row => row.Sort);
    }
}
