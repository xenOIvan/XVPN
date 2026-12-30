namespace ServiceLib.Manager;

/// <summary>
/// Core process processing class
/// </summary>
public class CoreManager
{
    private static readonly Lazy<CoreManager> _instance = new(() => new());
    public static CoreManager Instance => _instance.Value;
    private Config _config;

    [SupportedOSPlatform("windows")]
    private WindowsJobService? _processJob;

    private ProcessService? _processService;
    private ProcessService? _processPreService;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ProcessService, byte> _failedStarts = new();
    private readonly SemaphoreSlim _stopLock = new(1, 1);
    private int _stoppingCount;
    private long _sessionId;
    internal long SessionId => Interlocked.Read(ref _sessionId);
    private volatile bool _preCoreRequired;
    private bool _linuxSudo = false;
    private Func<bool, string, Task>? _updateFunc;
    private const string _tag = "CoreHandler";

    public event Action? CoreExitedUnexpectedly;

    public int? MainProcessId => GetAliveProcessId(_processService);
    public int? PreProcessId => GetAliveProcessId(_processPreService);

    public static bool EvaluateSessionHealth(bool mainRunning, bool preRequired, bool preRunning)
    {
        return mainRunning && (!preRequired || preRunning);
    }

    public bool IsSessionHealthy => EvaluateSessionHealth(
        _processService is { HasExited: false },
        _preCoreRequired,
        _processPreService is { HasExited: false });

