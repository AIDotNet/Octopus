using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Remote;

/// <summary>Page state machine for <see cref="RemoteHostSettingsViewModel"/>.</summary>
public enum RemoteHostSettingsState
{
    NoHosts,
    HostOffline,
    HostConnecting,
    UnsupportedHost,
    Loading,
    Loaded,
    Error,
}

/// <summary>Step of the inline "Push Local Config to Host" flow (Phase 2A, <c>host.configSync</c>).</summary>
public enum RemoteConfigPushStep
{
    Select,
    Preview,
    Done,
}

internal sealed record RemoteHostTargetInfo(
    string Id,
    string Name,
    bool IsCloud,
    bool IsHeadless,
    RemoteHostState ConnectionState,
    bool SupportsHostSettings,
    bool SupportsHostConfigSync,
    string? CloudMachineId = null,
    string? CloudMachineState = null,
    string? CloudWakeStage = null,
    string? ConnectionError = null);

internal interface IRemoteHostSettingsGateway
{
    event Action? Changed;

    IReadOnlyList<RemoteHostTargetInfo> ListHosts();
    Task ConnectHostAsync(RemoteHostTargetInfo host, CancellationToken cancellationToken = default);
    Task RefreshAgentsAsync(string hostId, CancellationToken cancellationToken = default);
    Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(string hostId, CancellationToken cancellationToken = default);
    Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(string hostId, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default);
    Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(string hostId, CancellationToken cancellationToken = default);
    Task<ConfigUploadFinishedMessage> UploadConfigSnapshotAsync(string hostId, string archivePath, IProgress<double>? progress = null, CancellationToken cancellationToken = default);
    Task<ConfigPreviewResponseMessage> PreviewConfigImportAsync(string hostId, string uploadId, CancellationToken cancellationToken = default);
    Task<ConfigApplyResponseMessage> ApplyConfigImportAsync(string hostId, ConfigApplyRequestMessage request, CancellationToken cancellationToken = default);
}

internal sealed class RuntimeRemoteHostSettingsGateway : IRemoteHostSettingsGateway, IDisposable
{
    private readonly RemoteClientRuntime _runtime;
    private readonly CloudAutoStartService? _cloud;

    public RuntimeRemoteHostSettingsGateway(RemoteClientRuntime runtime, CloudAutoStartService? cloud)
    {
        _runtime = runtime;
        _cloud = cloud;
        _runtime.StateChanged += OnStateChanged;
        _runtime.Hosts.Changed += OnHostsChanged;
        _cloud?.Changed += OnHostsChanged;
    }

    public event Action? Changed;

    public IReadOnlyList<RemoteHostTargetInfo> ListHosts()
    {
        var list = new List<RemoteHostTargetInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (_cloud?.Machine is { DeviceId: { Length: > 0 } cloudDeviceId } machine)
        {
            seen.Add(cloudDeviceId);
            list.Add(BuildTarget(cloudDeviceId, machine.Name, isCloud: true, machine));
        }

        foreach (var peer in _runtime.Hosts.Peers.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (!seen.Add(peer.Id)) continue;
            var isCloud = _runtime.IsCloudHost(peer.Id) || peer.Kind == DeviceKind.Cloud || peer.Via == PairedVia.Account;
            list.Add(BuildTarget(peer.Id, peer.Name, isCloud, isCloud ? _cloud?.Machine : null));
        }

        return list;
    }

    public async Task ConnectHostAsync(RemoteHostTargetInfo host, CancellationToken cancellationToken = default)
    {
        if (host.IsCloud && _cloud is not null)
        {
            if (string.Equals(host.CloudMachineState, "hibernated", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(host.CloudMachineId))
            {
                await _cloud.WakeAndConnectAsync(host.CloudMachineId, cancellationToken).ConfigureAwait(false);
                return;
            }
            await _cloud.ConnectCloudHostAsync(host.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _runtime.ConnectAsync(host.Id).ConfigureAwait(false);
    }

    public Task RefreshAgentsAsync(string hostId, CancellationToken cancellationToken = default) =>
        RequireClient(hostId).ListAgentsAsync(rescan: true, cancellationToken);

    public Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(string hostId, CancellationToken cancellationToken = default) =>
        RequireClient(hostId).GetHostSettingsAsync(cancellationToken);

    public Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(string hostId, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default) =>
        RequireClient(hostId).UpdateHostSettingsAsync(update, cancellationToken);

    public Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(string hostId, CancellationToken cancellationToken = default) =>
        RequireClient(hostId).RunWorkspaceCleanupAsync(cancellationToken);

    public Task<ConfigUploadFinishedMessage> UploadConfigSnapshotAsync(string hostId, string archivePath, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        RequireClient(hostId).UploadConfigSnapshotAsync(archivePath, progress, cancellationToken);

    public Task<ConfigPreviewResponseMessage> PreviewConfigImportAsync(string hostId, string uploadId, CancellationToken cancellationToken = default) =>
        RequireClient(hostId).PreviewConfigImportAsync(uploadId, cancellationToken);

    public Task<ConfigApplyResponseMessage> ApplyConfigImportAsync(string hostId, ConfigApplyRequestMessage request, CancellationToken cancellationToken = default) =>
        RequireClient(hostId).ApplyConfigImportAsync(request, cancellationToken);

    public void Dispose()
    {
        _runtime.StateChanged -= OnStateChanged;
        _runtime.Hosts.Changed -= OnHostsChanged;
        _cloud?.Changed -= OnHostsChanged;
    }

    private RemoteHostClient RequireClient(string hostId) =>
        _runtime.ClientOf(hostId) ?? throw new IOException("The selected remote host is not connected.");

    private RemoteHostTargetInfo BuildTarget(
        string hostId,
        string name,
        bool isCloud,
        Octopus.Remote.Relay.CloudMachineInfo? cloudMachine)
    {
        var state = _runtime.StateOf(hostId);
        var client = _runtime.ClientOf(hostId);
        var cloudState = cloudMachine?.State;
        if (isCloud && state == RemoteHostState.Disconnected && cloudState is "provisioning" or "starting")
        {
            state = RemoteHostState.Connecting;
        }

        var isHeadless = isCloud || (client is not null && string.IsNullOrWhiteSpace(client.HostHello.TerminalBuild));
        var wakeStage = isCloud ? (_cloud?.ActiveWakeProgress?.Stage ?? cloudMachine?.Stage) : null;

        return new RemoteHostTargetInfo(
            Id: hostId,
            Name: name,
            IsCloud: isCloud,
            IsHeadless: isHeadless,
            ConnectionState: state,
            SupportsHostSettings: client?.SupportsHostSettings == true,
            SupportsHostConfigSync: client?.SupportsHostConfigSync == true,
            CloudMachineId: cloudMachine?.Id,
            CloudMachineState: cloudState,
            CloudWakeStage: wakeStage,
            ConnectionError: state == RemoteHostState.Connected ? null : _runtime.ErrorOf(hostId));
    }

    private void OnStateChanged(string _) => Changed?.Invoke();
    private void OnHostsChanged() => Changed?.Invoke();
}

public sealed partial class RemoteAgentSettingRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly bool _ready;

    public RemoteAgentSettingRowViewModel(HostAgentSettingMessage agent, Func<string, bool, Task> onToggle)
    {
        Agent = agent;
        _onToggle = onToggle;
        IsEnabled = agent.Enabled;
        _ready = true;
    }

    public HostAgentSettingMessage Agent { get; }
    public string Id => Agent.Id;
    public string Name => Agent.Name;
    public bool Installed => Agent.Installed;
    public bool SupportsAcp => Agent.SupportsAcp;

    public string Subtitle
    {
        get
        {
            if (!Agent.Installed) return AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsAgentNotInstalled);
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Agent.Version)) parts.Add($"v{Agent.Version}");
            if (!string.IsNullOrWhiteSpace(Agent.DefaultModel)) parts.Add(Agent.DefaultModel!);
            return parts.Count > 0 ? string.Join(" · ", parts) : Agent.Id;
        }
    }

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready) _ = _onToggle(Agent.Id, value);
    }
}

