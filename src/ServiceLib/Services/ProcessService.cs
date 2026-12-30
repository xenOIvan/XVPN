namespace ServiceLib.Services;

public class ProcessService : IDisposable
{
    private readonly Process _process;
    private readonly Func<bool, string, Task>? _updateFunc;
    private bool _isDisposed;
    private readonly bool _linuxTun;

    public bool Started { get; private set; }
    public int Id => _process.Id;
    public IntPtr Handle => _process.Handle;
    public bool HasExited => _process.HasExited;
    public event Action<int>? Exited;

    public ProcessService(
        string fileName,
        string arguments,
        string workingDirectory,
        bool displayLog,
        bool redirectInput,
        Dictionary<string, string>? environmentVars,
        Func<bool, string, Task>? updateFunc,
        bool linuxTun = false)
    {
        _updateFunc = updateFunc;

        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = displayLog,
                RedirectStandardError = displayLog,
                CreateNoWindow = true,
                StandardOutputEncoding = displayLog ? Encoding.UTF8 : null,
                StandardErrorEncoding = displayLog ? Encoding.UTF8 : null,
            },
            EnableRaisingEvents = true
        };

        if (environmentVars != null)
        {
            foreach (var kv in environmentVars)
            {
                _process.StartInfo.Environment[kv.Key] = kv.Value;
            }
        }

        _linuxTun = linuxTun;
        if (linuxTun)
        {
            var start = _process.StartInfo;
            start.FileName = "/usr/bin/python3";
            start.Arguments = "";
            start.ArgumentList.Add("-I");
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "tun-launch.py"));
            start.ArgumentList.Add(fileName);
        }
        RegisterEventHandlers(displayLog);
    }

    public async Task StartAsync(string pwd = null, string? stdinJson = null)
    {
        Started = _process.Start();
        if (!Started) throw new InvalidOperationException("Could not start core process.");

        if (_process.StartInfo.RedirectStandardOutput)
        {
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        if (stdinJson != null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var input = _process.StandardInput.BaseStream;
            await input.WriteAsync(Encoding.UTF8.GetBytes(stdinJson), deadline.Token).ConfigureAwait(false);
            await input.FlushAsync(deadline.Token).ConfigureAwait(false);
            _process.StandardInput.Close();
        }
        else if (_process.StartInfo.RedirectStandardInput)
        {
            await Task.Delay(10);
            await _process.StandardInput.WriteLineAsync(pwd);
        }
    }

    public async Task StopAsync()
    {
        if (_process.HasExited)
        {
            return;
        }

        try
        {
            // The Polkit helper must outlive Xray briefly to undo its routing policy.
            _process.Kill(entireProcessTree: !_linuxTun);
        }
        catch (InvalidOperationException) when (_process.HasExited)
        {
            return;
        }

        // Do not announce a clean shutdown until the OS confirms termination.
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
    }

    private void RegisterEventHandlers(bool displayLog)
    {
        void dataHandler(object sender, DataReceivedEventArgs e)
        {
            if (e.Data.IsNotEmpty())
            {
                _ = _updateFunc?.Invoke(false, e.Data + Environment.NewLine);
            }
        }

        if (displayLog)
        {
            _process.OutputDataReceived += dataHandler;
            _process.ErrorDataReceived += dataHandler;
        }

        _process.Exited += (s, e) =>
        {
            try
            {
                _process.OutputDataReceived -= dataHandler;
                _process.ErrorDataReceived -= dataHandler;
            }
            catch
            {
            }

            var exitCode = -1;
            try
            {
                exitCode = _process.ExitCode;
            }
            catch { }
            Exited?.Invoke(exitCode);
        };
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                try
                {
                    _process.CancelOutputRead();
                }
                catch { }
                try
                {
                    _process.CancelErrorRead();
                }
                catch { }

                _process.Kill(entireProcessTree: !_linuxTun);
            }

            _process.Dispose();
        }
        catch (Exception ex)
        {
            _updateFunc?.Invoke(true, ex.Message);
        }

        _isDisposed = true;
        GC.SuppressFinalize(this);
    }
}
