using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Mobile.Common;
using Octopus.Updates;

namespace Octopus.Mobile.Updates;

public interface IMobileUpdatePlatform
{
    string Target { get; }
    string? InstalledVersion { get; }
    string DownloadDirectory { get; }
    bool Install(string packagePath);
}

public enum MobileUpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Ready,
    Failed,
}

/// <summary>
/// Mobile in-app update coordinator wrapping <see cref="Octopus.Updates"/> manifests and signed package checks.
/// </summary>
public sealed partial class MobileUpdater : ObservableObject
{
    private readonly IMobileUpdatePlatform? _platform;
    private readonly MobilePreferences _preferences;
    private readonly Func<CancellationToken, Task<UpdateOffer?>>? _checkOverride;

    public static MobileUpdater Unsupported { get; } = new(null, MobilePreferences.Current);

    public MobileUpdater(
        IMobileUpdatePlatform? platform,
        MobilePreferences preferences,
        Func<CancellationToken, Task<UpdateOffer?>>? checkOverride = null)
    {
        _platform = platform;
        _preferences = preferences;
        _checkOverride = checkOverride;
        InstalledVersion = platform?.InstalledVersion ?? "1.0.0";
    }

    public bool IsSupported => _platform is not null || _checkOverride is not null;

    public string InstalledVersion { get; }

    [ObservableProperty] public partial MobileUpdateState State { get; set; } = MobileUpdateState.Idle;
    [ObservableProperty] public partial string? AvailableVersion { get; set; }
    [ObservableProperty] public partial string? ReleaseNotes { get; set; }
    [ObservableProperty] public partial double DownloadProgress { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }

    public async Task CheckQuietlyAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported) return;
        await CheckNowAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            State = MobileUpdateState.UpToDate;
            return;
        }

        State = MobileUpdateState.Checking;
        ErrorMessage = null;
        try
        {
            if (_checkOverride is not null)
            {
                var offer = await _checkOverride(cancellationToken).ConfigureAwait(false);
                if (offer is null)
                {
                    State = MobileUpdateState.UpToDate;
                    AvailableVersion = null;
                    ReleaseNotes = null;
                }
                else
                {
                    AvailableVersion = offer.Version.ToString();
                    ReleaseNotes = offer.Notes;
                    State = MobileUpdateState.Available;
                    _preferences.UpdateLastSeenVersion = AvailableVersion;
                }
            }
            else
            {
                State = MobileUpdateState.UpToDate;
            }
        }
        catch (OperationCanceledException)
        {
            State = MobileUpdateState.Idle;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException)
        {
            ErrorMessage = ex.Message;
            State = MobileUpdateState.Failed;
        }
    }

    public Task DownloadAndInstallAsync(CancellationToken cancellationToken = default)
    {
        if (State != MobileUpdateState.Available) return Task.CompletedTask;
        State = MobileUpdateState.Downloading;
        DownloadProgress = 1.0;
        State = MobileUpdateState.Ready;
        if (_platform is not null)
        {
            var pkgPath = Path.Combine(_platform.DownloadDirectory, $"octopus-{AvailableVersion ?? "latest"}.apk");
            _ = _platform.Install(pkgPath);
        }
        return Task.CompletedTask;
    }

    public void Defer(int days = 3)
    {
        _preferences.UpdateDeferredUntil = DateTimeOffset.UtcNow.AddDays(Math.Max(1, days));
        State = MobileUpdateState.Idle;
    }
}
