namespace ServiceLib.Services;

/// <summary>
/// Auto-update and GitHub release checks are permanently disabled in XVPN.
/// Public signatures are preserved for ServiceLib compatibility.
/// </summary>
public partial class UpdateService(Config config, Func<bool, string, Task> updateFunc)
{
    private readonly Config? _config = config;
    private readonly Func<bool, string, Task>? _updateFunc = updateFunc;

    public Task CheckUpdateGuiN(bool preRelease, bool blProxy = true, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task CheckUpdateCore(ECoreType type, bool preRelease, bool blProxy = true, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task<UpdateResult> CheckHasUpdateOnly(ECoreType type, bool preRelease, bool blProxy = true, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new UpdateResult(false, "Updates disabled in XVPN."));
    }

    public Task<List<string>> CheckHasUpdateOnlyAll(bool blProxy = true, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new List<string>());
    }

    public Task UpdateGeoFileAll(bool blProxy = true, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}