    private static int? GetAliveProcessId(ProcessService? service)
    {
        try
        {
            return service is { HasExited: false } ? service.Id : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task Init(Config config, Func<bool, string, Task> updateFunc)
    {
        _config = config;
        _updateFunc = updateFunc;

        //Copy the bin folder to the storage location (for init)
        if (string.IsNullOrEmpty(Utils.CustomStartupPath) && Environment.GetEnvironmentVariable(Global.LocalAppData) == "1")
        {
            var fromPath = Utils.GetBaseDirectory("bin");
            var toPath = Utils.GetBinPath("");
            if (fromPath != toPath)
            {
                FileUtils.CopyDirectory(fromPath, toPath, true, false);
            }
        }

        if (Utils.IsNonWindows())
        {
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo();
            foreach (var it in coreInfo)
            {
                if (it.CoreType == ECoreType.v2rayN)
                {
                    if (Utils.UpgradeAppExists(out var upgradeFileName))
                    {
                        await Utils.SetLinuxChmod(upgradeFileName);
                    }
                    continue;
                }

                foreach (var name in it.CoreExes)
                {
                    var exe = Utils.GetBinPath(Utils.GetExeName(name), it.CoreType.ToString());
                    if (File.Exists(exe))
                    {
                        await Utils.SetLinuxChmod(exe);
                    }
                }
            }
        }
    }

    public bool IsCoreRunning => IsSessionHealthy;

    /// <param name="mainContext">Resolved main context (with pre-socks ports already merged if applicable).</param>
    /// <param name="preContext">Optional pre-socks context passed to <see cref="CoreStartPreService"/>.</param>
    public async Task LoadCore(CoreConfigContext? mainContext, CoreConfigContext? preContext)
    {
        _ = await LoadCoreWithResultAsync(mainContext, preContext);
    }

    public async Task<RetResult> LoadCoreWithResultAsync(CoreConfigContext? mainContext, CoreConfigContext? preContext)
    {
        if (mainContext == null)
        {
            await UpdateFunc(false, ResUI.CheckServerSettings);
            return new RetResult(false, ResUI.CheckServerSettings);
        }

        var node = mainContext.Node;
        var useStdin = (Utils.IsWindows() || Utils.IsLinux() || Utils.IsMacOS()) && mainContext.RunCoreType == ECoreType.Xray;
        var fileName = useStdin ? null : Utils.GetBinConfigPath(Global.CoreConfigFileName);
        var result = await CoreConfigHandler.GenerateClientConfig(mainContext, fileName);
        if (result.Success != true)
        {
            await UpdateFunc(true, result.Msg);
            return new RetResult(false, result.Msg);
        }

        if (useStdin && string.IsNullOrWhiteSpace(result.Data?.ToString()))
            return new RetResult(false, "No Xray configuration generated.");
        await UpdateFunc(false, $"{node.GetSummary()}");
        await UpdateFunc(false, $"{Utils.GetRuntimeInfo()}");
        await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
        await CoreStop();
        await Task.Delay(100);

        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        if (IsTcpPortListening(socksPort))
        {
            return new RetResult(false, $"Port 127.0.0.1:{socksPort} is already in use by another process.");
        }

        if (Utils.IsWindows() && (mainContext?.IsTunEnabled == true || preContext?.IsTunEnabled == true))
        {
            await Task.Delay(100);
            await WindowsUtils.RemoveTunDevice();
        }

        var session = Interlocked.Increment(ref _sessionId);
        _preCoreRequired = preContext != null;

        await CoreStart(mainContext, session, useStdin ? result.Data?.ToString() : null);
        if (_processService is null or { HasExited: true })
        {
            await CoreStop();
            return new RetResult(false, ResUI.FailedToRunCore);
        }

        if (!await WaitForProxyPort(preContext))
        {
            await CoreStop();
            return new RetResult(false, "Main core proxy port failed readiness check for TUN pre-service.");
        }

        if (!await CoreStartPreService(preContext, session))
        {
            await CoreStop();
            return new RetResult(false, "Failed to start required pre-service core.");
        }

        AppManager.Instance.RunningCoreType = preContext?.RunCoreType ?? mainContext.RunCoreType;

        await UpdateFunc(true, $"{node.GetSummary()}");
        return new RetResult(true, $"{node.GetSummary()}");
    }

    public async Task<ProcessService?> LoadCoreConfigSpeedtest(List<ServerTestItem> selecteds)
    {
        var coreType = selecteds.FirstOrDefault()?.CoreType == ECoreType.sing_box ? ECoreType.sing_box : ECoreType.Xray;
        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var configPath = Utils.GetBinConfigPath(fileName);
        var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(_config, configPath, selecteds, coreType);
        await UpdateFunc(false, result.Msg);
        if (result.Success != true)
        {
            return null;
        }

        await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
        await UpdateFunc(false, configPath);

        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);
        return await RunProcess(coreInfo, fileName, true, false);
    }

    public async Task<ProcessService?> LoadCoreConfigSpeedtest(ServerTestItem testItem)
    {
        var node = await AppManager.Instance.GetProfileItem(testItem.IndexId);
        if (node is null)
        {
            return null;
        }

        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var configPath = Utils.GetBinConfigPath(fileName);
        var (context, _) = await CoreConfigContextBuilder.Build(_config, node);
        var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(_config, context, testItem, configPath);
        if (result.Success != true)
        {
            return null;
        }

        var coreType = context.RunCoreType;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);
        return await RunProcess(coreInfo, fileName, true, false);
    }

