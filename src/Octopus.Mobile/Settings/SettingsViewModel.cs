using System.Collections.ObjectModel;
using System.Reflection;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Common;
using Octopus.Core.Updates;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.Mobile.Settings;

public sealed partial class LanPreferenceViewModel : ObservableObject
{
    private readonly IRemoteWorkspace _workspace;
    private readonly string _hostId;
    private bool _preferLan;

    internal LanPreferenceViewModel(IRemoteWorkspace workspace, RemoteHost host, bool enabled)
    {
        _workspace = workspace;
        _hostId = host.Id;
        HostName = host.Name;
        _preferLan = enabled;
    }

    public string HostName { get; }

    public bool PreferLan
    {
        get => _preferLan;
        set
        {
            if (!SetProperty(ref _preferLan, value)) return;
            _workspace.SetLanPreferenceAsync(_hostId, value).SafeFireAndForget("NETWORK");
        }
    }
}

/// <summary>One paired host row under Settings -> Notifications for per-device mute (Phase 4 P4-4).</summary>
public sealed partial class MutedHostToggleViewModel : ObservableObject
{
    private bool _syncing;

    public MutedHostToggleViewModel(RemoteHost host, bool isMuted)
    {
        HostId = host.Id;
        HostName = host.Name;
        IsCloud = host.IsCloud;
        Icon = host.IsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
        _syncing = true;
        IsMuted = isMuted;
        _syncing = false;
    }

    public string HostId { get; }
    public string HostName { get; }
    public bool IsCloud { get; }
    public Geometry Icon { get; }

    [ObservableProperty] public partial bool IsMuted { get; set; }

    internal void SyncMuted(bool value)
    {
        if (IsMuted == value) return;
        _syncing = true;
        IsMuted = value;
        _syncing = false;
    }

    partial void OnIsMutedChanged(bool value)
    {
        if (_syncing) return;
        MobilePreferences.Current.SetHostNotificationMuted(HostId, value);
    }
}