public sealed partial class RemoteProviderSettingRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly bool _ready;

    public RemoteProviderSettingRowViewModel(HostProviderSummaryMessage provider, Func<string, bool, Task> onToggle)
    {
        Provider = provider;
        _onToggle = onToggle;
        IsEnabled = provider.Enabled;
        _ready = true;
    }

    public HostProviderSummaryMessage Provider { get; }
    public string Id => Provider.Id;
    public string Name => Provider.Name;
    public string Protocol => Provider.Protocol;
    public string? BaseUrl => Provider.BaseUrl;
    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
    public bool HasSecret => Provider.HasSecret;
    public bool AllowRemoteTunnel => Provider.AllowRemoteTunnel;
    public string MetaText => $"{Provider.Protocol} · {AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsProviderModelsCount, Provider.ModelCount)}";

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready) _ = _onToggle(Provider.Id, value);
    }
}

public sealed partial class RemotePluginSettingRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly bool _ready;

    public RemotePluginSettingRowViewModel(HostPluginSummaryMessage plugin, Func<string, bool, Task> onToggle)
    {
        Plugin = plugin;
        _onToggle = onToggle;
        IsEnabled = plugin.Enabled;
        _ready = true;
    }

    public HostPluginSummaryMessage Plugin { get; }
    public string Id => Plugin.Id;
    public string Name => Plugin.Name;
    public string Subtitle => $"{Plugin.Version} · {Plugin.Source} · {Plugin.State}";
    public string? LastError => Plugin.LastError;
    public bool HasError => !string.IsNullOrWhiteSpace(Plugin.LastError);

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready) _ = _onToggle(Plugin.Id, value);
    }
}

public sealed partial class RemoteConfigReauthRowViewModel : ObservableObject
{
    public RemoteConfigReauthRowViewModel(ConfigReauthItemMessage item)
    {
        Category = item.Category;
        Id = item.Id;
        DisplayName = item.DisplayName;
        Reason = item.Reason;
    }

    public string Category { get; }
    public string Id { get; }
    public string DisplayName { get; }
    public string Reason { get; }

    [ObservableProperty] public partial bool IsDone { get; set; }
}

/// <summary>
/// Desktop Remote Host Settings Hub (Issue #242): manages Octopus Cloud and paired Desktop/CLI hosts
/// live over <c>host/settings/*</c> and supports selective secret-free config snapshot push over <c>host/config/*</c>.
/// </summary>
public sealed partial class RemoteHostSettingsViewModel : ObservableObject, IDisposable
{
    private const string DefaultAgentAutoValue = "__auto__";
    private const string PushModeMerge = "merge";
    private const string PushModeOverwrite = "overwrite";
    private static readonly int[] CleanupDayPresets = [7, 14, 30, 60, 90];

    private readonly IRemoteHostSettingsGateway _gateway;
    private readonly RemoteHostSettingsBridge _bridge;
    private readonly IDialogService? _dialogs;
    private readonly ISettingsNavigator? _navigator;
    private readonly IConfigBackupService? _configBackup;
    private readonly bool _ownsGateway;
    private readonly SynchronizationContext? _creatorSyncContext = SynchronizationContext.Current;
    private readonly SemaphoreSlim _updateGate = new(1, 1);

    private List<RemoteHostTargetInfo> _hosts = [];
    private HostSettingsSnapshotMessage? _lastSnapshot;
    private string? _loadedHostId;
    private int _loadGeneration;
    private bool _applyingSnapshot;
    private bool _syncingHosts;
    private bool _disposed;

    public RemoteHostSettingsViewModel(
        RemoteClientRuntime runtime,
        RemoteHostSettingsBridge bridge,
        CloudAutoStartService? cloud = null,
        IDialogService? dialogs = null,
        ISettingsNavigator? navigator = null,
        IConfigBackupService? configBackup = null)
        : this(new RuntimeRemoteHostSettingsGateway(runtime, cloud), bridge, dialogs, navigator, configBackup, ownsGateway: true)
    {
    }

    internal RemoteHostSettingsViewModel(
        IRemoteHostSettingsGateway gateway,
        RemoteHostSettingsBridge bridge,
        IDialogService? dialogs = null,
        ISettingsNavigator? navigator = null,
        IConfigBackupService? configBackup = null,
        bool ownsGateway = false)
    {
        _gateway = gateway;
        _bridge = bridge;
        _dialogs = dialogs;
        _navigator = navigator;
        _configBackup = configBackup;
        _ownsGateway = ownsGateway;

        RebuildStaticOptions();

        _gateway.Changed += OnGatewayChanged;
        _bridge.HostRequested += OnHostRequested;
        ArcLanguage.Changed += OnLanguageChanged;

        var pendingHost = _bridge.TakePending();
        RefreshHosts(preferredHostId: pendingHost);
    }

    // ---- Host Switcher & State Machine ----

    [ObservableProperty] public partial IReadOnlyList<SelectOption> HostOptions { get; private set; } = [];
    [ObservableProperty] public partial string? SelectedHostId { get; set; }
    [ObservableProperty] public partial RemoteHostSettingsState State { get; private set; } = RemoteHostSettingsState.NoHosts;
    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial string? UpdateErrorMessage { get; private set; }
    [ObservableProperty] public partial string? StatusNotice { get; private set; }
    [ObservableProperty] public partial bool IsRefreshing { get; private set; }
    [ObservableProperty] public partial bool IsRunningCleanup { get; private set; }
    [ObservableProperty] public partial bool IsCleanupSupported { get; private set; } = true;
    [ObservableProperty] public partial bool IsConnectingActionBusy { get; private set; }

    private RemoteHostTargetInfo? SelectedHost =>
        SelectedHostId is { Length: > 0 } id
            ? _hosts.FirstOrDefault(h => string.Equals(h.Id, id, StringComparison.Ordinal))
            : null;

    public bool HasHosts => _hosts.Count > 0;
    public bool IsNoHosts => State == RemoteHostSettingsState.NoHosts;
    public bool IsHostOffline => State == RemoteHostSettingsState.HostOffline;
    public bool IsHostConnecting => State == RemoteHostSettingsState.HostConnecting;
    public bool IsUnsupportedHost => State == RemoteHostSettingsState.UnsupportedHost;
    public bool IsLoading => State == RemoteHostSettingsState.Loading;
    public bool IsLoaded => State == RemoteHostSettingsState.Loaded;
    public bool IsError => State == RemoteHostSettingsState.Error;
    public bool HasUpdateError => !string.IsNullOrWhiteSpace(UpdateErrorMessage);
    public bool HasStatusNotice => !string.IsNullOrWhiteSpace(StatusNotice);

