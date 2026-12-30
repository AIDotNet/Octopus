using System.Collections.Concurrent;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Common.Icons;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services.Workspaces;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;

namespace Octopus.App.Runtime;

/// <summary>
/// New sessions of a local project that run on another computer. Until the first message is sent the tab is a draft with
/// that computer's agents and models; nothing is made there. Sending makes a worktree and a session there and puts the
/// session in the draft's place.
/// </summary>
public sealed partial class AwWorkbenchRuntime
{
    private readonly ConcurrentDictionary<string, DeviceDraft> _deviceDrafts = new(StringComparer.Ordinal);

    // The agent process of a tab that moved to another computer: it has to be gone before the tab starts one again.
    private readonly ConcurrentDictionary<string, Task> _releasingLocalSessions = new(StringComparer.Ordinal);

    private sealed class DeviceDraft(string hostId, string hostName, AwDeviceKind kind) : IDisposable
    {
        public string HostId { get; } = hostId;

        public string HostName { get; } = hostName;

        public AwDeviceKind Kind { get; } = kind;

        public AwAgentGuiTabState State { get; } = new();

        public IReadOnlyList<AgentMessage> Agents { get; set; } = [];

        public List<string> EffortIds { get; } = [];

        /// <summary>Ends with the draft: the tab closed or went back to another computer.</summary>
        public CancellationTokenSource Lifetime { get; } = new();

        public CancellationTokenSource? Sending { get; set; }