/// <summary>
/// Focused mobile Preferences page pushed from the "Me" tab (Scheme 1 — zero duplication with Me tab):
/// appearance &amp; theme, terminal &amp; voice input, background anti-freeze recovery, and image cache management.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private static readonly int[] CacheLimitMbOptions = [64, 128, 256, 512];
    private static readonly int[] UpdateDeferDayOptions =
    [
        UpdateSettingValues.DeferImmediate,
        UpdateSettingValues.Defer3Days,
        UpdateSettingValues.Defer7Days,
        UpdateSettingValues.Defer14Days,
        UpdateSettingValues.Defer30Days,
    ];

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly MobileUpdater _updater;
    private bool _syncingPrefs;
    private Task? _refreshCacheTask;
    private bool _disposed;

    public SettingsViewModel(
        IRemoteWorkspace workspace,
        IAccountSession account,
        INavigator navigator,
        Action<Uri>? openBrowser = null,
        MobileUpdater? updater = null)
    {
        _ = account;
        _ = openBrowser;
        _workspace = workspace;
        _navigator = navigator;
        _updater = updater ?? MobileUpdater.Unsupported;
        LanHosts = [.. workspace.Hosts.Where(host => host.IsPaired && !host.IsCloud)
            .Select(host => (Host: host, Enabled: workspace.GetLanPreference(host.Id)))
            .Where(item => item.Enabled.HasValue)
            .Select(item => new LanPreferenceViewModel(workspace, item.Host, item.Enabled == true))];

        ThemeLabels = BuildThemeLabels();
        LanguageLabels = BuildLanguageLabels();
        UpdateDeferLabels = BuildUpdateDeferLabels();
        NotificationTierLabels = BuildNotificationTierLabels();

        CacheLimitLabels = [.. CacheLimitMbOptions.Select(mb => $"{mb} MB")];
        CacheUsageSummary = MobileLangResources.Get(MobileLangResourceKind.SettingsCacheUsageLoading);

        SyncFromPreferences();
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        MobileHost.Voice.Changed += OnVoiceChanged;
        MobileHost.Foregrounded += OnAppForegrounded;
        _updater.PropertyChanged += OnUpdaterPropertyChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        _ = RefreshCacheUsageAsync();
        _ = RefreshNotificationPermissionAsync();
    }

    public event Action<string>? ToastRequested;

    [ObservableProperty] public partial IReadOnlyList<string> ThemeLabels { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> LanguageLabels { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> UpdateDeferLabels { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> NotificationTierLabels { get; private set; }
    public IReadOnlyList<string> CacheLimitLabels { get; }

    [ObservableProperty] public partial int SelectedThemeIndex { get; set; }
    [ObservableProperty] public partial int SelectedLanguageIndex { get; set; }
    [ObservableProperty] public partial int SelectedUpdateDeferIndex { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowApprovalFailedToggles))]
    [NotifyPropertyChangedFor(nameof(ShowCompletedToggle))]
    public partial int SelectedNotificationTierIndex { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowQuietHoursWindow))]
    public partial bool QuietHoursEnabled { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuietHoursStartText), nameof(QuietHoursHintText))]
    public partial int QuietHoursStartHour { get; set; } = MobilePreferences.DefaultQuietHoursStartHour;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuietHoursEndText), nameof(QuietHoursHintText))]
    public partial int QuietHoursEndHour { get; set; } = MobilePreferences.DefaultQuietHoursEndHour;
    [ObservableProperty] public partial bool CompactDensity { get; set; }
    [ObservableProperty] public partial bool SuspendStreamInBackground { get; set; }
    [ObservableProperty] public partial bool SnapshotResyncOnResume { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowApprovalFailedToggles))]
    [NotifyPropertyChangedFor(nameof(ShowCompletedToggle))]
    [NotifyPropertyChangedFor(nameof(ShowQuietHoursWindow))]
    [NotifyPropertyChangedFor(nameof(ShowHostMuteSection))]
    public partial bool BackgroundNotificationsEnabled { get; set; }

    public ObservableCollection<MutedHostToggleViewModel> HostMuteRows { get; } = [];
    public IReadOnlyList<LanPreferenceViewModel> LanHosts { get; }
    public bool HasLanHosts => LanHosts.Count > 0;
    [ObservableProperty] public partial bool NotifyApprovals { get; set; }
    [ObservableProperty] public partial bool NotifyCompleted { get; set; }
    [ObservableProperty] public partial bool NotifyFailed { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotificationPermissionDenied))]
    public partial NotificationPermissionStatus NotificationPermissionStatus { get; private set; } = NotificationPermissionStatus.Unknown;
    [ObservableProperty] public partial double TerminalFontSize { get; set; }
    [ObservableProperty] public partial bool TerminalPasteConfirm { get; set; }
    [ObservableProperty] public partial bool IsProbing { get; set; }
    [ObservableProperty] public partial int SelectedCacheLimitIndex { get; set; }
    [ObservableProperty] public partial string CacheUsageSummary { get; private set; } = "";
    [ObservableProperty] public partial long CacheDiskBytes { get; private set; }
    [ObservableProperty] public partial long CacheMemoryBytes { get; private set; }
    [ObservableProperty] public partial bool IsLoadingCacheUsage { get; private set; }
    [ObservableProperty] public partial bool IsClearingCache { get; private set; }
    [ObservableProperty] public partial bool IsClearCacheConfirmOpen { get; set; }
    [ObservableProperty] public partial bool IsResetConfirmOpen { get; set; }

    public bool CanClearCache => !IsClearingCache && !IsLoadingCacheUsage && (CacheDiskBytes > 0 || CacheMemoryBytes > 0);
    public bool IsNotificationPermissionDenied => NotificationPermissionStatus == NotificationPermissionStatus.Denied;
    public bool ShowApprovalFailedToggles => BackgroundNotificationsEnabled && SelectedNotificationTierIndex != (int)MobileNotificationTier.Silent;
    public bool ShowCompletedToggle => BackgroundNotificationsEnabled && SelectedNotificationTierIndex == (int)MobileNotificationTier.All;
    public bool ShowQuietHoursWindow => BackgroundNotificationsEnabled && QuietHoursEnabled;
    public bool HasHostMuteRows => HostMuteRows.Count > 0;
    public bool ShowHostMuteSection => BackgroundNotificationsEnabled && HasHostMuteRows;
    public string QuietHoursStartText => $"{QuietHoursStartHour:00}:00";
    public string QuietHoursEndText => $"{QuietHoursEndHour:00}:00";
    public string QuietHoursHintText => MobileLangResources.Format(
        MobileLangResourceKind.SettingsQuietHoursHint,
        QuietHoursStartHour,
        QuietHoursEndHour);

    /// <summary>Unified single toggle for background stream suspension + single-snapshot resume recovery.</summary>
    public bool BackgroundAntiFreezeProtection
    {
        get => SuspendStreamInBackground && SnapshotResyncOnResume;
        set
        {
            SuspendStreamInBackground = value;
            SnapshotResyncOnResume = value;
            OnPropertyChanged();
        }
    }

    public string TerminalFontSizeText => $"{TerminalFontSize:0.#} pt";
    public string TerminalFontPreviewText => MobileLangResources.Format(MobileLangResourceKind.SettingsTerminalFontPreview, TerminalFontSizeText);
    public bool CanSmallerFont => TerminalFontSize > 8.05;
    public bool CanLargerFont => TerminalFontSize < 19.95;
    public bool IsVoiceSupported => MobileHost.Voice.IsSupported;
    public string VoiceEngineName => VoiceService.NameOf(MobileHost.Voice.Settings.Engine);
    public bool ShowSystemToolsSection => MobileHost.SystemTools.SupportsSettingsSection;
    public bool CanPinWidgets => MobileHost.SystemTools.CanPinWidgets;
    public bool CanAddControlTiles => MobileHost.SystemTools.CanAddControlTiles;
    public bool SupportsControlCenterGuide => MobileHost.SystemTools.SupportsControlCenterGuide;
    public bool IsUpdateSupported => _updater.IsSupported;
    public bool HasUpdateDeferHint => !string.IsNullOrWhiteSpace(_updater.DeferredHintText);
    public string? UpdateDeferHintText => _updater.DeferredHintText;

    public string AppVersionText =>
        typeof(SettingsViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "1.0.0";
    public string VersionFooterText => $"Octopus v{AppVersionText}";

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (_syncingPrefs) return;
        var mode = value switch
        {
            1 => MobileThemeMode.Dark,
            2 => MobileThemeMode.Light,
            _ => MobileThemeMode.System,
        };
        MobilePreferences.Current.ThemeMode = mode;
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (_syncingPrefs) return;
        var mode = value switch
        {
            1 => MobileLanguageMode.ZhCN,
            2 => MobileLanguageMode.EnUS,
            _ => MobileLanguageMode.System,
        };
        MobilePreferences.Current.LanguageMode = mode;
    }

    partial void OnSelectedUpdateDeferIndexChanged(int value)
    {
        if (_syncingPrefs || value < 0 || value >= UpdateDeferDayOptions.Length) return;
        MobilePreferences.Current.UpdateDeferDays = UpdateDeferDayOptions[value];
    }

    partial void OnSelectedNotificationTierIndexChanged(int value)
    {
        if (_syncingPrefs) return;
        var tier = value switch
        {
            1 => MobileNotificationTier.ActionRequiredOnly,
            2 => MobileNotificationTier.Silent,
            _ => MobileNotificationTier.All,
        };
        MobilePreferences.Current.NotificationTier = tier;
    }

    partial void OnQuietHoursEnabledChanged(bool value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.QuietHoursEnabled = value;
    }

    partial void OnQuietHoursStartHourChanged(int value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.QuietHoursStartHour = value;
    }

    partial void OnQuietHoursEndHourChanged(int value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.QuietHoursEndHour = value;
    }

    [RelayCommand]
    private void StepQuietHoursStartBackward() => QuietHoursStartHour = (QuietHoursStartHour + 23) % 24;

    [RelayCommand]
    private void StepQuietHoursStartForward() => QuietHoursStartHour = (QuietHoursStartHour + 1) % 24;

    [RelayCommand]
    private void StepQuietHoursEndBackward() => QuietHoursEndHour = (QuietHoursEndHour + 23) % 24;

    [RelayCommand]
    private void StepQuietHoursEndForward() => QuietHoursEndHour = (QuietHoursEndHour + 1) % 24;

    partial void OnCompactDensityChanged(bool value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.CompactDensity = value;
    }

    partial void OnSuspendStreamInBackgroundChanged(bool value)
    {
        if (!_syncingPrefs) MobilePreferences.Current.SuspendStreamInBackground = value;
        OnPropertyChanged(nameof(BackgroundAntiFreezeProtection));
    }

    partial void OnSnapshotResyncOnResumeChanged(bool value)
    {
        if (!_syncingPrefs) MobilePreferences.Current.SnapshotResyncOnResume = value;
        OnPropertyChanged(nameof(BackgroundAntiFreezeProtection));
    }

    partial void OnBackgroundNotificationsEnabledChanged(bool value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.BackgroundNotificationsEnabled = value;
        if (value)
        {
            _ = RequestNotificationPermissionAsync();
        }
    }

    partial void OnNotifyApprovalsChanged(bool value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.NotifyApprovals = value;
    }

    partial void OnNotifyCompletedChanged(bool value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.NotifyCompleted = value;
    }

    partial void OnNotifyFailedChanged(bool value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.NotifyFailed = value;
    }

    public async Task RefreshNotificationPermissionAsync()
    {
        try
        {
            var status = await MobileHost.Notifications.GetPermissionStatusAsync().ConfigureAwait(false);
            if (_disposed) return;
            await OnUiAsync(() =>
            {
                if (!_disposed) NotificationPermissionStatus = status;
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async Task RequestNotificationPermissionAsync()
    {
        try
        {
            var status = await MobileHost.Notifications.RequestPermissionAsync().ConfigureAwait(false);
            if (_disposed) return;
            await OnUiAsync(() =>
            {
                if (_disposed) return;
                NotificationPermissionStatus = status;
                if (status == NotificationPermissionStatus.Denied)
                {
                    ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationPermissionDenied));
                }
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    partial void OnTerminalPasteConfirmChanged(bool value)
    {
        if (_syncingPrefs) return;
        MobilePreferences.Current.TerminalPasteConfirm = value;
    }

    partial void OnTerminalFontSizeChanged(double value)
    {
        if (!_syncingPrefs) MobilePreferences.Current.TerminalFontSize = value;
        OnPropertyChanged(nameof(TerminalFontSizeText));
        OnPropertyChanged(nameof(TerminalFontPreviewText));
        OnPropertyChanged(nameof(CanSmallerFont));
        OnPropertyChanged(nameof(CanLargerFont));
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void SmallerFont() => TerminalFontSize = Math.Max(8, TerminalFontSize - 1);

    [RelayCommand]
    private void LargerFont() => TerminalFontSize = Math.Min(20, TerminalFontSize + 1);

    [RelayCommand]
    private void OpenVoiceSettings() => _navigator.ShowVoiceSettings();

    [RelayCommand]
    private Task PinStatusWidgetAsync() => PinWidgetCoreAsync(MobileWidgetKind.StatusBar4x1);

    [RelayCommand]
    private Task PinQuickToolsWidgetAsync() => PinWidgetCoreAsync(MobileWidgetKind.QuickTools2x2);

    [RelayCommand]
    private Task PinDashboardWidgetAsync() => PinWidgetCoreAsync(MobileWidgetKind.FleetDashboard4x2);

    [RelayCommand]
    private Task AddDispatchTileAsync() => AddControlTileCoreAsync(MobileControlTileKind.QuickDispatch);

    [RelayCommand]
    private Task AddStatusTileAsync() => AddControlTileCoreAsync(MobileControlTileKind.FleetStatus);

    [RelayCommand]
    private Task AddMuteTileAsync() => AddControlTileCoreAsync(MobileControlTileKind.MuteToggle);

    [RelayCommand]
    private void RefreshSystemTools()
    {
        MobileHost.RefreshLiveStatus();
        MobileHost.SystemTools.RefreshSystemTools();
        ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsSystemToolsRefreshed));
    }

    private async Task PinWidgetCoreAsync(MobileWidgetKind kind)
    {
        MobileHost.RefreshLiveStatus();
        var result = await MobileHost.SystemTools.RequestPinWidgetAsync(kind);
        var messageKey = result == MobileSystemToolActionResult.Requested
            ? MobileLangResourceKind.SettingsSystemToolsPinRequested
            : MobileLangResourceKind.SettingsSystemToolsPinManualGuide;
        ToastRequested?.Invoke(MobileLangResources.Get(messageKey));
    }

    private async Task AddControlTileCoreAsync(MobileControlTileKind kind)
    {
        MobileHost.RefreshLiveStatus();
        var result = await MobileHost.SystemTools.RequestAddControlTileAsync(kind);
        var messageKey = result == MobileSystemToolActionResult.Requested
            ? MobileLangResourceKind.SettingsSystemToolsTileRequested
            : MobileLangResourceKind.SettingsSystemToolsTileManualGuide;
        ToastRequested?.Invoke(MobileLangResources.Get(messageKey));
    }

    [RelayCommand]
    private async Task ProbeHostsNowAsync()
    {
        if (IsProbing) return;
        IsProbing = true;
        try
        {
            _workspace.OnAppForegrounded();
            await _workspace.RefreshAsync();
            ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsProbeDone));
        }
        catch (IOException e)
        {
            ToastRequested?.Invoke(e.Message);
        }
        finally
        {
            IsProbing = false;
        }
    }

    partial void OnCacheDiskBytesChanged(long value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnCacheMemoryBytesChanged(long value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnIsLoadingCacheUsageChanged(bool value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnIsClearingCacheChanged(bool value) => OnPropertyChanged(nameof(CanClearCache));

    partial void OnSelectedCacheLimitIndexChanged(int value)
    {
        if (_syncingPrefs || value < 0 || value >= CacheLimitMbOptions.Length) return;
        var maxMb = CacheLimitMbOptions[value];
        MobilePreferences.Current.MarkdownImageCacheMaxMb = maxMb;
        _ = ApplyCacheLimitAsync(maxMb);
    }

    [RelayCommand]
    public Task RefreshCacheUsageAsync()
    {
        if (_refreshCacheTask is { IsCompleted: false } inflight) return inflight;
        var task = RefreshCacheUsageCoreAsync();
        _refreshCacheTask = task;
        return task;
    }

    private async Task RefreshCacheUsageCoreAsync()
    {
        IsLoadingCacheUsage = true;
        try
        {
            var pipeline = MobileMarkdownImagePipeline.Resolve(_workspace);
            var usage = await pipeline.GetUsageAsync().ConfigureAwait(false);
            await OnUiAsync(() => ApplyUsageSnapshot(usage)).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsLoadingCacheUsage = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void RequestClearImageCache()
    {
        if (!CanClearCache) return;
        IsClearCacheConfirmOpen = true;
    }

    [RelayCommand]
    public async Task ClearImageCacheAsync()
    {
        IsClearCacheConfirmOpen = false;
        if (IsClearingCache) return;
        IsClearingCache = true;
        try
        {
            var pipeline = MobileMarkdownImagePipeline.Resolve(_workspace);
            await pipeline.ClearCacheAsync().ConfigureAwait(false);
            var usage = await pipeline.GetUsageAsync().ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                ApplyUsageSnapshot(usage);
                ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsCacheCleared));
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsClearingCache = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void RequestResetDefaults() => IsResetConfirmOpen = true;

    [RelayCommand]
    private void ResetDefaults()
    {
        IsResetConfirmOpen = false;
        MobilePreferences.Current.ThemeMode = MobileThemeMode.System;
        MobilePreferences.Current.LanguageMode = MobileLanguageMode.System;
        MobilePreferences.Current.CompactDensity = true;
        MobilePreferences.Current.SuspendStreamInBackground = true;
        MobilePreferences.Current.SnapshotResyncOnResume = true;
        MobilePreferences.Current.BackgroundNotificationsEnabled = true;
        MobilePreferences.Current.NotifyApprovals = true;
        MobilePreferences.Current.NotifyCompleted = true;
        MobilePreferences.Current.NotifyFailed = true;
        MobilePreferences.Current.TerminalFontSize = 12;
        MobilePreferences.Current.TerminalPasteConfirm = true;
        MobilePreferences.Current.MarkdownImageCacheMaxMb = MobilePreferences.DefaultImageCacheMaxMb;
        MobilePreferences.Current.UpdateDeferDays = UpdateSettingValues.DeferImmediate;
        MobilePreferences.Current.UpdateDeferredUntil = null;
        _ = ApplyCacheLimitAsync(MobilePreferences.DefaultImageCacheMaxMb);
        ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.SettingsResetDone));
    }

    private async Task ApplyCacheLimitAsync(int maxMb)
    {
        var pipeline = MobileMarkdownImagePipeline.Resolve(_workspace);
        await pipeline.SetMaxDiskCacheMbAsync(maxMb).ConfigureAwait(false);
        var usage = await pipeline.GetUsageAsync().ConfigureAwait(false);
        await OnUiAsync(() => ApplyUsageSnapshot(usage)).ConfigureAwait(false);
    }

    private void ApplyUsageSnapshot(MobileCacheUsage usage)
    {
        CacheDiskBytes = usage.DiskBytes;
        CacheMemoryBytes = usage.MemoryBytes;
        CacheUsageSummary = MobileLangResources.Format(
            MobileLangResourceKind.SettingsCacheUsageSummary,
            RemoteMarkdownImageUri.FormatBytes(usage.DiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.MaxDiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.MemoryBytes));
    }

    private void SyncFromPreferences()
    {
        _syncingPrefs = true;
        try
        {
            var prefs = MobilePreferences.Current;
            SelectedThemeIndex = (int)prefs.ThemeMode;
            SelectedLanguageIndex = (int)prefs.LanguageMode;
            CompactDensity = prefs.CompactDensity;
            SuspendStreamInBackground = prefs.SuspendStreamInBackground;
            SnapshotResyncOnResume = prefs.SnapshotResyncOnResume;
            BackgroundNotificationsEnabled = prefs.BackgroundNotificationsEnabled;
            SelectedNotificationTierIndex = (int)prefs.NotificationTier;
            QuietHoursEnabled = prefs.QuietHoursEnabled;
            QuietHoursStartHour = prefs.QuietHoursStartHour;
            QuietHoursEndHour = prefs.QuietHoursEndHour;
            SyncHostMuteRows(prefs);
            NotifyApprovals = prefs.NotifyApprovals;
            NotifyCompleted = prefs.NotifyCompleted;
            NotifyFailed = prefs.NotifyFailed;
            TerminalFontSize = prefs.TerminalFontSize;
            TerminalPasteConfirm = prefs.TerminalPasteConfirm;
            SelectedCacheLimitIndex = IndexOfCacheLimit(prefs.MarkdownImageCacheMaxMb);
            SelectedUpdateDeferIndex = IndexOfUpdateDeferDays(prefs.UpdateDeferDays);
            OnPropertyChanged(nameof(BackgroundAntiFreezeProtection));
            OnPropertyChanged(nameof(QuietHoursHintText));
            OnPropertyChanged(nameof(HasUpdateDeferHint));
            OnPropertyChanged(nameof(UpdateDeferHintText));
        }
        finally
        {
            _syncingPrefs = false;
        }
    }

    private static int IndexOfCacheLimit(int maxMb)
    {
        var bestIdx = 1;
        var bestDiff = int.MaxValue;
        for (var i = 0; i < CacheLimitMbOptions.Length; i++)
        {
            var diff = Math.Abs(CacheLimitMbOptions[i] - maxMb);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static int IndexOfUpdateDeferDays(int days)
    {
        var normalized = UpdateSettingValues.NormalizeDeferDays(days);
        var idx = Array.IndexOf(UpdateDeferDayOptions, normalized);
        return idx >= 0 ? idx : 0;
    }

    private void SyncHostMuteRows(MobilePreferences prefs)
    {
        var pairedHosts = _workspace.Hosts.Where(h => h.IsPaired).ToList();
        var existingById = HostMuteRows.ToDictionary(r => r.HostId, StringComparer.Ordinal);
        List<MutedHostToggleViewModel> next = [];
        foreach (var host in pairedHosts)
        {
            var isMuted = prefs.IsHostNotificationMuted(host.Id);
            if (existingById.TryGetValue(host.Id, out var row))
            {
                row.SyncMuted(isMuted);
                next.Add(row);
            }
            else
            {
                next.Add(new MutedHostToggleViewModel(host, isMuted));
            }
        }
        MobileCollectionSync.SyncByReference(HostMuteRows, next);
        OnPropertyChanged(nameof(HasHostMuteRows));
        OnPropertyChanged(nameof(ShowHostMuteSection));
    }

    private static Task OnUiAsync(Action action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private void OnPreferencesChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(SyncFromPreferences);
    private void OnVoiceChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(VoiceEngineName)));
    private void OnAppForegrounded() => _ = RefreshNotificationPermissionAsync();
    private void OnUpdaterPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MobileUpdater.DeferredHintText) or nameof(MobileUpdater.EffectiveDeferredUntil) or nameof(MobileUpdater.IsDeferred))
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                OnPropertyChanged(nameof(HasUpdateDeferHint));
                OnPropertyChanged(nameof(UpdateDeferHintText));
            });
        }
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        void RefreshLabels()
        {
            _syncingPrefs = true;
            try
            {
                var prefs = MobilePreferences.Current;
                ThemeLabels = BuildThemeLabels();
                LanguageLabels = BuildLanguageLabels();
                UpdateDeferLabels = BuildUpdateDeferLabels();
                NotificationTierLabels = BuildNotificationTierLabels();
                SelectedThemeIndex = (int)prefs.ThemeMode;
                SelectedLanguageIndex = (int)prefs.LanguageMode;
                SelectedUpdateDeferIndex = IndexOfUpdateDeferDays(prefs.UpdateDeferDays);
                SelectedNotificationTierIndex = (int)prefs.NotificationTier;
                OnPropertyChanged(nameof(SelectedThemeIndex));
                OnPropertyChanged(nameof(SelectedLanguageIndex));
                OnPropertyChanged(nameof(SelectedUpdateDeferIndex));
                OnPropertyChanged(nameof(SelectedNotificationTierIndex));
            }
            finally
            {
                _syncingPrefs = false;
            }
            OnPropertyChanged(nameof(TerminalFontPreviewText));
            OnPropertyChanged(nameof(QuietHoursHintText));
            OnPropertyChanged(nameof(VoiceEngineName));
            OnPropertyChanged(nameof(HasUpdateDeferHint));
            OnPropertyChanged(nameof(UpdateDeferHintText));
            _ = RefreshCacheUsageAsync();
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) RefreshLabels();
        else Avalonia.Threading.Dispatcher.UIThread.Post(RefreshLabels);
    }

    private static IReadOnlyList<string> BuildThemeLabels() =>
    [
        MobileLangResources.Get(MobileLangResourceKind.SettingsThemeSystem),
        MobileLangResources.Get(MobileLangResourceKind.SettingsThemeDark),
        MobileLangResources.Get(MobileLangResourceKind.SettingsThemeLight),
    ];

    private static IReadOnlyList<string> BuildLanguageLabels() =>
    [
        MobileLangResources.Get(MobileLangResourceKind.SettingsLanguageSystem),
        "简体中文",
        "English",
    ];

    private static IReadOnlyList<string> BuildUpdateDeferLabels() =>
    [
        MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDeferImmediate),
        MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer3Days),
        MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer7Days),
        MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer14Days),
        MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer30Days),
    ];

    private static IReadOnlyList<string> BuildNotificationTierLabels() =>
    [
        MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierAll),
        MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierActionOnly),
        MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierSilent),
    ];

    public void Dispose()
    {
        _disposed = true;
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        MobileHost.Voice.Changed -= OnVoiceChanged;
        MobileHost.Foregrounded -= OnAppForegrounded;
        _updater.PropertyChanged -= OnUpdaterPropertyChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
