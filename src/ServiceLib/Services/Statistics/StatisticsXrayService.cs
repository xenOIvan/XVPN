namespace ServiceLib.Services.Statistics;

public class StatisticsXrayService
{
    private const long linkBase = 1024;
    private readonly TrafficCounters _counters = new();
    private readonly Config _config;
    private CancellationTokenSource? _cts;
    private readonly Func<ServerSpeedItem, Task>? _updateFunc;
    private string Url => $"{Global.HttpProtocol}{Global.Loopback}:{AppManager.Instance.StatePort}/debug/vars";
    private static readonly string _tag = "StatisticsXrayService";

    public StatisticsXrayService(Config config, Func<ServerSpeedItem, Task> updateFunc)
    {
        _config = config;
        _updateFunc = updateFunc;

        Task.Run(Run);
    }

    public void Close()
    {
        try
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
    }

    private async Task Run()
    {
        Close();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            try
            {
                if (AppManager.Instance.RunningCoreType != ECoreType.Xray)
                {
                    continue;
                }

                var session = CoreManager.Instance.SessionId;
                var result = await HttpClientHelper.Instance.TryGetAsync(Url, token);
                if (result != null && session == CoreManager.Instance.SessionId)
                {
                    var sample = ParseOutput(result);
                    var server = sample == null ? new ServerSpeedItem() : _counters.Next(session, sample);
                    await _updateFunc!.Invoke(server);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                await Task.Delay(3000, token).ConfigureAwait(false);
            }
        }
    }

    private ServerSpeedItem? ParseOutput(string result)
    {
        try
        {
            var source = JsonUtils.Deserialize<V2rayMetricsVars>(result);
            if (source?.stats?.outbound == null)
            {
                return null;
            }

            ServerSpeedItem server = new();
            foreach (var key in source.stats.outbound.Keys.Cast<string>())
            {
                var value = source.stats.outbound[key];
                if (value == null)
                {
                    continue;
                }
                var state = JsonUtils.Deserialize<V2rayMetricsVarsLink>(value.ToString());

                if (key.StartsWith(Global.ProxyTag))
                {
                    server.ProxyUp += state.uplink / linkBase;
                    server.ProxyDown += state.downlink / linkBase;
                }
                else if (key == Global.DirectTag)
                {
                    server.DirectUp = state.uplink / linkBase;
                    server.DirectDown = state.downlink / linkBase;
                }
            }

            return server;
        }
        catch
        {
            // ignored
        }

        return null;
    }
}

// A core restart replaces all counters. Within one session each route can reset independently.
internal sealed class TrafficCounters
{
    private long _session;
    private ServerSpeedItem _last = new();

    internal ServerSpeedItem Next(long session, ServerSpeedItem sample)
    {
        static long Delta(long current, long prior) => current >= prior ? current - prior : current;
        var previous = session == _session ? _last : new ServerSpeedItem();
        _last = sample;
        _session = session;
        return new ServerSpeedItem
        {
            ProxyUp = Delta(sample.ProxyUp, previous.ProxyUp),
            ProxyDown = Delta(sample.ProxyDown, previous.ProxyDown),
            DirectUp = Delta(sample.DirectUp, previous.DirectUp),
            DirectDown = Delta(sample.DirectDown, previous.DirectDown)
        };
    }
}
