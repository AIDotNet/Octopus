using System.Text;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AwAUI.Platform;
using Octopus.App.Collab;
using Octopus.App.Localization;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Octopus.Storage;
using StreamMark.AwAUI.Extensions;

namespace Octopus.App.AwAUI.AgentGui.Live;

/// <summary>
/// Live ACP &amp; CLI conversation session controller for <c>Octopus.App.AwAUI</c>.
/// Bridges <see cref="IAwAgentTransport"/>, <see cref="IAgentCatalog"/>, <see cref="AgentCustomizationService"/>,
/// <see cref="CustomAgentPromptTracker"/>, and <see cref="AwCollabBridge"/> into <see cref="AwAgentGuiTabState"/>
/// via <see cref="AwAgentTurnBridge"/>.
/// </summary>
public sealed class AwAcpSessionController : ICollabSessionBridge, IAsyncDisposable
{
    private readonly IAwAgentTransportFactory _transportFactory;
    private readonly IAgentCatalog? _catalog;
    private readonly AgentCustomizationService? _customizations;
    private readonly ISettingsStore? _settings;
    private readonly AwCollabBridge? _collabBridge;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly CustomAgentPromptTracker _customAgentPrompt = new();
    private readonly object _turnGate = new();
    private readonly Dictionary<string, DiscoveredCustomization> _discoveredCustomAgents = new(StringComparer.OrdinalIgnoreCase);

    private IAwAgentTransport? _transport;
    private Action<AcpRuntimeEvent>? _transportEventHandler;
    private CancellationTokenSource? _activeTurnCts;
    private long _activeTurnEpoch;
    private bool _manualCancelRequested;
    private IReadOnlyList<string>? _customAgentLocationsOverride;
    private bool _disposed;

    public AwAcpSessionController(
        AwAgentGuiTabState state,
        IAwAgentTransport transport,
        IAgentCatalog? catalog = null,
        AgentCustomizationService? customizations = null,
        ISettingsStore? settings = null,
        AwCollabBridge? collabBridge = null,
        AwUiDispatcher? dispatcher = null,
        MarkdownServices? markdownServices = null,
        TimeProvider? timeProvider = null,
        string? itemId = null)
        : this(
            state,
            new SingleTransportFactory(transport ?? throw new ArgumentNullException(nameof(transport))),
            catalog,
            customizations,
            settings,
            collabBridge,
            dispatcher,
            markdownServices,
            timeProvider,
            itemId)
    {
    }

    public AwAcpSessionController(
        AwAgentGuiTabState state,
        IAwAgentTransportFactory transportFactory,
        IAgentCatalog? catalog = null,
        AgentCustomizationService? customizations = null,
        ISettingsStore? settings = null,
        AwCollabBridge? collabBridge = null,
        AwUiDispatcher? dispatcher = null,
        MarkdownServices? markdownServices = null,
        TimeProvider? timeProvider = null,
        string? itemId = null)
    {
        State = state ?? throw new ArgumentNullException(nameof(state));
        _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        _catalog = catalog;
        _customizations = customizations;
        _settings = settings;
        _collabBridge = collabBridge;
        _dispatcher = dispatcher;
        ItemId = string.IsNullOrWhiteSpace(itemId) ? "aw-agent-" + Guid.NewGuid().ToString("N")[..8] : itemId;
        Bridge = new AwAgentTurnBridge(State, dispatcher, markdownServices, timeProvider);
    }

    public AwAgentGuiTabState State { get; }

    public AwAgentTurnBridge Bridge { get; }

    public string ItemId { get; }

    public string AgentId => State.AgentId;

    public string DisplayTitle => string.IsNullOrWhiteSpace(State.AgentName) ? State.AgentId : State.AgentName;

    public string WorkingDirectory => State.WorkingDirectory;

    public bool IsBusy => State.IsBusy || Bridge.IsTurnActive;

    public bool IsConnected => _transport?.IsConnected ?? false;

    public string? CurrentStatusDetail => State.StatusText;

    public string? SessionId => _transport?.SessionId;

    public string? ActiveModelId => State.Composer.SelectedModelId;

    public long? CurrentSessionGeneration => Bridge.SessionGeneration;

    public bool TracksActiveTurn => true;

    public bool HasActiveTurn => Bridge.IsTurnActive;