    public async Task CoreStop()
    {
        await _stopLock.WaitAsync().ConfigureAwait(false);
        Interlocked.Increment(ref _stoppingCount);
        try
        {
            _preCoreRequired = false;
            if (_linuxSudo)
            {
                await CoreAdminManager.Instance.KillProcessAsLinuxSudo();
                _linuxSudo = false;
            }

            var pending = _failedStarts.Keys.Select(StopTrackedAsync).ToList();
            pending.Add(StopTrackedAsync(_processService));
            pending.Add(StopTrackedAsync(_processPreService));
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _stoppingCount);
            _stopLock.Release();
        }
    }

    private async Task StopTrackedAsync(ProcessService? process)
    {
        if (process == null) return;
        await process.StopAsync().ConfigureAwait(false);
        Interlocked.CompareExchange(ref _processService, null, process);
        Interlocked.CompareExchange(ref _processPreService, null, process);
        _failedStarts.TryRemove(process, out _);
        process.Dispose();
    }

    private static bool IsTcpPortListening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(ep => ep.Port == port);
        }
        catch
        {
            return false;
        }
    }

    #region Private

    private async Task CoreStart(CoreConfigContext context, long session, string? stdinJson)
    {
        var node = context.Node;
        var coreType = AppManager.Instance.GetCoreType(node, node.ConfigType);
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);

        var displayLog = true;
        var proc = await RunProcess(coreInfo, Global.CoreConfigFileName, displayLog, true, context.IsTunEnabled, stdinJson);
        if (proc is null)
        {
            return;
        }
        proc.Exited += _ =>
        {
            if (Volatile.Read(ref _stoppingCount) == 0 && Volatile.Read(ref _sessionId) == session)
            {
                CoreExitedUnexpectedly?.Invoke();
            }
        };
        _processService = proc;
    }

    private async Task<bool> CoreStartPreService(CoreConfigContext? preContext, long session)
    {
        if (preContext == null)
        {
            return true;
        }

        if (_processService is not { HasExited: false })
        {
            return false;
        }

        var preCoreType = preContext.RunCoreType;
        var useStdin = (Utils.IsWindows() || Utils.IsLinux() || Utils.IsMacOS()) && preCoreType == ECoreType.Xray;
        var fileName = useStdin ? null : Utils.GetBinConfigPath(Global.CorePreConfigFileName);
        var result = await CoreConfigHandler.GenerateClientConfig(preContext, fileName);
        if (!result.Success)
        {
            return false;
        }

        if (useStdin && string.IsNullOrWhiteSpace(result.Data?.ToString())) return false;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(preCoreType);
        var proc = await RunProcess(coreInfo, Global.CorePreConfigFileName, true, true, preContext.IsTunEnabled, useStdin ? result.Data?.ToString() : null);
        if (proc is null || proc.HasExited)
        {
            proc?.Dispose();
            return false;
        }

        proc.Exited += _ =>
        {
            if (Volatile.Read(ref _stoppingCount) == 0 && Volatile.Read(ref _sessionId) == session)
            {
                CoreExitedUnexpectedly?.Invoke();
            }
        };
        _processPreService = proc;
        return true;
    }

    private async Task UpdateFunc(bool notify, string msg)
    {
        await _updateFunc?.Invoke(notify, msg);
    }

    private async Task<bool> WaitForProxyPort(CoreConfigContext? preContext)
    {
        if (preContext is null || !preContext.IsTunEnabled)
        {
            return true;
        }

        using var rootCts = new CancellationTokenSource(Global.LocalFetch);
        var rootToken = rootCts.Token;

        var port = preContext.Node.Port;
        // SOCKS5 client greeting: VER=5, NMETHODS=1, METHOD=0x00 (no auth)
        ReadOnlyMemory<byte> greeting = new byte[] { 0x05, 0x01, 0x00 };
        var buf = new byte[2];

        while (!rootToken.IsCancellationRequested)
        {
            if (_processService is null or { HasExited: true })
            {
                return false;
            }

            using var tcp = new TcpClient();
            using var attemptCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(rootToken, attemptCts.Token);
            var linkedToken = linkedCts.Token;
            try
            {
                await tcp.ConnectAsync(Global.Loopback, port, linkedToken);
                var stream = tcp.GetStream();

                await stream.WriteAsync(greeting, linkedToken);

                await stream.ReadExactlyAsync(buf.AsMemory(0, 2), linkedToken);

                // Server selection: VER=5, METHOD=0x00 — proxy accepted no-auth handshake
                if (buf[0] == 0x05 && buf[1] == 0x00)
                {
                    return true;
                }
            }
            catch (EndOfStreamException)
            {
                // Partial SOCKS5 reply; retry until timeout
            }
            catch (OperationCanceledException)
            {
                if (!rootToken.IsCancellationRequested)
                {
                    continue;
                }
                Logging.SaveLog($"WaitForProxyPort Timeout waiting for proxy port {port} to be ready.");
                return false;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                // Connection refused, proxy not ready yet, wait 50ms before retrying
                try
                {
                    await Task.Delay(50, rootToken);
                }
                catch (OperationCanceledException)
                {
                    Logging.SaveLog($"WaitForProxyPort Timeout waiting for proxy port {port} to be ready.");
                    return false;
                }
            }
            catch
            {
                // Ignore other exceptions and continue
            }
        }

        return false;
    }

    #endregion Private

    #region Process

    /// <summary>
    ///     Decides whether a core launch must be elevated on non-Windows platforms.
    ///     The TUN state comes from the immutable <see cref="CoreConfigContext" /> snapshot that
    ///     generated the config, never from the live mutable config: the generated config and the
    ///     launch mode must always agree, even if TUN is toggled while a reload is in flight.
    /// </summary>
    public static bool ShouldRunAsSudo(bool isTunLaunch, ECoreType? coreType, bool isNonWindows)
    {
        return isTunLaunch
            && coreType is ECoreType.sing_box or ECoreType.mihomo or ECoreType.Xray
            && isNonWindows;
    }

    private async Task<ProcessService?> RunProcess(CoreInfo? coreInfo, string configPath, bool displayLog, bool mayNeedSudo, bool isTunLaunch = false, string? stdinJson = null)
    {
        var fileName = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var msg);
        if (fileName.IsNullOrEmpty())
        {
            await UpdateFunc(false, msg);
            return null;
        }

        try
        {
            if (Utils.IsLinux() && isTunLaunch && coreInfo.CoreType == ECoreType.Xray)
            {
                if (string.IsNullOrEmpty(stdinJson)) throw new InvalidOperationException("TUN requires in-memory configuration.");
                return await RunProcessNormal(fileName, coreInfo, configPath, displayLog, stdinJson, linuxTun: true);
            }
            if (mayNeedSudo
                && ShouldRunAsSudo(isTunLaunch, coreInfo.CoreType, Utils.IsNonWindows()))
            {
                _linuxSudo = true;
                await CoreAdminManager.Instance.Init(_config, _updateFunc);
                return await CoreAdminManager.Instance.RunProcessAsLinuxSudo(fileName, coreInfo, configPath);
            }

            return await RunProcessNormal(fileName, coreInfo, configPath, displayLog, stdinJson);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(mayNeedSudo, ex.Message);
            return null;
        }
    }

    private async Task<ProcessService?> RunProcessNormal(string fileName, CoreInfo? coreInfo, string configPath, bool displayLog, string? stdinJson, bool linuxTun = false)
    {
        var environmentVars = new Dictionary<string, string>();
        foreach (var kv in coreInfo.Environment)
        {
            environmentVars[kv.Key] = coreInfo.CoreType == ECoreType.Xray
                ? kv.Value
                : string.Format(kv.Value, coreInfo.AbsolutePath ? Utils.GetBinConfigPath(configPath).AppendQuotes() : configPath);
        }

        var procService = new ProcessService(
            fileName: fileName,
            arguments: stdinJson != null ? "run -c stdin: -format json" : string.Format(coreInfo.Arguments, coreInfo.AbsolutePath ? Utils.GetBinConfigPath(configPath).AppendQuotes() : configPath),
            workingDirectory: Utils.GetBinConfigPath(),
            displayLog: displayLog,
            redirectInput: stdinJson != null,
            environmentVars: environmentVars,
            updateFunc: _updateFunc,
            linuxTun: linuxTun
        );

        try
        {
            await procService.StartAsync(stdinJson: stdinJson);
            if (Utils.IsWindows()) AddProcessJob(procService.Handle);
            await Task.Delay(100);
            if (procService.HasExited) throw new Exception(ResUI.FailedToRunCore);
            return procService;
        }
        catch
        {
            if (!procService.Started)
            {
                procService.Dispose();
                throw;
            }

            // CoreStop retries if the first stop cannot confirm process exit.
            await _stopLock.WaitAsync().ConfigureAwait(false);
            try
            {
                _failedStarts.TryAdd(procService, 0);
                await StopTrackedAsync(procService).ConfigureAwait(false);
            }
            finally
            {
                _stopLock.Release();
            }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private void AddProcessJob(nint processHandle)
    {
        _processJob ??= new();
        try
        {
            _processJob.AddProcess(processHandle);
        }
        catch { }
    }

    #endregion Process
}
