namespace Octopus.App.Remote;

/// <summary>
/// Container-visible access to the cloud services that <c>AwWorkbenchRuntime</c> creates on demand and owns.
/// </summary>
/// <remarks>
/// The services are not registered themselves: the runtime decides when they exist (they need a relay account) and
/// disposes them. Views that only have the container must come through here; asking it for the service types directly
/// always returns null, which is how cloud bots once lost their desktop.
/// </remarks>
public sealed class AwCloudServices
{
    private volatile Func<AwCloudAutoStartService?>? _autoStart;
    private volatile Func<AwTeamSyncBridge?>? _teamSync;

    public AwCloudAutoStartService? AutoStart => _autoStart?.Invoke();

    public AwTeamSyncBridge? TeamSync => _teamSync?.Invoke();

    public void Attach(Func<AwCloudAutoStartService?> autoStart, Func<AwTeamSyncBridge?> teamSync)
    {
        ArgumentNullException.ThrowIfNull(autoStart);
        ArgumentNullException.ThrowIfNull(teamSync);
        _autoStart = autoStart;
        _teamSync = teamSync;
    }
}