    /// <summary>Custom agents discovered from the configured agent file locations.</summary>
    public IReadOnlyList<DiscoveredCustomization> DiscoveredCustomAgents =>
        _discoveredCustomAgents.Values.ToList();

    /// <summary>
    /// Starts (or reconnects) the underlying <see cref="IAwAgentTransport"/> session, wires interactive approval
    /// callbacks, populates composer options, discovers custom agents, and registers with <see cref="AwCollabBridge"/>.
    /// </summary>
    public async Task<AcpSessionStartResult> StartAsync(
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await DisposeTransportAsync().ConfigureAwait(false);

        UpdateAgentMetadataOnUi(State.AgentId);
        RunOnUi(() => State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting));

        var transport = _transportFactory.Create(State.AgentId);
        var generation = Bridge.BeginSession(transport.ProtocolVersion);

        void OnTransportEvent(AcpRuntimeEvent evt) => Bridge.EnqueueEvent(evt, generation);
        transport.EventReceived += OnTransportEvent;
        _transport = transport;
        _transportEventHandler = OnTransportEvent;

        var callbacks = new AcpSessionCallbacks
        {
            PreferredProtocolVersion = AcpProtocolConstants.DefaultPreferredProtocolVersion,
            EnableFormElicitation = true,
            EnableUrlElicitation = true,
            EnablePromptSuggestions = true,
            GetActivePermissionMode = () => State.Composer.SelectedPermissionId,
            AutoApproveToolCall = Bridge.AutoApproveToolCall,
            OnPermissionRequest = Bridge.HandlePermissionRequestAsync,
            OnQuestionRequest = Bridge.HandleQuestionRequestAsync,
            OnFormElicitationRequest = Bridge.HandleFormElicitationRequestAsync,
            OnUrlElicitationRequest = Bridge.HandleUrlElicitationRequestAsync,
        };

        var request = new AwAgentTransportStartRequest(
            AgentId: State.AgentId,
            WorkingDirectory: State.WorkingDirectory,
            ResumeSessionId: resumeSessionId,
            PermissionMode: State.Composer.SelectedPermissionId,
            InitialModelId: string.IsNullOrWhiteSpace(State.Composer.SelectedModelId) ? null : State.Composer.SelectedModelId);

        AcpSessionStartResult started;
        try
        {
            started = await transport.StartAsync(request, callbacks, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DisposeTransportAsync().ConfigureAwait(false);
            RunOnUi(() => State.StatusText = $"{AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError)}: {ex.Message}");
            throw;
        }

        Bridge.ApplySessionStart(started, transport.SourceLabel, transport.ProtocolVersion);
        RefreshCustomAgents(_customAgentLocationsOverride);
        _collabBridge?.RegisterSession(this);
        return started;
    }

    /// <summary>Sends a prompt produced by <see cref="AwAgentComposerView"/>.</summary>
    public Task<AcpPromptResult> SendPromptAsync(
        AwComposerSendPayload payload,
        IReadOnlyList<CollabMentionReference>? mentions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!string.IsNullOrWhiteSpace(payload.CustomAgentId))
        {
            SelectCustomAgent(payload.CustomAgentId);
        }