    public string SelectedHostName => SelectedHost?.Name ?? "";
    public bool IsSelectedHostCloud => SelectedHost?.IsCloud == true;
    public bool IsSelectedHostHeadless => SelectedHost?.IsHeadless == true;
    public bool IsHeadlessOrCloudHost => IsSelectedHostCloud || IsSelectedHostHeadless;
    public bool ShowDesktopGuiRows => !IsHeadlessOrCloudHost;
    public bool ShowCloudBadge => IsSelectedHostCloud;
    public bool ShowHeadlessBadge => !IsSelectedHostCloud && IsSelectedHostHeadless;
    public bool ShowDesktopBadge => SelectedHost is not null && !IsHeadlessOrCloudHost;
    public bool SupportsConfigSync => SelectedHost?.SupportsHostConfigSync == true;
    public bool CanPushConfig => IsLoaded && SupportsConfigSync && _configBackup is not null && !IsConfigPushBusy;
    public bool ShowConfigPushUnsupportedNotice => IsLoaded && !SupportsConfigSync;

    public string OfflineTitle => AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsOfflineTitle, SelectedHostName);
    public string OfflineBody => IsSelectedHostCloud && string.Equals(SelectedHost?.CloudMachineState, "hibernated", StringComparison.OrdinalIgnoreCase)
        ? AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsCloudHibernatedBody)
        : AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsOfflineBody);
    public string ConnectActionText => IsSelectedHostCloud && string.Equals(SelectedHost?.CloudMachineState, "hibernated", StringComparison.OrdinalIgnoreCase)
        ? AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsWakeCloud)
        : AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsConnect);
    public string ConnectingTitle => AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsConnectingTitle, SelectedHostName);
    public string ConnectingBody => SelectedHost is { IsCloud: true, CloudWakeStage: { Length: > 0 } stage }
        ? DeviceSwitcherViewModel.FormatCloudStage(stage)
        : AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsConnectingBody);
    public string UnsupportedBody => AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsUnsupportedBody, SelectedHostName);
    public string LoadingText => AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsLoading, SelectedHostName);

    // ---- Section 1: Agents & Collab ----

    [ObservableProperty] public partial IReadOnlyList<SelectOption> DefaultAgentOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> SurfaceOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> PermissionOptions { get; private set; } = [];
    [ObservableProperty] public partial string DefaultAgentId { get; set; } = DefaultAgentAutoValue;
    [ObservableProperty] public partial string DefaultSurface { get; set; } = "gui";
    [ObservableProperty] public partial string DefaultPermission { get; set; } = PermissionModes.Default;
    [ObservableProperty] public partial bool UseSystemProxy { get; set; }
    [ObservableProperty] public partial bool CollabEnabled { get; set; }
    [ObservableProperty] public partial bool AllowRemoteHosts { get; set; }
    public ObservableCollection<RemoteAgentSettingRowViewModel> Agents { get; } = [];

    // ---- Section 2: Model Providers ----

    public ObservableCollection<RemoteProviderSettingRowViewModel> Providers { get; } = [];
    public bool HasProviders => Providers.Count > 0;
    public bool HasNoProviders => IsLoaded && Providers.Count == 0;

    // ---- Section 3: General & Terminal ----

    [ObservableProperty] public partial IReadOnlyList<SelectOption> ThemeOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SelectOption> DensityOptions { get; private set; } = [];
    [ObservableProperty] public partial string Theme { get; set; } = "system";
    [ObservableProperty] public partial string Density { get; set; } = "compact";
    [ObservableProperty] public partial bool LaunchAtLogin { get; set; }
    [ObservableProperty] public partial bool CloseToTray { get; set; }
    [ObservableProperty] public partial double TerminalFontSize { get; set; } = 13;
    [ObservableProperty] public partial bool RestoreItemsOnStartup { get; set; }
    [ObservableProperty] public partial bool ResumeAgentsOnRestart { get; set; }
    [ObservableProperty] public partial bool ConfirmMultilinePaste { get; set; } = true;
    [ObservableProperty] public partial string HostShell { get; private set; } = "";
    [ObservableProperty] public partial int HostScrollbackLines { get; private set; } = 10000;
    [ObservableProperty] public partial string HostUpdateChannel { get; private set; } = "stable";

    public string TerminalFontSizeText => $"{TerminalFontSize:0.#} pt";
    public bool CanDecreaseTerminalFont => TerminalFontSize > 8;
    public bool CanIncreaseTerminalFont => TerminalFontSize < 28;
    public string HostScrollbackText => HostScrollbackLines.ToString();

    // ---- Section 4: Workspace Auto-Cleanup ----

    [ObservableProperty] public partial IReadOnlyList<SelectOption> CleanupInactiveDaysOptions { get; private set; } = [];
    [ObservableProperty] public partial bool CleanupDeleteMerged { get; set; }
    [ObservableProperty] public partial bool CleanupDeleteUnchanged { get; set; }
    [ObservableProperty] public partial bool CleanupDeleteInactive { get; set; }
    [ObservableProperty] public partial string CleanupInactiveDays { get; set; } = "14";
    [ObservableProperty] public partial int CleanupCandidateCount { get; private set; }
    [ObservableProperty] public partial string? CleanupLastSummary { get; private set; }

    public bool CanRunCleanup => IsLoaded && IsCleanupSupported && !IsRunningCleanup && CleanupCandidateCount > 0;
    public string CleanupSummaryText => !string.IsNullOrWhiteSpace(CleanupLastSummary)
        ? $"{AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsCleanupCandidates, CleanupCandidateCount)} · {CleanupLastSummary}"
        : AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsCleanupCandidates, CleanupCandidateCount);

    // ---- Section 5: Plugins ----

    public ObservableCollection<RemotePluginSettingRowViewModel> Plugins { get; } = [];
    public bool HasPlugins => Plugins.Count > 0;
    public bool HasNoPlugins => IsLoaded && Plugins.Count == 0;

    // ---- Search Visibility ----

    public bool ShowAgentsSection => IsLoaded && (Matches("agent", "collab", "proxy", "acp", "gui", "permission", "智能体", "协作", "代理", "权限") || MatchesAny(Agents.Select(a => a.Name)));
    public bool ShowProvidersSection => IsLoaded && (Matches("provider", "model", "api", "tunnel", "secret", "模型", "提供商", "密钥", "隧道") || MatchesAny(Providers.Select(p => p.Name)));
    public bool ShowGeneralSection => IsLoaded && Matches("general", "terminal", "theme", "density", "font", "shell", "paste", "tray", "startup", "通用", "终端", "主题", "字号", "粘贴", "托盘");
    public bool ShowCleanupSection => IsLoaded && Matches("cleanup", "workspace", "worktree", "branch", "inactive", "清理", "工作区", "分支");
    public bool ShowPluginsSection => IsLoaded && (Matches("plugin", "extension", "插件") || MatchesAny(Plugins.Select(p => p.Name)));
    public bool IsSearchEmpty => IsLoaded && !string.IsNullOrWhiteSpace(SearchQuery)
        && !ShowAgentsSection && !ShowProvidersSection && !ShowGeneralSection && !ShowCleanupSection && !ShowPluginsSection;

    // ---- Phase 2A: Selective Secret-Free Config Push Flow ----

    [ObservableProperty] public partial bool IsConfigPushOpen { get; set; }
    [ObservableProperty] public partial RemoteConfigPushStep ConfigPushStep { get; private set; } = RemoteConfigPushStep.Select;
    [ObservableProperty] public partial bool IsConfigPushBusy { get; private set; }
    [ObservableProperty] public partial double ConfigPushProgress { get; private set; }
    [ObservableProperty] public partial string? ConfigPushBusyText { get; private set; }
    [ObservableProperty] public partial string? ConfigPushError { get; private set; }

    // Default-checked portable sections
    [ObservableProperty] public partial bool PushSettings { get; set; } = true;
    [ObservableProperty] public partial bool PushProviders { get; set; } = true;
    [ObservableProperty] public partial bool PushAgentDefinitions { get; set; } = true;
    [ObservableProperty] public partial bool PushPlugins { get; set; } = true;
    // Default-unchecked machine-specific sections
    [ObservableProperty] public partial bool PushProjects { get; set; }
    [ObservableProperty] public partial bool PushAccounts { get; set; }
    [ObservableProperty] public partial bool PushSandboxes { get; set; }
    [ObservableProperty] public partial bool PushBots { get; set; }

    [ObservableProperty] public partial IReadOnlyList<SelectOption> PushModeOptions { get; private set; } = [];
    [ObservableProperty] public partial string ConfigPushMode { get; set; } = PushModeMerge;
    [ObservableProperty] public partial string? PendingConfigUploadId { get; private set; }
    [ObservableProperty] public partial string ConfigPreviewSummaryText { get; private set; } = "";
    [ObservableProperty] public partial string ConfigPreviewLocalPathsText { get; private set; } = "";
    [ObservableProperty] public partial string ConfigPushResultSummary { get; private set; } = "";

    public ObservableCollection<RemoteConfigReauthRowViewModel> ConfigPushReauthItems { get; } = [];

    public string ConfigPushTitle => AppLangResources.Format(AppLangResourceKind.RemoteHostConfigPushTitle, SelectedHostName);
    public bool IsConfigPushSelectStep => ConfigPushStep == RemoteConfigPushStep.Select;
    public bool IsConfigPushPreviewStep => ConfigPushStep == RemoteConfigPushStep.Preview;
    public bool IsConfigPushDoneStep => ConfigPushStep == RemoteConfigPushStep.Done;
    public bool HasConfigPushError => !string.IsNullOrWhiteSpace(ConfigPushError);
    public bool HasConfigPreviewLocalPaths => !string.IsNullOrWhiteSpace(ConfigPreviewLocalPathsText);
    public bool HasConfigPushReauthItems => ConfigPushReauthItems.Count > 0;
    public string ConfigPushReauthHeader => AppLangResources.Format(AppLangResourceKind.RemoteHostConfigPushReauthTitle, ConfigPushReauthItems.Count);
    public bool AnyPushSectionSelected => PushSettings || PushProviders || PushAgentDefinitions || PushPlugins || PushProjects || PushAccounts || PushSandboxes || PushBots;
    public bool CanStartConfigPreview => !IsConfigPushBusy && AnyPushSectionSelected && _configBackup is not null && SupportsConfigSync;
    public bool CanApplyConfigPush => !IsConfigPushBusy && !string.IsNullOrWhiteSpace(PendingConfigUploadId);

    /// <summary>Last async load task, exposed for deterministic unit tests.</summary>
    internal Task PendingLoad { get; private set; } = Task.CompletedTask;

    /// <summary>Last async settings update task, exposed for deterministic unit tests.</summary>
    internal Task PendingUpdate { get; private set; } = Task.CompletedTask;

    // ---- Property change hooks ----

    partial void OnSelectedHostIdChanged(string? value)
    {
        if (_syncingHosts) return;
        ResetConfigPushFlow();
        _loadedHostId = null;
        _lastSnapshot = null;
        UpdateErrorMessage = null;
        StatusNotice = null;
        IsCleanupSupported = true;
        NotifyHostDerived();
        EvaluateSelectedHostState(forceReload: true);
    }

    partial void OnStateChanged(RemoteHostSettingsState value)
    {
        OnPropertyChanged(nameof(IsNoHosts));
        OnPropertyChanged(nameof(IsHostOffline));
        OnPropertyChanged(nameof(IsHostConnecting));
        OnPropertyChanged(nameof(IsUnsupportedHost));
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(IsLoaded));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(CanRunCleanup));
        OnPropertyChanged(nameof(CanPushConfig));
        OnPropertyChanged(nameof(ShowConfigPushUnsupportedNotice));
        OnPropertyChanged(nameof(HasNoProviders));
        OnPropertyChanged(nameof(HasNoPlugins));
        NotifySectionVisibility();
    }

    partial void OnSearchQueryChanged(string value) => NotifySectionVisibility();
    partial void OnUpdateErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasUpdateError));
    partial void OnStatusNoticeChanged(string? value) => OnPropertyChanged(nameof(HasStatusNotice));
    partial void OnIsRunningCleanupChanged(bool value) => OnPropertyChanged(nameof(CanRunCleanup));
    partial void OnIsCleanupSupportedChanged(bool value) => OnPropertyChanged(nameof(CanRunCleanup));
    partial void OnCleanupCandidateCountChanged(int value)
    {
        OnPropertyChanged(nameof(CanRunCleanup));
        OnPropertyChanged(nameof(CleanupSummaryText));
    }
    partial void OnCleanupLastSummaryChanged(string? value) => OnPropertyChanged(nameof(CleanupSummaryText));
    partial void OnHostScrollbackLinesChanged(int value) => OnPropertyChanged(nameof(HostScrollbackText));

    partial void OnDefaultAgentIdChanged(string value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { DefaultAgentId = value == DefaultAgentAutoValue ? "" : value });
    partial void OnDefaultSurfaceChanged(string value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { DefaultSurface = value });
    partial void OnDefaultPermissionChanged(string value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { DefaultPermission = value });
    partial void OnUseSystemProxyChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { UseSystemProxy = value });
    partial void OnCollabEnabledChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { CollabEnabled = value });
    partial void OnAllowRemoteHostsChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { AllowRemoteHosts = value });

    partial void OnThemeChanged(string value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { Theme = value });
    partial void OnDensityChanged(string value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { Density = value });
    partial void OnLaunchAtLoginChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { LaunchAtLogin = value });
    partial void OnCloseToTrayChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { CloseToTray = value });
    partial void OnTerminalFontSizeChanged(double value)
    {
        OnPropertyChanged(nameof(TerminalFontSizeText));
        OnPropertyChanged(nameof(CanDecreaseTerminalFont));
        OnPropertyChanged(nameof(CanIncreaseTerminalFont));
        PushIfInteractive(new UpdateHostSettingsMessage { TerminalFontSize = value });
    }
    partial void OnRestoreItemsOnStartupChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { RestoreItemsOnStartup = value });
    partial void OnResumeAgentsOnRestartChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { ResumeAgentsOnRestart = value });
    partial void OnConfirmMultilinePasteChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { ConfirmMultilinePaste = value });

    partial void OnCleanupDeleteMergedChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteMerged = value });
    partial void OnCleanupDeleteUnchangedChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteUnchanged = value });
    partial void OnCleanupDeleteInactiveChanged(bool value) =>
        PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteInactive = value });
    partial void OnCleanupInactiveDaysChanged(string value)
    {
        if (int.TryParse(value, out var days))
        {
            PushIfInteractive(new UpdateHostSettingsMessage { CleanupInactiveDays = days });
        }
    }

    partial void OnConfigPushStepChanged(RemoteConfigPushStep value)
    {
        OnPropertyChanged(nameof(IsConfigPushSelectStep));
        OnPropertyChanged(nameof(IsConfigPushPreviewStep));
        OnPropertyChanged(nameof(IsConfigPushDoneStep));
    }
    partial void OnIsConfigPushBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPushConfig));
        OnPropertyChanged(nameof(CanStartConfigPreview));
        OnPropertyChanged(nameof(CanApplyConfigPush));
    }
    partial void OnConfigPushErrorChanged(string? value) => OnPropertyChanged(nameof(HasConfigPushError));
    partial void OnConfigPreviewLocalPathsTextChanged(string value) => OnPropertyChanged(nameof(HasConfigPreviewLocalPaths));
    partial void OnPendingConfigUploadIdChanged(string? value) => OnPropertyChanged(nameof(CanApplyConfigPush));
    partial void OnPushSettingsChanged(bool value) => NotifyPushSelectionChanged();
    partial void OnPushProvidersChanged(bool value) => NotifyPushSelectionChanged();
    partial void OnPushAgentDefinitionsChanged(bool value) => NotifyPushSelectionChanged();
    partial void OnPushPluginsChanged(bool value) => NotifyPushSelectionChanged();
    partial void OnPushProjectsChanged(bool value) => NotifyPushSelectionChanged();
    partial void OnPushAccountsChanged(bool value) => NotifyPushSelectionChanged();
    partial void OnPushSandboxesChanged(bool value) => NotifyPushSelectionChanged();
    partial void OnPushBotsChanged(bool value) => NotifyPushSelectionChanged();

    private void NotifyPushSelectionChanged()
    {
        OnPropertyChanged(nameof(AnyPushSectionSelected));
        OnPropertyChanged(nameof(CanStartConfigPreview));
    }

    // ---- Commands ----

    [RelayCommand]
    private void OpenRemoteHosts() => _navigator?.OpenSettings("remote-hosts");

    [RelayCommand]
    private void OpenCloudSetup() => _navigator?.OpenSettings("account-devices");

    [RelayCommand]
    private async Task ConnectSelectedHostAsync()
    {
        if (_disposed || IsConnectingActionBusy || SelectedHost is not { } host) return;
        IsConnectingActionBusy = true;
        ErrorMessage = null;
        State = RemoteHostSettingsState.HostConnecting;
        try
        {
            await _gateway.ConnectHostAsync(host);
            if (!_disposed) RefreshHosts(preferredHostId: host.Id);
        }
        catch (Exception ex) when (ex is IOException or RemoteException or HandshakeException or OperationCanceledException)
        {
            if (!_disposed)
            {
                ErrorMessage = ex.Message;
                State = RemoteHostSettingsState.Error;
            }
        }
        finally
        {
            IsConnectingActionBusy = false;
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => PendingLoad = LoadAsync(rescanAgents: true);

    [RelayCommand]
    private Task RetryAsync() => PendingLoad = LoadAsync(rescanAgents: false);

    [RelayCommand]
    private void DecreaseTerminalFont() => TerminalFontSize = Math.Max(8, TerminalFontSize - 1);

    [RelayCommand]
    private void IncreaseTerminalFont() => TerminalFontSize = Math.Min(28, TerminalFontSize + 1);

    [RelayCommand]
    private async Task RunCleanupNowAsync()
    {
        if (_disposed || !CanRunCleanup || SelectedHost is not { } host) return;
        if (_dialogs is not null)
        {
            var confirmed = await _dialogs.ConfirmAsync(
                AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsCleanupConfirmTitle, host.Name),
                AppLangResources.Format(AppLangResourceKind.RemoteHostSettingsCleanupConfirmBody, CleanupCandidateCount, host.Name),
                AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsCleanupRunNow),
                isDanger: true);
            if (!confirmed) return;
        }

        IsRunningCleanup = true;
        UpdateErrorMessage = null;
        StatusNotice = null;
        try
        {
            var result = await _gateway.RunWorkspaceCleanupAsync(host.Id);
            if (_disposed || !string.Equals(SelectedHostId, host.Id, StringComparison.Ordinal)) return;
            StatusNotice = result.Summary;
            PendingLoad = LoadAsync(rescanAgents: false);
        }
        catch (RemoteException ex) when (ex.Code == RemoteProtocol.MethodNotFound)
        {
            if (!_disposed)
            {
                IsCleanupSupported = false;
                UpdateErrorMessage = null;
            }
        }
        catch (Exception ex) when (ex is IOException or RemoteException)
        {
            if (!_disposed)
            {
                UpdateErrorMessage = ex.Message;
            }
        }
        finally
        {
            IsRunningCleanup = false;
        }
    }

    // ---- Phase 2A Config Push Commands ----

    [RelayCommand]
    private void OpenConfigPush()
    {
        if (!CanPushConfig) return;
        ResetConfigPushFlow();
        IsConfigPushOpen = true;
    }

    [RelayCommand]
    private void CloseConfigPush()
    {
        if (IsConfigPushBusy) return;
        ResetConfigPushFlow();
        IsConfigPushOpen = false;
    }

    [RelayCommand]
    private async Task PreviewConfigPushAsync()
    {
        if (_disposed || !CanStartConfigPreview || SelectedHost is not { } host || _configBackup is null) return;
        IsConfigPushBusy = true;
        ConfigPushError = null;
        ConfigPushProgress = 0;
        ConfigPushBusyText = AppLangResources.Format(AppLangResourceKind.RemoteHostConfigPushUploading, 0);

        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-config-push");
        var tempFile = Path.Combine(tempDir, $"push-{Guid.NewGuid():N}.zip");
        try
        {
            var filter = BuildBackupSectionFilter();
            var exported = await _configBackup.ExportBackupAsync(tempFile, filter);
            if (!exported.Success)
            {
                ConfigPushError = exported.Error ?? "Failed to export local configuration snapshot.";
                return;
            }

            var progress = new Progress<double>(ratio => RunOnUi(() =>
            {
                if (_disposed) return;
                ConfigPushProgress = Math.Clamp(ratio, 0, 1);
                ConfigPushBusyText = AppLangResources.Format(AppLangResourceKind.RemoteHostConfigPushUploading, (int)Math.Round(ConfigPushProgress * 100));
            }));

            var uploaded = await _gateway.UploadConfigSnapshotAsync(host.Id, tempFile, progress);
            var preview = await _gateway.PreviewConfigImportAsync(host.Id, uploaded.UploadId);

            if (_disposed || !string.Equals(SelectedHostId, host.Id, StringComparison.Ordinal)) return;
            if (!preview.IsValid)
            {
                ConfigPushError = preview.ValidationError ?? "Uploaded snapshot failed host verification.";
                return;
            }

            PendingConfigUploadId = uploaded.UploadId;
            ConfigPreviewSummaryText = FormatCountsSummary(preview.Counts);
            ConfigPreviewLocalPathsText = preview.MachineLocalPaths.Count > 0
                ? AppLangResources.Format(AppLangResourceKind.RemoteHostConfigPushLocalPathsWarning, preview.MachineLocalPaths.Count)
                : "";
            ConfigPushReauthItems.Clear();
            foreach (var item in preview.ReauthorizationItems)
            {
                ConfigPushReauthItems.Add(new RemoteConfigReauthRowViewModel(item));
            }
            OnPropertyChanged(nameof(HasConfigPushReauthItems));
            OnPropertyChanged(nameof(ConfigPushReauthHeader));
            ConfigPushStep = RemoteConfigPushStep.Preview;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or RemoteException or OperationCanceledException)
        {
            if (!_disposed) ConfigPushError = ex.Message;
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            IsConfigPushBusy = false;
            ConfigPushBusyText = null;
        }
    }

    [RelayCommand]
    private async Task ApplyConfigPushAsync()
    {
        if (_disposed || !CanApplyConfigPush || SelectedHost is not { } host || string.IsNullOrWhiteSpace(PendingConfigUploadId)) return;
        IsConfigPushBusy = true;
        ConfigPushError = null;
        ConfigPushBusyText = AppLangResources.Get(AppLangResourceKind.RemoteHostConfigPushApplying);

        try
        {
            var request = new ConfigApplyRequestMessage
            {
                UploadId = PendingConfigUploadId!,
                Mode = ConfigPushMode,
                Sections = BuildConfigSectionFilterMessage(),
                PreserveHostIdentity = true,
            };
            var result = await _gateway.ApplyConfigImportAsync(host.Id, request);

            if (_disposed || !string.Equals(SelectedHostId, host.Id, StringComparison.Ordinal)) return;
            PendingConfigUploadId = null;
            if (!result.Success)
            {
                ConfigPushError = result.Error ?? "Failed to apply configuration snapshot on host.";
                return;
            }

            var modeLabel = string.Equals(result.Mode, PushModeOverwrite, StringComparison.OrdinalIgnoreCase)
                ? AppLangResources.Get(AppLangResourceKind.RemoteHostConfigPushModeOverwrite)
                : AppLangResources.Get(AppLangResourceKind.RemoteHostConfigPushModeMerge);
            ConfigPushResultSummary = AppLangResources.Format(AppLangResourceKind.RemoteHostConfigPushSuccessSummary, host.Name, modeLabel);
            ConfigPreviewSummaryText = FormatCountsSummary(result.RestoredCounts);
            ConfigPushReauthItems.Clear();
            foreach (var item in result.ReauthorizationItems)
            {
                ConfigPushReauthItems.Add(new RemoteConfigReauthRowViewModel(item));
            }
            OnPropertyChanged(nameof(HasConfigPushReauthItems));
            OnPropertyChanged(nameof(ConfigPushReauthHeader));
            ConfigPushStep = RemoteConfigPushStep.Done;
            StatusNotice = ConfigPushResultSummary;
            PendingLoad = LoadAsync(rescanAgents: false);
        }
        catch (Exception ex) when (ex is IOException or RemoteException or OperationCanceledException)
        {
            if (!_disposed) ConfigPushError = ex.Message;
        }
        finally
        {
            IsConfigPushBusy = false;
            ConfigPushBusyText = null;
        }
    }

    // ---- Load & Serialized Update with Optimistic Rollback ----

    public async Task LoadAsync(bool rescanAgents = false)
    {
        if (_disposed || SelectedHost is not { } host) return;
        if (host.ConnectionState != RemoteHostState.Connected)
        {
            EvaluateSelectedHostState(forceReload: false);
            return;
        }
        if (!host.SupportsHostSettings)
        {
            State = RemoteHostSettingsState.UnsupportedHost;
            return;
        }

        var generation = ++_loadGeneration;
        var hostId = host.Id;
        var wasAlreadyLoadedForSameHost = State == RemoteHostSettingsState.Loaded && string.Equals(_loadedHostId, hostId, StringComparison.Ordinal);
        if (wasAlreadyLoadedForSameHost)
        {
            IsRefreshing = true;
        }
        else
        {
            State = RemoteHostSettingsState.Loading;
        }
        ErrorMessage = null;
        UpdateErrorMessage = null;

        try
        {
            if (rescanAgents)
            {
                await _gateway.RefreshAgentsAsync(hostId);
                if (_disposed || generation != _loadGeneration) return;
            }

            var snapshot = await _gateway.GetHostSettingsAsync(hostId);
            if (_disposed || generation != _loadGeneration || !string.Equals(SelectedHostId, hostId, StringComparison.Ordinal))
            {
                return;
            }

            ApplySnapshot(snapshot);
            _loadedHostId = hostId;
            State = RemoteHostSettingsState.Loaded;
            NotifyHostDerived();
            NotifySectionVisibility();
        }
        catch (RemoteException ex) when (ex.Code == RemoteProtocol.MethodNotFound)
        {
            if (!_disposed && generation == _loadGeneration)
            {
                State = RemoteHostSettingsState.UnsupportedHost;
            }
        }
        catch (Exception ex) when (ex is IOException or RemoteException)
        {
            if (!_disposed && generation == _loadGeneration)
            {
                ErrorMessage = ex.Message;
                State = RemoteHostSettingsState.Error;
            }
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsRefreshing = false;
            }
        }
    }

    private void PushIfInteractive(UpdateHostSettingsMessage update)
    {
        if (_applyingSnapshot || _disposed) return;
        PendingUpdate = ApplyUpdateAsync(update);
    }

    public async Task ApplyUpdateAsync(UpdateHostSettingsMessage update)
    {
        if (_disposed || SelectedHost is not { } host) return;
        var hostId = host.Id;
        var generation = _loadGeneration;

        await _updateGate.WaitAsync();
        try
        {
            if (_disposed || generation != _loadGeneration || !string.Equals(SelectedHostId, hostId, StringComparison.Ordinal))
            {
                return;
            }

            var updated = await _gateway.UpdateHostSettingsAsync(hostId, update);
            if (_disposed || generation != _loadGeneration || !string.Equals(SelectedHostId, hostId, StringComparison.Ordinal))
            {
                return;
            }

            UpdateErrorMessage = null;
            ApplySnapshot(updated);
            StatusNotice = AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsSavedNotice);
        }
        catch (Exception ex) when (ex is IOException or RemoteException)
        {
            if (!_disposed && generation == _loadGeneration && string.Equals(SelectedHostId, hostId, StringComparison.Ordinal))
            {
                if (_lastSnapshot is { } previous)
                {
                    ApplySnapshot(previous);
                }
                UpdateErrorMessage = ex.Message;
            }
        }
        finally
        {
            _updateGate.Release();
        }
    }

    private void ApplySnapshot(HostSettingsSnapshotMessage s)
    {
        _lastSnapshot = s;
        _applyingSnapshot = true;
        try
        {
            RebuildDefaultAgentOptions(s);
            RebuildCleanupDayOptions(s.CleanupInactiveDays);

            DefaultAgentId = string.IsNullOrWhiteSpace(s.DefaultAgentId) ? DefaultAgentAutoValue : s.DefaultAgentId!;
            DefaultSurface = string.Equals(s.DefaultSurface, "terminal", StringComparison.OrdinalIgnoreCase) ? "terminal" : "gui";
            DefaultPermission = string.IsNullOrWhiteSpace(s.DefaultPermission) ? PermissionModes.Default : s.DefaultPermission;
            UseSystemProxy = s.UseSystemProxy;
            CollabEnabled = s.CollabEnabled;
            AllowRemoteHosts = s.AllowRemoteHosts;

            Theme = s.Theme is "light" or "dark" ? s.Theme : "system";
            Density = UiDensityValues.IsKnown(s.Density) ? s.Density : "compact";
            LaunchAtLogin = s.LaunchAtLogin;
            CloseToTray = s.CloseToTray;
            TerminalFontSize = Math.Clamp(s.TerminalFontSize, 8, 28);
            RestoreItemsOnStartup = s.RestoreItemsOnStartup;
            ResumeAgentsOnRestart = s.ResumeAgentsOnRestart;
            ConfirmMultilinePaste = s.ConfirmMultilinePaste;
            HostShell = s.Shell ?? "";
            HostScrollbackLines = s.ScrollbackLines;
            HostUpdateChannel = string.IsNullOrWhiteSpace(s.UpdateChannel) ? "stable" : s.UpdateChannel;

            CleanupDeleteMerged = s.CleanupDeleteMerged;
            CleanupDeleteUnchanged = s.CleanupDeleteUnchanged;
            CleanupDeleteInactive = s.CleanupDeleteInactive;
            CleanupInactiveDays = s.CleanupInactiveDays.ToString();
            CleanupCandidateCount = s.CleanupCandidateCount;
            CleanupLastSummary = s.CleanupLastSummary;

            Agents.Clear();
            foreach (var a in s.Agents)
            {
                Agents.Add(new RemoteAgentSettingRowViewModel(a, (id, enabled) =>
                {
                    var task = ApplyUpdateAsync(new UpdateHostSettingsMessage { ToggleAgentId = id, ToggleAgentEnabled = enabled });
                    PendingUpdate = task;
                    return task;
                }));
            }

            Providers.Clear();
            foreach (var p in s.Providers)
            {
                Providers.Add(new RemoteProviderSettingRowViewModel(p, (id, enabled) =>
                {
                    var task = ApplyUpdateAsync(new UpdateHostSettingsMessage { ToggleProviderId = id, ToggleProviderEnabled = enabled });
                    PendingUpdate = task;
                    return task;
                }));
            }

            Plugins.Clear();
            foreach (var pl in s.Plugins)
            {
                Plugins.Add(new RemotePluginSettingRowViewModel(pl, (id, enabled) =>
                {
                    var task = ApplyUpdateAsync(new UpdateHostSettingsMessage { TogglePluginId = id, TogglePluginEnabled = enabled });
                    PendingUpdate = task;
                    return task;
                }));
            }
        }
        finally
        {
            _applyingSnapshot = false;
        }

        OnPropertyChanged(nameof(HasProviders));
        OnPropertyChanged(nameof(HasNoProviders));
        OnPropertyChanged(nameof(HasPlugins));
        OnPropertyChanged(nameof(HasNoPlugins));
        OnPropertyChanged(nameof(TerminalFontSizeText));
        OnPropertyChanged(nameof(CanDecreaseTerminalFont));
        OnPropertyChanged(nameof(CanIncreaseTerminalFont));
        OnPropertyChanged(nameof(CleanupSummaryText));
        OnPropertyChanged(nameof(CanRunCleanup));
    }

    // ---- Host List Synchronization ----

    private void RunOnUi(Action action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()
            || ReferenceEquals(SynchronizationContext.Current, _creatorSyncContext))
        {
            action();
            return;
        }
        UiContext.Run(action);
    }

    private void OnGatewayChanged() => RunOnUi(() =>
    {
        if (!_disposed) RefreshHosts();
    });

    private void OnHostRequested(object? sender, string hostId) => RunOnUi(() =>
    {
        if (!_disposed) RefreshHosts(preferredHostId: hostId);
    });

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => RunOnUi(() =>
    {
        if (_disposed) return;
        RebuildStaticOptions();
        if (_lastSnapshot is { } snap)
        {
            ApplySnapshot(snap);
        }
        NotifyHostDerived();
    });

    private void RefreshHosts(string? preferredHostId = null)
    {
        _syncingHosts = true;
        try
        {
            _hosts = [.. _gateway.ListHosts()];
            HostOptions =
            [
                .. _hosts.Select(h => new SelectOption(
                    h.Id,
                    h.IsCloud
                        ? $"{h.Name} ({AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsCloudBadge)})"
                        : h.Name)),
            ];

            var nextSelected = SelectedHostId;
            if (!string.IsNullOrWhiteSpace(preferredHostId) && _hosts.Any(h => string.Equals(h.Id, preferredHostId, StringComparison.Ordinal)))
            {
                nextSelected = preferredHostId;
            }
            else if (string.IsNullOrWhiteSpace(nextSelected) || !_hosts.Any(h => string.Equals(h.Id, nextSelected, StringComparison.Ordinal)))
            {
                nextSelected = _hosts.FirstOrDefault()?.Id;
            }

            SelectedHostId = nextSelected;
        }
        finally
        {
            _syncingHosts = false;
        }

        OnPropertyChanged(nameof(HasHosts));
        NotifyHostDerived();
        EvaluateSelectedHostState(forceReload: false);
    }

    private void EvaluateSelectedHostState(bool forceReload)
    {
        if (SelectedHost is not { } host)
        {
            _loadGeneration++;
            _loadedHostId = null;
            _lastSnapshot = null;
            State = RemoteHostSettingsState.NoHosts;
            return;
        }

        if (host.ConnectionState == RemoteHostState.Connecting)
        {
            _loadGeneration++;
            _loadedHostId = null;
            State = RemoteHostSettingsState.HostConnecting;
            return;
        }

        if (host.ConnectionState != RemoteHostState.Connected)
        {
            _loadGeneration++;
            _loadedHostId = null;
            _lastSnapshot = null;
            State = RemoteHostSettingsState.HostOffline;
            return;
        }

        if (!host.SupportsHostSettings)
        {
            _loadGeneration++;
            _loadedHostId = null;
            State = RemoteHostSettingsState.UnsupportedHost;
            return;
        }

        if (forceReload || !string.Equals(_loadedHostId, host.Id, StringComparison.Ordinal) || State != RemoteHostSettingsState.Loaded)
        {
            PendingLoad = LoadAsync(rescanAgents: false);
        }
    }

    private void NotifyHostDerived()
    {
        OnPropertyChanged(nameof(SelectedHostName));
        OnPropertyChanged(nameof(IsSelectedHostCloud));
        OnPropertyChanged(nameof(IsSelectedHostHeadless));
        OnPropertyChanged(nameof(IsHeadlessOrCloudHost));
        OnPropertyChanged(nameof(ShowDesktopGuiRows));
        OnPropertyChanged(nameof(ShowCloudBadge));
        OnPropertyChanged(nameof(ShowHeadlessBadge));
        OnPropertyChanged(nameof(ShowDesktopBadge));
        OnPropertyChanged(nameof(SupportsConfigSync));
        OnPropertyChanged(nameof(CanPushConfig));
        OnPropertyChanged(nameof(ShowConfigPushUnsupportedNotice));
        OnPropertyChanged(nameof(OfflineTitle));
        OnPropertyChanged(nameof(OfflineBody));
        OnPropertyChanged(nameof(ConnectActionText));
        OnPropertyChanged(nameof(ConnectingTitle));
        OnPropertyChanged(nameof(ConnectingBody));
        OnPropertyChanged(nameof(UnsupportedBody));
        OnPropertyChanged(nameof(LoadingText));
        OnPropertyChanged(nameof(ConfigPushTitle));
        OnPropertyChanged(nameof(CanStartConfigPreview));
    }

    private void NotifySectionVisibility()
    {
        OnPropertyChanged(nameof(ShowAgentsSection));
        OnPropertyChanged(nameof(ShowProvidersSection));
        OnPropertyChanged(nameof(ShowGeneralSection));
        OnPropertyChanged(nameof(ShowCleanupSection));
        OnPropertyChanged(nameof(ShowPluginsSection));
        OnPropertyChanged(nameof(IsSearchEmpty));
    }

    private void RebuildStaticOptions()
    {
        SurfaceOptions =
        [
            new SelectOption("gui", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsSurfaceGui)),
            new SelectOption("terminal", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsSurfaceTerminal)),
        ];
        PermissionOptions =
        [
            new SelectOption(PermissionModes.Default, AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermDefault)),
            new SelectOption(PermissionModes.AcceptEdits, AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermAcceptEdits)),
            new SelectOption(PermissionModes.Plan, AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermPlan)),
            new SelectOption(PermissionModes.Auto, AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermAuto)),
            new SelectOption(PermissionModes.DontAsk, AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermDontAsk)),
            new SelectOption(PermissionModes.Full, AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermFull)),
        ];
        ThemeOptions =
        [
            new SelectOption("system", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsThemeSystem)),
            new SelectOption("light", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsThemeLight)),
            new SelectOption("dark", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsThemeDark)),
        ];
        DensityOptions =
        [
            new SelectOption("compact", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsDensityCompact)),
            new SelectOption("comfortable", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsDensityComfortable)),
        ];
        PushModeOptions =
        [
            new SelectOption(PushModeMerge, AppLangResources.Get(AppLangResourceKind.RemoteHostConfigPushModeMerge)),
            new SelectOption(PushModeOverwrite, AppLangResources.Get(AppLangResourceKind.RemoteHostConfigPushModeOverwrite)),
        ];
        RebuildCleanupDayOptions(14);
        DefaultAgentOptions = [new SelectOption(DefaultAgentAutoValue, AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsDefaultAgentAuto))];
    }

    private void RebuildDefaultAgentOptions(HostSettingsSnapshotMessage snapshot)
    {
        var list = new List<SelectOption>
        {
            new(DefaultAgentAutoValue, AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsDefaultAgentAuto)),
        };
        foreach (var agent in snapshot.Agents)
        {
            list.Add(new SelectOption(agent.Id, agent.Name));
        }
        if (!string.IsNullOrWhiteSpace(snapshot.DefaultAgentId)
            && !list.Any(o => string.Equals(o.Value?.ToString(), snapshot.DefaultAgentId, StringComparison.Ordinal)))
        {
            list.Add(new SelectOption(snapshot.DefaultAgentId!, snapshot.DefaultAgentId!));
        }
        DefaultAgentOptions = list;
    }

    private void RebuildCleanupDayOptions(int currentDays)
    {
        var days = CleanupDayPresets.ToList();
        if (currentDays >= WorkspaceCleanupSettings.MinInactiveDays
            && currentDays <= WorkspaceCleanupSettings.MaxInactiveDays
            && !days.Contains(currentDays))
        {
            days.Add(currentDays);
            days.Sort();
        }
        CleanupInactiveDaysOptions = [.. days.Select(d => new SelectOption(d.ToString(), $"{d}"))];
    }

    private void ResetConfigPushFlow()
    {
        ConfigPushStep = RemoteConfigPushStep.Select;
        ConfigPushError = null;
        ConfigPushBusyText = null;
        ConfigPushProgress = 0;
        PendingConfigUploadId = null;
        ConfigPreviewSummaryText = "";
        ConfigPreviewLocalPathsText = "";
        ConfigPushResultSummary = "";
        ConfigPushReauthItems.Clear();
        PushSettings = true;
        PushProviders = true;
        PushAgentDefinitions = true;
        PushPlugins = true;
        PushProjects = false;
        PushAccounts = false;
        PushSandboxes = false;
        PushBots = false;
        ConfigPushMode = PushModeMerge;
        OnPropertyChanged(nameof(HasConfigPushReauthItems));
        OnPropertyChanged(nameof(ConfigPushReauthHeader));
    }

    private BackupSectionFilter BuildBackupSectionFilter() => new(
        Settings: PushSettings,
        Providers: PushProviders,
        AgentDefinitions: PushAgentDefinitions,
        Plugins: PushPlugins,
        Projects: PushProjects,
        Accounts: PushAccounts,
        Sandboxes: PushSandboxes,
        Bots: PushBots,
        BotGroups: PushBots);

    private ConfigSectionFilterMessage BuildConfigSectionFilterMessage() => new()
    {
        Settings = PushSettings,
        Providers = PushProviders,
        AgentDefinitions = PushAgentDefinitions,
        Plugins = PushPlugins,
        Projects = PushProjects,
        Accounts = PushAccounts,
        Sandboxes = PushSandboxes,
        Bots = PushBots,
        BotGroups = PushBots,
    };

    private static string FormatCountsSummary(ConfigSectionCountsMessage counts)
    {
        var parts = new List<string>();
        if (counts.Providers > 0) parts.Add($"{counts.Providers} providers");
        if (counts.AgentDefinitions > 0) parts.Add($"{counts.AgentDefinitions} custom agents");
        if (counts.McpServers + counts.AcpMcpServers > 0) parts.Add($"{counts.McpServers + counts.AcpMcpServers} MCP");
        if (counts.Plugins > 0) parts.Add($"{counts.Plugins} plugins");
        if (counts.Projects > 0) parts.Add($"{counts.Projects} projects");
        if (counts.Accounts > 0) parts.Add($"{counts.Accounts} accounts");
        if (counts.Sandboxes > 0) parts.Add($"{counts.Sandboxes} sandboxes");
        if (counts.Bots > 0) parts.Add($"{counts.Bots} bots");
        if (counts.BotGroups > 0) parts.Add($"{counts.BotGroups} bot groups");
        return parts.Count > 0 ? string.Join(" · ", parts) : "Settings";
    }

    private bool Matches(params string[] keywords)
    {
        var q = SearchQuery.Trim();
        if (q.Length == 0) return true;
        foreach (var kw in keywords)
        {
            if (kw.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private bool MatchesAny(IEnumerable<string> values)
    {
        var q = SearchQuery.Trim();
        if (q.Length == 0) return true;
        foreach (var value in values)
        {
            if (value.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gateway.Changed -= OnGatewayChanged;
        _bridge.HostRequested -= OnHostRequested;
        ArcLanguage.Changed -= OnLanguageChanged;
        if (_ownsGateway && _gateway is IDisposable disposableGateway)
        {
            disposableGateway.Dispose();
        }
        _updateGate.Dispose();
    }
}