        public AgentMessage? Find(string? agentId) =>
            Agents.FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase));

        public void Dispose() => Lifetime.Dispose();
    }

    private sealed class StageProgress(Action<DeviceSessionStage> report) : IProgress<DeviceSessionStage>
    {
        public void Report(DeviceSessionStage value) => report(value);
    }

    /// <summary>Offers the other computers on a session that has not started; <paramref name="isStarted"/> leaves only the label.</summary>
    private void AttachSessionDevicePicker(Project project, ProjectItem item, AwAgentGuiTabState state, bool isStarted)
    {
        // A delegate belongs to its parent's computer, and a sandboxed project must not run outside its sandbox.
        if (!ProjectLocation.IsOnThisComputer(project)
            || !string.IsNullOrWhiteSpace(item.ParentItemId)
            || EffectiveSandboxManager?.IsSandboxed(project, _projects.FindWorkspace(project, item.WorkspaceId)) == true)
        {
            return;
        }

        var picker = state.Composer.DevicePicker;
        picker.ShowFixed(string.Empty, AppLangResources.Get(AppLangResourceKind.SessionDeviceLocal), AwDeviceKind.Local);
        picker.IsLocked = isStarted || state.Messages.Count > 0;
        state.Messages.CollectionChanged += (_, _) =>
        {
            if (state.Messages.Count > 0)
            {
                picker.IsLocked = true;
            }
        };
        WireSessionDevicePicker(project, item, state);
        picker.IsVisible = picker.Options.Count > 1;
    }

    /// <summary>Shows the picker once there is another computer to choose: tabs are often restored before the devices are known.</summary>
    private void RefreshSessionDevicePickers()
    {
        var hasOther = SidebarState.Devices.Any(static d => d.Kind is AwDeviceKind.Remote or AwDeviceKind.Cloud);
        foreach (var controller in _agentSessions.Values)
        {
            if (controller.State.Composer.DevicePicker is { DeviceChosen: not null } picker)
            {
                picker.IsVisible = hasOther;
            }
        }
    }

    private void WireSessionDevicePicker(Project project, ProjectItem item, AwAgentGuiTabState state)
    {
        var picker = state.Composer.DevicePicker;
        picker.Options = BuildSessionDeviceOptions();
        picker.Opening = () =>
        {
            picker.Options = BuildSessionDeviceOptions();
            _ = InspectSessionRepositoryAsync(project, item, picker);
        };
        picker.DeviceChosen = hostId => _ = ChooseSessionDeviceAsync(item.Id, hostId);
    }

    private List<AwSessionDeviceOption> BuildSessionDeviceOptions()
    {
        var options = new List<AwSessionDeviceOption>
        {
            new(string.Empty, AppLangResources.Get(AppLangResourceKind.SessionDeviceLocal), string.Empty, AwDeviceKind.Local),
        };
        foreach (var device in AwDeviceOrdering.OnlineFirst(SidebarState.Devices))
        {
            if (device.Kind is not (AwDeviceKind.Remote or AwDeviceKind.Cloud))
            {
                continue;
            }

            // Not connected is not the same as switched off: choosing it connects (and wakes a cloud machine).
            var subtitle = device.Status switch
            {
                AwDeviceConnectionStatus.Online => AppLangResources.Get(AppLangResourceKind.SessionDeviceOnline),
                AwDeviceConnectionStatus.Connecting => AppLangResources.Get(AppLangResourceKind.SessionDeviceConnecting),
                _ when string.Equals(device.CloudState, "hibernated", StringComparison.OrdinalIgnoreCase) =>
                    AppLangResources.Get(AppLangResourceKind.DeviceCloudHibernated),
                _ => AppLangResources.Get(AppLangResourceKind.SessionDeviceOffline),
            };
            options.Add(new AwSessionDeviceOption(
                device.Id, device.Name, subtitle, device.Kind, device.Status == AwDeviceConnectionStatus.Online));
        }

        return options;
    }

    private string SessionBaseDirectory(Project project, ProjectItem item) =>
        ResolveWorkingDirectory(project, item.WorkspaceId, item.WorkingDirectory);

    /// <summary>Whether the project can be sent at all, and how many changes its last commit lacks.</summary>
    private async Task InspectSessionRepositoryAsync(Project project, ProjectItem item, AwComposerDevicePickerState picker)
    {
        var directory = SessionBaseDirectory(project, item);
        var root = await _git.FindRepositoryRootAsync(directory).ConfigureAwait(false);
        var hasCommit = root is not null && !string.IsNullOrEmpty(await _git.GetHeadHashAsync(root).ConfigureAwait(false));
        var status = hasCommit ? await _git.GetStatusAsync(root!).ConfigureAwait(false) : null;
        var changed = status?.Changes.Select(static c => c.Path).Distinct(StringComparer.Ordinal).Count() ?? 0;
        RunOnUi(() =>
        {
            picker.UnavailableReason = hasCommit ? null : AppLangResources.Get(AppLangResourceKind.SessionDeviceNeedsGit);
            picker.UncommittedCount = changed;
        });
    }

    /// <summary>Moves a session that has not started to another computer, or back here when <paramref name="hostId"/> is empty.</summary>
    internal async Task ChooseSessionDeviceAsync(string itemId, string hostId)
    {
        if (_disposed || _projects.FindItem(itemId) is not { } item
            || _projects.Projects.FirstOrDefault(p => p.Items.Contains(item)) is not { } project)
        {
            return;
        }

        _deviceDrafts.TryGetValue(itemId, out var oldDraft);
        var old = oldDraft?.State ?? (_agentSessions.TryGetValue(itemId, out var controller) ? controller.State : null);
        if (old is null || !old.Composer.DevicePicker.CanChoose || old.Composer.IsTurnActive || old.Messages.Count > 0
            || string.Equals(old.Composer.DevicePicker.SelectedHostId, hostId, StringComparison.Ordinal))
        {
            return;
        }

        var option = BuildSessionDeviceOptions().FirstOrDefault(o => string.Equals(o.HostId, hostId, StringComparison.Ordinal));
        if (option is null)
        {
            return;
        }

        if (hostId.Length == 0 && _releasingLocalSessions.TryRemove(itemId, out var releasing))
        {
            old.Composer.DevicePicker.IsLocked = true;
            await releasing.ConfigureAwait(false);
        }

        await _platformServices.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed || !_projectDocks.TryGetValue(project.Id, out var dock) || !dock.Panes.ContainsKey(itemId))
            {
                return;
            }

            _deviceDrafts.TryRemove(itemId, out _);
            DeviceDraft? draft = null;
            if (hostId.Length > 0)
            {
                draft = new DeviceDraft(hostId, option.Name, option.Kind);
                draft.State.AgentId = old.AgentId;
                draft.State.AgentName = old.AgentName;
                draft.State.Composer.DevicePicker.IncludeUncommitted = old.Composer.DevicePicker.IncludeUncommitted;
                draft.State.Composer.DevicePicker.UncommittedCount = old.Composer.DevicePicker.UncommittedCount;
                _deviceDrafts[itemId] = draft;
            }

            if (dock.ReloadItem(itemId) is not { } released)
            {
                // Shown in its own window: the tab stays as it is.
                _deviceDrafts.TryRemove(itemId, out _);
                draft?.Dispose();
                if (oldDraft is not null) _deviceDrafts[itemId] = oldDraft;
                old.Composer.DevicePicker.IsLocked = false;
                return;
            }

            if (oldDraft is null)
            {
                _releasingLocalSessions[itemId] = released;
                // The agent opened an empty conversation on its own; the tab must not come back to it.
                _projects.SetItemSessionId(itemId, null, isAcp: true);
            }

            var next = draft?.State ?? (_agentSessions.TryGetValue(itemId, out var fresh) ? fresh.State : null);
            if (next is not null)
            {
                CarryDraft(old.Composer, next.Composer);
                next.Composer.RequestFocus();
            }

            if (draft is not null)
            {
                _ = InspectSessionRepositoryAsync(project, item, draft.State.Composer.DevicePicker);
            }

            NotifyStateChanged();
        }).ConfigureAwait(false);
    }

    private static void CarryDraft(AwComposerState from, AwComposerState to)
    {
        to.InputText = from.InputText;
        to.SetSkills(from.Skills);
        foreach (var attachment in from.Attachments) to.AddAttachment(attachment);
        foreach (var quote in from.Quotes) _ = to.AddQuote(quote.SourceRole, quote.Text, quote.MessageId);
        to.SelectPermission(from.SelectedPermissionId);
        to.ComposerRows = from.ComposerRows;
    }

    private AwTabContentHandle CreateDeviceDraftTabContent(Project project, ProjectItem item, DeviceDraft draft)
    {
        var state = draft.State;
        var composer = state.Composer;
        composer.CanUseSkills = false;
        composer.MentionPicker.OffersSessionHistory = false;
        composer.SetSkills(null);
        state.WorkingDirectory = SessionBaseDirectory(project, item);
        state.StreamRevealEffect = _themeService.StreamRevealEffect;
        state.StreamRevealUnit = _themeService.StreamRevealUnit;
        composer.ShowFastToggle = false;
        composer.ShowThinkingToggle = false;
        composer.ShowModeSelector = false;
        composer.PermissionModesOf = id => _agentCatalog.Find(id)?.GuiPermissionModes();
        composer.DevicePicker.ShowFixed(draft.HostId, draft.HostName, draft.Kind);
        composer.DevicePicker.IsLocked = false;
        WireSessionDevicePicker(project, item, state);
        ApplyDeviceAgent(draft, null, null);

        AwAgentGuiTabView CreateView() => new()
        {
            State = state,
            PluginHost = _pluginHost,
            ItemId = item.Id,
            ProjectId = project.Id,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnSend = payload => _ = SendDeviceDraftAsync(project, item, draft, payload),
            OnStop = () =>
            {
                if (draft.Sending is { } sending)
                {
                    composer.IsCancelling = true;
                    sending.Cancel();
                }
            },
            OnPickAttachment = () => _ = PickAgentAttachmentsAsync(state),
            OnEngineTabSelected = agentId => ShowDeviceAgentInPicker(draft, agentId, null),
            OnBackendSelected = (agentId, backendRef) => ShowDeviceAgentInPicker(draft, agentId, backendRef),
            OnSwitchAgent = (agentId, modelId) => ApplyDeviceAgent(draft, string.IsNullOrWhiteSpace(agentId) ? state.AgentId : agentId, modelId),
            OnRefreshModels = () => _ = LoadDeviceAgentsAsync(draft, rescan: true),
            OnReconnect = () => _ = LoadDeviceAgentsAsync(draft, rescan: false),
            OnOpenSettings = () => OpenSettings("agents"),
        };

        _ = LoadDeviceAgentsAsync(draft, rescan: false);
        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.Agent,
            CreateView(),
            hasRunningChild: () => Task.FromResult(draft.Sending is not null),
            onRelease: () =>
            {
                _ = _deviceDrafts.TryRemove(new KeyValuePair<string, DeviceDraft>(item.Id, draft));
                draft.Lifetime.Cancel();
                return Task.CompletedTask;
            },
            viewFactory: CreateView,
            onHostVisibleChanged: state.SetHostVisible,
            onFocus: () => composer.RequestFocus());
    }

    private async Task LoadDeviceAgentsAsync(DeviceDraft draft, bool rescan)
    {
        var composer = draft.State.Composer;
        var ct = draft.Lifetime.Token;
        RunOnUi(() =>
        {
            draft.State.ErrorBanner = null;
            composer.EnginePicker.IsLoadingModels = draft.Agents.Count == 0;
            composer.EnginePicker.IsRefreshing = rescan;
            composer.DevicePicker.ShowStatus(AppLangResources.Get(AppLangResourceKind.SessionDeviceLoadingAgents), isBusy: true);
        });

        string? error = null;
        IReadOnlyList<AgentMessage> agents = [];
        try
        {
            var client = await ConnectSessionDeviceAsync(draft.HostId, ct).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2 || !client.SupportsAcpGui)
            {
                error = AppLangResources.Format(AppLangResourceKind.SessionDeviceOutdated, draft.HostName);
            }
            else
            {
                var runtime = SessionDeviceRuntime!;
                agents = runtime.AgentsOf(draft.HostId);
                if (rescan || agents.Count == 0)
                {
                    agents = await runtime.RefreshAgentsAsync(draft.HostId, rescan, cancellationToken: ct).ConfigureAwait(false);
                }

                agents = [.. agents.Where(static a => a.SupportsAcp && !string.IsNullOrWhiteSpace(a.Id))];
                if (agents.Count == 0) error = AppLangResources.Format(AppLangResourceKind.SessionDeviceNoAgents, draft.HostName);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (IsDeviceSessionFailure(e) || e is OperationCanceledException)
        {
            error = AppLangResources.Format(AppLangResourceKind.SessionDeviceUnreachable, draft.HostName, e.Message);
        }

        RunOnUi(() =>
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                return;
            }

            composer.EnginePicker.IsLoadingModels = false;
            composer.EnginePicker.IsRefreshing = false;
            draft.Agents = agents;
            composer.DevicePicker.ShowStatus(string.Empty, isBusy: false);
            draft.State.ErrorBanner = error;
            ApplyDeviceAgent(draft, draft.State.AgentId, composer.SelectedModelId);
        });
    }

    private RemoteClientRuntime? SessionDeviceRuntime =>
        _remoteHost?.ClientRuntime ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null);

    private async Task<RemoteHostClient> ConnectSessionDeviceAsync(string hostId, CancellationToken cancellationToken)
    {
        var runtime = SessionDeviceRuntime ?? throw new IOException("Remote connections are not available.");
        if (runtime.ClientOf(hostId) is { } live)
        {
            return live;
        }

        if (runtime.IsCloudHost(hostId) && _cloudAutoStartService is { } cloud)
        {
            // Wakes the machine first when it sleeps; its own connection attempt fails quietly, so ask again below.
            await cloud.ConnectCloudHostAsync(hostId, cancellationToken).ConfigureAwait(false);
        }

        return runtime.ClientOf(hostId)
            ?? (runtime.Hosts.Find(hostId) is not null
                ? await runtime.ConnectAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false)
                : await runtime.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false));
    }

    private static bool IsDeviceSessionFailure(Exception e) => e is IOException or RemoteException or HandshakeException
        or ObjectDisposedException or InvalidOperationException or TimeoutException or UnauthorizedAccessException;

    /// <summary>
    /// Makes <paramref name="agentId"/> the draft's agent, or the device's default one when the device does not have it, with
    /// that device's models and settings. Without a list from the device nothing can be sent.
    /// </summary>
    private void ApplyDeviceAgent(DeviceDraft draft, string? agentId, string? modelId)
    {
        var state = draft.State;
        var composer = state.Composer;
        var picker = composer.EnginePicker;
        var agent = draft.Find(agentId) ?? draft.Agents.FirstOrDefault(static a => a.IsDefault) ?? draft.Agents.FirstOrDefault();
        composer.IsInputEnabled = agent is not null;
        composer.AccountBadgeLabel = string.Empty;
        if (agent is null)
        {
            picker.Engines.Clear();
            picker.Models.Clear();
            picker.Backends.Clear();
            composer.AgentId = state.AgentId;
            composer.AgentName = state.AgentName;
            // This computer's model means nothing there.
            composer.SetSelectedModel(string.Empty, state.AgentName, state.AgentId);
            composer.ShowModelSelector = false;
            composer.ShowEffortSelector = false;
            return;
        }

        var backendRef = string.Equals(picker.SelectedEngineId, agent.Id, StringComparison.OrdinalIgnoreCase)
            && picker.Backends.Any(b => string.Equals(b.BackendRef, picker.SelectedBackendRef, StringComparison.Ordinal))
                ? picker.SelectedBackendRef
                : agent.DefaultBackend ?? string.Empty;
        state.AgentId = composer.AgentId = agent.Id;
        state.AgentName = composer.AgentName = string.IsNullOrWhiteSpace(agent.Name) ? agent.Id : agent.Name;
        composer.SetSupportedPermissions(_agentCatalog.Find(agent.Id)?.GuiPermissionModes());

        picker.Engines.Clear();
        foreach (var offered in draft.Agents)
        {
            picker.Engines.Add(new AwEngineTabItem(
                offered.Id,
                string.IsNullOrWhiteSpace(offered.Name) ? offered.Id : offered.Name,
                offered.Id,
                IsRunning: ReferenceEquals(offered, agent)));
        }

        ShowDeviceAgentInPicker(draft, agent.Id, backendRef);
        composer.RunningBackendRef = picker.SelectedBackendRef;
        composer.RunningBackendLabel = picker.SelectedBackendRef.Length == 0
            ? string.Empty
            : picker.Backends.FirstOrDefault(b => string.Equals(b.BackendRef, picker.SelectedBackendRef, StringComparison.Ordinal))?.Label
                ?? string.Empty;

        var models = picker.Models.Where(m => string.Equals(m.EngineId, agent.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        var model = models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal))
            ?? (agent.AllowCustomModel && !string.IsNullOrWhiteSpace(modelId) && string.Equals(agentId, agent.Id, StringComparison.OrdinalIgnoreCase)
                && composer.SelectedModelId == modelId
                    ? new AwEngineModelItem(modelId, agent.Id, modelId)
                    : null)
            ?? models.FirstOrDefault(m => string.Equals(m.Id, agent.DefaultModel, StringComparison.Ordinal))
            // Without a configured default the agent there decides; a provider has no such default, so one must be named.
            ?? (picker.SelectedBackendRef.Length > 0 ? models.FirstOrDefault() : null);
        composer.ShowModelSelector = models.Count > 0 || model is not null;
        composer.SetSelectedModel(model?.Id ?? string.Empty, model?.Label ?? state.AgentName, model?.ModelIconKey ?? agent.Id);
        picker.SelectModel(model?.Id ?? string.Empty, agent.Id);

        draft.EffortIds.Clear();
        composer.EffortLabels.Clear();
        picker.EffortLabels.Clear();
        // The host's own setting comes first: an effort nobody chose is not sent.
        if (agent.Efforts.Count > 0)
        {
            draft.EffortIds.Add(string.Empty);
            composer.EffortLabels.Add(AppLangResources.Get(AppLangResourceKind.EnginePickerFollowGlobal));
            foreach (var effort in agent.Efforts)
            {
                draft.EffortIds.Add(effort.Id);
                composer.EffortLabels.Add(string.IsNullOrWhiteSpace(effort.Label) ? effort.Id : effort.Label);
            }

            foreach (var label in composer.EffortLabels) picker.EffortLabels.Add(label);
        }

        composer.SelectedEffortIndex = 0;
        picker.EffortIndex = 0;
        composer.ShowEffortSelector = agent.Efforts.Count > 0;
    }

    /// <summary>Lists the models of one of the device's agents; <paramref name="backendRef"/> null takes the agent's default provider.</summary>
    private void ShowDeviceAgentInPicker(DeviceDraft draft, string agentId, string? backendRef)
    {
        if (draft.Find(agentId) is not { } agent)
        {
            return;
        }

        var picker = draft.State.Composer.EnginePicker;
        picker.Backends.Clear();
        picker.Backends.Add(new AwEngineBackendOption(string.Empty, AppLangResources.Get(AppLangResourceKind.EnginePickerFollowGlobal)));
        foreach (var provider in agent.Providers)
        {
            picker.Backends.Add(new AwEngineBackendOption(AgentBackendRefs.Provider(provider.Id), provider.Name));
        }

        var wanted = backendRef ?? agent.DefaultBackend ?? string.Empty;
        picker.SelectedBackendRef = picker.Backends.Any(b => string.Equals(b.BackendRef, wanted, StringComparison.Ordinal))
            ? wanted
            : string.Empty;
        picker.Models.Clear();
        foreach (var offered in draft.Agents)
        {
            var provider = ReferenceEquals(offered, agent)
                ? offered.Providers.FirstOrDefault(
                    p => string.Equals(AgentBackendRefs.Provider(p.Id), picker.SelectedBackendRef, StringComparison.Ordinal))
                : null;
            var models = provider is { Models.Count: > 0 }
                ? provider.Models.Select(static m => (m.Id, m.Label))
                : SessionDeviceRuntime?.DispatchModels(draft.HostId, offered) is { Count: > 0 } shared
                    ? shared.Select(static m => (m.Id, Label: m.EffectiveLabel))
                    : offered.Models.Select(static m => (m.Id, m.Label));
            foreach (var (id, label) in models)
            {
                picker.Models.Add(new AwEngineModelItem(
                    id,
                    offered.Id,
                    string.IsNullOrWhiteSpace(label) ? id : label,
                    ModelIconKey: ModelIcons.KeyFor(id) ?? ModelIcons.KeyFor(label) ?? offered.Id));
            }
        }

        picker.SelectedEngineId = agent.Id;
    }

    private async Task SendDeviceDraftAsync(Project project, ProjectItem item, DeviceDraft draft, AwComposerSendPayload payload)
    {
        var composer = draft.State.Composer;
        if (_disposed || draft.Sending is not null)
        {
            return;
        }

        if (draft.Find(draft.State.AgentId) is not { } agent
            || EnsureRemoteProjectsBridge() is not { } bridge
            || AwAppHost.TryGet<IDeviceWorkspaces>() is not { } devices)
        {
            RestoreDeviceDraft(draft, payload, AppLangResources.Format(AppLangResourceKind.SessionDeviceNoAgents, draft.HostName));
            return;
        }

        using var sending = CancellationTokenSource.CreateLinkedTokenSource(draft.Lifetime.Token);
        draft.Sending = sending;
        var ct = sending.Token;
        composer.DevicePicker.IsLocked = true;
        composer.IsInputEnabled = false;
        composer.IsTurnActive = true;
        draft.State.ErrorBanner = null;
        void ShowStage(AppLangResourceKind stage) =>
            RunOnUi(() => composer.DevicePicker.ShowStatus(AppLangResources.Get(stage), isBusy: true));

        // Enforce zone policies (paused, confirmation gate, read-only override) before sending to a remote machine.
        var zoneKey = DeviceKeys.Remote(draft.HostId);
        var zonePolicy = _settings.Current.Fleet.PolicyOf(zoneKey);
        var zoneConfig = _settings.Current.Fleet.FindZone(_settings.Current.Fleet.ZoneIdOf(zoneKey));
        var zoneName = zoneConfig is { Id: FleetDeviceState.ProductionZone, Name: null or "" }
            ? null
            : zoneConfig?.Name ?? zoneConfig?.Id;
        if (zonePolicy.DispatchPaused)
        {
            draft.Sending = null;
            RunOnUi(() => RestoreDeviceDraft(draft, payload, AppLangResources.Get(AppLangResourceKind.FleetReasonZonePaused)));
            return;
        }

        var selectedPermission = zonePolicy.IsReadOnly
            ? PermissionModes.Plan
            : Remote.AwRemoteProjectsBridge.MapToCorePermission(composer.SelectedPermissionId);

        if (zonePolicy.RequireConfirmation
            && (AwAppHost.TryGet<IDeviceDispatchGate>() is not { } gate
                || !await gate.ConfirmAsync(
                    new DeviceDispatchRequest(
                        draft.HostId, draft.HostName, item.Id, item.DisplayTitle, agent.Id,
                        selectedPermission, payload.RawText ?? payload.Text, IsFollowUp: false, zoneName),
                    ct).ConfigureAwait(false)))
        {
            draft.Sending = null;
            RunOnUi(() => RestoreDeviceDraft(draft, payload, AppLangResources.Get(AppLangResourceKind.FleetGateDeclined)));
            return;
        }

        ShowStage(AppLangResourceKind.SessionDeviceStageRepository);
        var launch = new AgentLaunchOptions
        {
            Model = composer.ShowModelSelector && composer.SelectedModelId.Length > 0 ? composer.SelectedModelId : null,
            Effort = draft.EffortIds.ElementAtOrDefault(composer.SelectedEffortIndex) is { Length: > 0 } effort ? effort : null,
            Permission = selectedPermission,
            BackendRef = composer.RunningBackendRef,
        };
        var includeUncommitted = composer.DevicePicker is { ShowUncommittedChoice: true, IncludeUncommitted: true };
        var baseDirectory = SessionBaseDirectory(project, item);
        ProjectWorkspace? workspace = null;
        string error;
        try
        {
            // Off the UI thread: reading and packing a large repository takes a while.
            var made = await Task.Run(
                () => devices.CreateForSessionAsync(
                    project,
                    draft.HostId,
                    $"session/{agent.Id.ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..6]}",
                    baseDirectory,
                    includeUncommitted,
                    new StageProgress(stage => ShowStage(stage switch
                    {
                        DeviceSessionStage.Connecting => AppLangResourceKind.SessionDeviceConnecting,
                        DeviceSessionStage.Repository => AppLangResourceKind.SessionDeviceStageRepository,
                        DeviceSessionStage.Commits => AppLangResourceKind.SessionDeviceStageCommits,
                        _ => AppLangResourceKind.SessionDeviceStageWorktree,
                    })),
                    ct),
                ct).ConfigureAwait(false);
            workspace = made.Workspace;
            if (workspace is null)
            {
                error = AppLangResources.Format(AppLangResourceKind.SessionDeviceFailed, made.Error ?? "?");
            }
            else
            {
                ShowStage(AppLangResourceKind.SessionDeviceStageSession);
                var (created, deliveryError) = await bridge.StartDeviceSessionAsync(
                    workspace, agent.Id, launch, item.CustomTitle, payload, ct).ConfigureAwait(false);
                var draftReleased = Task.CompletedTask;
                await _platformServices.Dispatcher.InvokeAsync(() =>
                {
                    draftReleased = ReplaceDraftWithSession(project, item, created, deliveryError is null ? null : payload);
                }).ConfigureAwait(false);
                await draftReleased.ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            error = AppLangResources.Get(AppLangResourceKind.SessionDeviceCancelled);
        }
        catch (Exception e)
        {
            // Whatever it was, the user gets the draft back together with the reason.
            error = AppLangResources.Format(AppLangResourceKind.SessionDeviceFailed, e.Message);
        }
        finally
        {
            draft.Sending = null;
        }

        // The draft is usable again at once; the worktree made a moment ago holds nothing but what came from here.
        RunOnUi(() => RestoreDeviceDraft(draft, payload, error));
        if (workspace is not null)
        {
            var removal = await devices.RemoveAsync(
                project, workspace, force: true, deleteBranch: true, forceDeleteBranch: true, CancellationToken.None).ConfigureAwait(false);
            if (!removal.Removed)
            {
                // It stays listed under the project, where the user can remove it once the device is back.
                RunOnUi(SyncFromProjectService);
            }
        }
    }

    private static void RestoreDeviceDraft(DeviceDraft draft, AwComposerSendPayload payload, string error)
    {
        var composer = draft.State.Composer;
        composer.IsTurnActive = false;
        composer.IsCancelling = false;
        composer.IsInputEnabled = draft.Agents.Count > 0;
        composer.DevicePicker.IsLocked = false;
        composer.DevicePicker.ShowStatus(error, isBusy: false, isError: true);
        PutBack(composer, payload);
    }

    private static void PutBack(AwComposerState composer, AwComposerSendPayload payload)
    {
        composer.InputText = payload.RawText ?? payload.Text;
        composer.SetSkills(payload.Skills);
        composer.ClearAttachments();
        foreach (var attachment in payload.Attachments) composer.AddAttachment(attachment);
        composer.ClearQuotes();
        foreach (var quote in payload.Quotes ?? []) _ = composer.AddQuote(quote.SourceRole, quote.Text, quote.MessageId);
    }

    /// <summary>
    /// Puts the started session where the draft's tab was and returns the release of the draft.
    /// <paramref name="undelivered"/> goes back into the session's composer.
    /// </summary>
    private Task ReplaceDraftWithSession(Project project, ProjectItem draftItem, ProjectItem session, AwComposerSendPayload? undelivered)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var dock = GetOrCreateProjectDock(project);
        var pane = dock.Panes.GetValueOrDefault(draftItem.Id);
        var group = pane?.Group;
        if (pane is null || group is null)
        {
            // The tab was closed meanwhile, but the agent is already at work: keep it in the list.
            session.TabClosed = true;
            _projects.AddItem(project, session, activate: false);
            _projects.RemoveItem(draftItem.Id);
            SyncFromProjectService();
            return TabRegistry.ReleaseAsync(draftItem.Id);
        }

        var index = group.IndexOf(pane);
        var isInFront = ReferenceEquals(_projects.Current, project) && ReferenceEquals(dock.ActivePane, pane);
        if (isInFront)
        {
            OpenProjectItem(project, session, group);
        }
        else
        {
            _projects.AddItem(project, session, activate: false);
            dock.OpenItem(session, activate: false, targetGroup: group);
        }

        if (undelivered is not null && dock.Panes[session.Id].Content is AwRemoteAgentGuiTabView view)
        {
            PutBack(view.State.Session.Composer, undelivered);
        }

        var closing = dock.CloseTabAsync(draftItem.Id, force: true);
        if (index >= 0 && index < group.Panes.Count)
        {
            group.ReorderPane(session.Id, index);
        }

        SyncFromProjectService();
        RefreshQuickJumpSources();
        NotifyStateChanged();
        return closing;
    }

    /// <summary>Brings the commits of a session's worktree on another computer into a local branch. Merges nothing.</summary>
    private async Task FetchBackDeviceWorkspaceAsync(Project project, ProjectItem item, AwRemoteAgentGuiTabState state)
    {
        if (_disposed || state.IsFetchingBack
            || ExecutionTargets.FindWorkspace(project, item.WorkspaceId) is not { Device: { } device } workspace
            || AwAppHost.TryGet<IDeviceWorkspaces>() is not { } devices)
        {
            return;
        }

        state.IsFetchingBack = true;
        var before = state.WorkspaceSyncStatus;
        var after = before;
        RunOnUi(() => state.WorkspaceSyncStatus = AppLangResources.Get(AppLangResourceKind.SessionDeviceFetchRunning));
        try
        {
            var status = await devices.GetStatusAsync(workspace, CancellationToken.None).ConfigureAwait(false);
            if (status.ChangedFiles > 0 && !await Dialogs.ConfirmAsync(
                    AppLangResources.Get(AppLangResourceKind.SessionDeviceFetchDirtyTitle),
                    AppLangResources.Format(AppLangResourceKind.SessionDeviceFetchDirtyBody, device.HostName, status.ChangedFiles),
                    AppLangResources.Get(AppLangResourceKind.SessionDeviceFetchDirtyConfirm)).ConfigureAwait(false))
            {
                return;
            }

            var fetched = await devices.FetchBackAsync(
                project, workspace, commitDirty: status.ChangedFiles > 0, CancellationToken.None).ConfigureAwait(false);
            after = fetched.Succeeded
                ? AppLangResources.Format(AppLangResourceKind.SessionDeviceFetchDone, fetched.LocalBranch ?? "")
                : AppLangResources.Format(AppLangResourceKind.SessionDeviceFetchFailed, fetched.Error ?? status.Error ?? "?");
        }
        finally
        {
            state.IsFetchingBack = false;
            RunOnUi(() => state.WorkspaceSyncStatus = after);
        }
    }
}