        return SendPromptAsync(payload.Text, payload.Attachments, mentions, cancellationToken);
    }

    /// <summary>
    /// Sends a user prompt over the active transport, applying custom agent instruction injection/change detection (#344)
    /// and <c>&lt;octopus-mentions&gt;</c> context assembly (#370/#372) to the wire prompt while keeping the visible
    /// user timeline bubble clean.
    /// </summary>
    public async Task<AcpPromptResult> SendPromptAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments = null,
        IReadOnlyList<CollabMentionReference>? mentions = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var transport = _transport ?? throw new InvalidOperationException("Session has not been started.");

        var visibleText = text ?? string.Empty;
        var selectedCustomAgent = ResolveSelectedCustomAgent();
        CustomAgentPromptTracker.PendingPrompt? pendingAgentPrompt;
        try
        {
            pendingAgentPrompt = PrepareCustomAgentPrompt(selectedCustomAgent);
        }
        catch (InvalidDataException ex)
        {
            RunOnUi(() =>
            {
                State.Messages.Add(new AwTimelineMessageItem
                {
                    Id = "msg-error-" + Guid.NewGuid().ToString("N")[..8],
                    Kind = AwTimelineItemKind.Error,
                    Text = ex.Message,
                });
                State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError);
            });
            throw;
        }

        var wirePrompt = visibleText;
        if (mentions is { Count: > 0 } && _collabBridge is not null)
        {
            wirePrompt = _collabBridge.AppendMentionContext(ItemId, wirePrompt, mentions, linkSessions: true);
        }

        if (pendingAgentPrompt is not null)
        {
            wirePrompt = pendingAgentPrompt.Text + "\n\n" + wirePrompt;
        }

        var acpAttachments = ConvertAttachments(attachments);
        var epoch = Bridge.BeginUserTurn(visibleText, attachments);

        CancellationTokenSource turnCts;
        lock (_turnGate)
        {
            _activeTurnCts?.Dispose();
            turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeTurnCts = turnCts;
            _activeTurnEpoch = epoch;
            _manualCancelRequested = false;
        }

        var promptWrittenConfirmed = 0;
        Action? onPromptWritten = pendingAgentPrompt is null
            ? null
            : () =>
            {
                if (Interlocked.Exchange(ref promptWrittenConfirmed, 1) == 0)
                {
                    pendingAgentPrompt.ConfirmWritten();
                }
            };

        try
        {
            var result = await transport.PromptAsync(wirePrompt, acpAttachments, onPromptWritten, turnCts.Token).ConfigureAwait(false);
            Bridge.EndUserTurn(epoch, result);
            return result;
        }
        catch (OperationCanceledException) when (WasManuallyCancelled() || cancellationToken.IsCancellationRequested)
        {
            Bridge.CancelUserTurn(epoch);
            throw;
        }
        catch (Exception ex)
        {
            Bridge.FailUserTurn(epoch, ex.Message);
            throw;
        }
        finally
        {
            lock (_turnGate)
            {
                if (ReferenceEquals(_activeTurnCts, turnCts))
                {
                    _activeTurnCts = null;
                    _activeTurnEpoch = 0;
                }
            }

            turnCts.Dispose();
        }
    }

    /// <summary>Interrupts the running turn, cancels pending approvals, and drops late trailing events.</summary>
    public async Task CancelTurnAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? cts;
        long epoch;
        lock (_turnGate)
        {
            _manualCancelRequested = true;
            cts = _activeTurnCts;
            epoch = _activeTurnEpoch;
        }

        Bridge.CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        else if (Bridge.IsTurnActive)
        {
            Bridge.CancelUserTurn(epoch);
        }

        if (_transport is { } transport)
        {
            try
            {
                await transport.CancelAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
    }

    /// <summary>Switches the active agent in place, restarting the transport and resetting custom-agent prompt state.</summary>
    public async Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        if (IsBusy)
        {
            await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        _customAgentPrompt.Reset();

        UpdateAgentMetadataOnUi(agentId);
        return await StartAsync(resumeSessionId: null, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Switches the active model on the live transport and updates <see cref="AwComposerState"/>.</summary>
    public async Task SelectModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        if (_transport is { IsConnected: true } transport)
        {
            await transport.SetModelAsync(modelId, cancellationToken).ConfigureAwait(false);
        }

        RunOnUi(() =>
        {
            State.Composer.EnginePicker.SelectModel(modelId);
            var matched = State.Composer.EnginePicker.Models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal));
            State.Composer.SelectedModelId = modelId;
            State.Composer.SelectedModelLabel = matched?.Label ?? modelId;
        });
    }

    /// <summary>Switches the active ACP session mode on the live transport and updates <see cref="AwComposerState"/>.</summary>
    public async Task SelectModeAsync(string modeId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modeId);

        if (_transport is { IsConnected: true } transport)
        {
            await transport.SetModeAsync(modeId, cancellationToken).ConfigureAwait(false);
        }

        RunOnUi(() => State.Composer.SelectMode(modeId));
    }

    /// <summary>Updates the active permission level and forwards supported mode changes to the transport.</summary>
    public async Task SelectPermissionAsync(string permissionId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionId);

        RunOnUi(() => State.Composer.SelectPermission(permissionId));

        if (_transport is { IsConnected: true } transport
            && transport.Modes?.AvailableModes.Any(m => string.Equals(m.Id, permissionId, StringComparison.Ordinal)) == true)
        {
            await transport.SetModeAsync(permissionId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Selects or clears a custom agent file so the next prompt injects activation/deactivation instructions.</summary>
    public void SelectCustomAgent(string? customAgentId)
    {
        RunOnUi(() =>
        {
            if (string.IsNullOrWhiteSpace(customAgentId))
            {
                State.Composer.SelectMode(State.Composer.SelectedModeId);
            }
            else
            {
                State.Composer.SelectCustomAgent(customAgentId);
            }
        });
    }

    /// <summary>
    /// Rescans configured custom agent file locations via <see cref="AgentCustomizationService"/> (enforcing
    /// #344 project-local symlink and escaping directory link rejection) and refreshes <see cref="AwComposerState.CustomAgentChoices"/>.
    /// </summary>
    public IReadOnlyList<DiscoveredCustomization> RefreshCustomAgents(IReadOnlyList<string>? enabledLocations = null)
    {
        if (enabledLocations is not null)
        {
            _customAgentLocationsOverride = enabledLocations;
        }

        if (_customizations is null)
        {
            return [];
        }

        var locations = enabledLocations
            ?? _customAgentLocationsOverride
            ?? GetConfiguredAgentFileLocations();

        var discovered = _customizations.Discover(CustomizationKind.AgentFile, locations, State.WorkingDirectory);

        RunOnUi(() =>
        {
            _discoveredCustomAgents.Clear();
            State.Composer.CustomAgentChoices.Clear();

            var selectedId = State.Composer.SelectedCustomAgentId;
            foreach (var item in discovered)
            {
                _discoveredCustomAgents[item.Name] = item;
                State.Composer.CustomAgentChoices.Add(new AwChoiceItem(
                    Id: item.Name,
                    Label: item.DisplayName,
                    Description: item.Description,
                    Meta: item.Scope == SkillInstallScope.ProjectLocal ? "Project" : "User",
                    IsSelected: string.Equals(item.Name, selectedId, StringComparison.OrdinalIgnoreCase),
                    IsCustomAgent: true));
            }
        });

        return discovered;
    }

    /// <summary>Dismisses one background async task entry from <see cref="AwActivityTrayState"/>.</summary>
    public bool DismissBackgroundActivity(string id) => Bridge.DismissBackgroundActivity(id);

    /// <summary>Clears all background async task entries from <see cref="AwActivityTrayState"/>.</summary>
    public void ClearBackgroundActivities() => Bridge.ClearBackgroundActivities();

    /// <summary>Populates <see cref="AwComposerState.MentionPicker"/> via <see cref="AwCollabBridge"/>.</summary>
    public void RefreshMentionPicker(string? query = null)
    {
        if (_collabBridge is null)
        {
            return;
        }

        RunOnUi(() => _collabBridge.PopulateMentionPicker(State.Composer.MentionPicker, ItemId, query));
    }

    /// <summary>Binds UI callbacks on an <see cref="AwAgentGuiTabView"/> to this live session controller.</summary>
    public void BindToTabView(AwAgentGuiTabView tabView)
    {
        ArgumentNullException.ThrowIfNull(tabView);
        tabView.State = State;
        tabView.OnSend = payload => _ = SendPromptAsync(payload);
        tabView.OnStop = () => _ = CancelTurnAsync();
        tabView.OnDismissBackgroundActivity = id => DismissBackgroundActivity(id);
        tabView.OnClearBackgroundActivities = ClearBackgroundActivities;
    }

    Task<bool> ICollabSessionBridge.DeliverCollabPromptAsync(
        string promptText,
        string? threadId,
        string? taskId,
        CancellationToken cancellationToken) =>
        DeliverCollabPromptInternalAsync(promptText, cancellationToken);

    Task ICollabSessionBridge.CancelActiveTurnAsync() => CancelTurnAsync();

    public string ReadRecentSummary(int maxTurns = 5)
    {
        var sb = new StringBuilder();
        var count = 0;
        for (var i = State.Messages.Count - 1; i >= 0 && count < maxTurns; i--)
        {
            var msg = State.Messages[i];
            if (msg.Kind is not (AwTimelineItemKind.User or AwTimelineItemKind.Assistant))
            {
                continue;
            }

            var text = msg.EffectiveSearchableText.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var preview = text.Length > 200 ? text[..200] + "…" : text;
            sb.Insert(0, $"[{msg.Kind}] {preview}\n");
            count++;
        }

        return sb.ToString().TrimEnd();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _collabBridge?.UnregisterSession(ItemId);
        await CancelTurnAsync().ConfigureAwait(false);
        await DisposeTransportAsync().ConfigureAwait(false);
        Bridge.Dispose();
    }

    private async Task<bool> DeliverCollabPromptInternalAsync(string promptText, CancellationToken cancellationToken)
    {
        if (_disposed || !IsConnected)
        {
            return false;
        }

        try
        {
            await SendPromptAsync(promptText, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private DiscoveredCustomization? ResolveSelectedCustomAgent()
    {
        var selectedId = State.Composer.SelectedCustomAgentId;
        if (string.IsNullOrWhiteSpace(selectedId))
        {
            return null;
        }

        if (_discoveredCustomAgents.TryGetValue(selectedId, out var found))
        {
            return found;
        }

        // Rescan on demand if the selection was set before RefreshCustomAgents ran.
        RefreshCustomAgents(_customAgentLocationsOverride);
        return _discoveredCustomAgents.GetValueOrDefault(selectedId);
    }

    private CustomAgentPromptTracker.PendingPrompt? PrepareCustomAgentPrompt(DiscoveredCustomization? agent)
    {
        try
        {
            var rejectLinks = agent?.Scope == SkillInstallScope.ProjectLocal;
            return _customAgentPrompt.Prepare(
                agent?.Name,
                agent?.DisplayName,
                agent?.SourcePath,
                path => AgentCustomizationService.ReadBounded(path, rejectLinks));
        }
        catch (InvalidDataException ex) when (agent is not null)
        {
            throw new InvalidDataException(
                AppLangResources.Format(AppLangResourceKind.AgentGuiCustomAgentUnreadable, (object?)agent.DisplayName),
                ex);
        }
    }

    private IReadOnlyList<string> GetConfiguredAgentFileLocations()
    {
        if (_settings is null)
        {
            return [];
        }

        return _settings.Current.Agents.Customizations.AgentFileLocations
            .Where(static l => l.Enabled && !string.IsNullOrWhiteSpace(l.Path))
            .Select(static l => l.Path)
            .ToList();
    }

    private void UpdateAgentMetadataOnUi(string agentId)
    {
        var def = _catalog?.Find(agentId);
        var resolvedId = def?.Id ?? agentId;
        var resolvedName = def?.Name ?? resolvedId;

        RunOnUi(() =>
        {
            State.AgentId = resolvedId;
            State.AgentName = resolvedName;
            State.Composer.EnginePicker.SelectedEngineId = resolvedId;
            State.Composer.SelectedModelIconKey = resolvedId;

            if (_catalog is not null && State.Composer.EnginePicker.Engines.Count == 0)
            {
                foreach (var candidate in _catalog.Definitions)
                {
                    if (candidate.Acp is null)
                    {
                        continue;
                    }

                    State.Composer.EnginePicker.Engines.Add(new AwEngineTabItem(
                        Id: candidate.Id,
                        Name: candidate.Name,
                        AgentId: candidate.Id,
                        IsRunning: string.Equals(candidate.Id, resolvedId, StringComparison.OrdinalIgnoreCase)));
                }
            }
        });
    }

    private bool WasManuallyCancelled()
    {
        lock (_turnGate)
        {
            return _manualCancelRequested;
        }
    }

    private async Task DisposeTransportAsync()
    {
        var transport = Interlocked.Exchange(ref _transport, null);
        var handler = Interlocked.Exchange(ref _transportEventHandler, null);
        if (transport is null)
        {
            return;
        }

        if (handler is not null)
        {
            transport.EventReceived -= handler;
        }

        await transport.DisposeAsync().ConfigureAwait(false);
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.InvokeAsync(action).GetAwaiter().GetResult();
    }

    private static IReadOnlyList<AcpPromptAttachment>? ConvertAttachments(IReadOnlyList<AwAttachmentChip>? chips)
    {
        if (chips is not { Count: > 0 })
        {
            return null;
        }

        var list = new List<AcpPromptAttachment>(chips.Count);
        foreach (var chip in chips)
        {
            list.Add(new AcpPromptAttachment
            {
                Kind = chip.IsImage ? "image" : "file",
                Path = chip.FullPath ?? chip.Label,
                DisplayName = chip.Label,
            });
        }

        return list;
    }

    private sealed class SingleTransportFactory(IAwAgentTransport transport) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => transport;
    }
}
