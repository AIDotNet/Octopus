using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.Agents.Providers;
using Octopus.Agents.Sessions;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Common.Icons;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Plugins.Live;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Common;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Core.Usage;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Octopus.Runtime;
using Octopus.Storage;
using StreamMark.AwAUI.Extensions;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Live ACP &amp; CLI conversation session controller for <c>Octopus.App</c>.
/// Bridges <see cref="IAwAgentTransport"/>, <see cref="IAgentCatalog"/>, <see cref="AgentCustomizationService"/>,
/// <see cref="CustomAgentPromptTracker"/>, and <see cref="AwCollabBridge"/> into <see cref="AwAgentGuiTabState"/>
/// via <see cref="AwAgentTurnBridge"/>.
/// </summary>
public sealed partial class AwAcpSessionController : ICollabSessionBridge, IAsyncDisposable
{
    private readonly IAwAgentTransportFactory _transportFactory;
    private readonly IAgentCatalog? _catalog;
    private readonly AgentCustomizationService? _customizations;
    private readonly ISettingsStore? _settings;
    private readonly AwCollabBridge? _collabBridge;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly IItemActivityService? _activityService;
    private readonly TimeProvider _timeProvider;
    private readonly CustomAgentPromptTracker _customAgentPrompt = new();

    /// <summary>How long a follow-up prompt waits for the turn it interrupted to unwind.</summary>
    private static readonly TimeSpan CancelledTurnSettleTimeout = TimeSpan.FromSeconds(5);

    private readonly object _turnGate = new();
    private readonly object _connectGate = new();
    private readonly object _modelSyncGate = new();
    private readonly SemaphoreSlim _idleGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dictionary<string, DiscoveredCustomization> _discoveredCustomAgents = new(StringComparer.OrdinalIgnoreCase);

    private IAwAgentTransport? _transport;
    private ProviderSessionLease? _providerLease;
    private string? _launchedCodexCuaPipe;
    private int _codexCuaPipeFailureObserved;

    internal Func<IReadOnlyList<string>>? CodexWindowsPipeEnumerator { get; set; }

    // Keep the user's choice separate from the effective provider. Reconnects and forks must not
    // accidentally turn a following session into an explicit selection of the last active route.
    internal bool FollowsTakeover { get; set; }

    internal bool RefreshFollowedBackend(AgentTakeover? binding)
    {
        if (!FollowsTakeover || !IsConnected || LaunchedBackendRef is null) return false;
        var providerId = _providerLease is { } lease ? lease.CurrentProviderId : binding?.ProviderId;
        var backend = providerId is null ? null : AgentBackendRefs.Provider(providerId);
        if (backend == LaunchedBackendRef) return false;
        ConfiguredBackendRef = backend;
        LaunchedBackendRef = backend;
        if (backend is null) State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.TakeoverReconnect);
        return true;
    }

    internal void SetProviderLease(ProviderSessionLease? lease) => Interlocked.Exchange(ref _providerLease, lease)?.Dispose();

    internal bool IsModelConfirmedOnTransport(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        string? confirmedModel;
        bool hasPendingModel;
        lock (_modelSyncGate)
        {
            confirmedModel = _confirmedTransportModelId;
            hasPendingModel = !string.IsNullOrWhiteSpace(_pendingModelId)
                || (_inFlightModelSwitchTask is { IsCompleted: false });
        }

        if (hasPendingModel || string.IsNullOrWhiteSpace(confirmedModel))
        {
            return false;
        }

        var expectedTransportModel = ApplyModelPrefixIfNeeded(modelId, ModelPrefix);
        return string.Equals(expectedTransportModel, confirmedModel, StringComparison.OrdinalIgnoreCase);
    }

    internal bool TrySwitchProvider(
        ProviderSessionLease? next,
        IReadOnlyDictionary<string, string>? environment,
        string? backend,
        string? model,
        string? nextModelPrefix = null)
    {
        if (IsBusy || !IsConnected || next is null || _providerLease is null || AccountEnvironment is null || environment is null
            || string.IsNullOrWhiteSpace(model))
        {
            return false;
        }

        if (!string.Equals(ModelPrefix ?? string.Empty, nextModelPrefix ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        if (!IsModelConfirmedOnTransport(model))
        {
            return false;
        }

        if (!_providerLease.TrySwitchTo(next, AccountEnvironment, environment))
        {
            return false;
        }

        next.Dispose();
        LaunchedBackendRef = backend;
        ConfiguredInitialModelId = null;
        return true;
    }
    private Action<AcpRuntimeEvent>? _transportEventHandler;
    private Task<AcpSessionStartResult>? _connectTask;
    private AcpSessionStartResult? _lastStartResult;
    private ActiveTurn? _activeTurn;
    private Func<AcpToolCallUpdate, bool>? _controllerAutoApproveToolCall;
    private int _collabDeliveryInFlight;
    private int _promptSendInFlight;
    private long _lastActivityUtcTicks;
    private int _pluginSessionStartedNotified;
    private int _pluginSessionEndedNotified;
    private string? _lastPluginState;
    private bool _lastPluginWaitingApproval;
    private bool _isIdleSuspended;
    private bool _holdsProcessBoundWork;
    private bool _keepAlivePinned;
    private bool _syncingComposerFromController;
    private IReadOnlyList<string>? _customAgentLocationsOverride;
    private string? _pendingEditedContextPreamble;
    private string? _pendingHandoffContext;
    private AwSessionTaskMemory? _taskMemory;
    private object? _memoryReminder;
    private string? _pendingInitialPrompt;
    private string? _confirmedTransportModelId;
    private string? _pendingModelId;
    private Task? _inFlightModelSwitchTask;
    private Task? _inFlightAgentSwitchTask;
    private bool _reconnectingForCustomModel;
    private int _initialPromptDispatchInFlight;
    private int _queueDraining;
    private int _queueDrainHolds;
    private int _retryInFlight;
    private int _historyLoadDepth;
    private volatile bool _sessionStartedWithPromptSuggestions;
    private bool _hasStartedOnce;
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
        string? itemId = null,
        IItemActivityService? activityService = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        Func<IReadOnlyList<AcpMcpServerConfig>>? extraMcpServersProvider = null)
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
            itemId,
            activityService,
            botScheduleMcp,
            extraMcpServersProvider)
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
        string? itemId = null,
        IItemActivityService? activityService = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        Func<IReadOnlyList<AcpMcpServerConfig>>? extraMcpServersProvider = null)
    {
        State = state ?? throw new ArgumentNullException(nameof(state));
        _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        _catalog = catalog;
        _customizations = customizations;
        _settings = settings;
        _collabBridge = collabBridge;
        _dispatcher = dispatcher;
        _activityService = activityService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastActivityUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        BotScheduleMcp = botScheduleMcp;
        ExtraMcpServersProvider = extraMcpServersProvider;
        ItemId = string.IsNullOrWhiteSpace(itemId) ? "aw-agent-" + Guid.NewGuid().ToString("N")[..8] : itemId;
        Bridge = new AwAgentTurnBridge(State, dispatcher, markdownServices, _timeProvider);
        Bridge.OnPlanCleared = () =>
        {
            if (_taskMemory is { } memory) _taskMemory = memory with { Tasks = [] };
        };
        Bridge.OnContextCompacted = () => Volatile.Write(ref _memoryReminder, new object());
        Bridge.SetAgentDefinition(_catalog?.Find(State.AgentId));
        Bridge.IsModelPinned = (engineId, modelId) =>
            _settings?.Current.Agents.IsModelPinned(engineId, modelId) == true;
        Bridge.HasPendingModelSelection = () =>
            HasPendingModelSwitch
            || !string.IsNullOrWhiteSpace(ConfiguredInitialModelId)
            || _reconnectingForCustomModel;
        Bridge.IsManagedProviderBackend = () =>
            AwAgentTurnBridge.IsManagedProviderBackendRef(
                LaunchedBackendRef ?? ConfiguredBackendRef ?? State.Composer.RunningBackendRef);
        Bridge.EvaluateToolMiddlewareBeforeAsync = (toolCall, ct) =>
            PluginHost is { Agents.HasApprovalHooks: true } host
                ? host.Agents.EvaluateApprovalHooksAsync(
                    ItemId,
                    State.AgentId,
                    State.WorkingDirectory,
                    toolCall.Name ?? toolCall.Title,
                    toolCall.Kind,
                    toolCall.RawInput?.GetRawText(),
                    ct)
                : Task.FromResult(AwPluginToolVerdict.None);
        Bridge.OnToolMiddlewareAfter = (toolName, toolKind, succeeded, durationMs, outputSummary) =>
        {
            if (PluginHost is { ToolMiddleware.HasMiddlewares: true } host)
            {
                _ = host.ToolMiddleware.NotifyAfterAsync(
                    ItemId,
                    State.AgentId,
                    State.WorkingDirectory,
                    toolName,
                    toolKind,
                    succeeded,
                    durationMs,
                    outputSummary);
            }
        };
        Bridge.OnTurnStarted = modelId =>
            PluginHost?.Agents.NotifyTurnStarted(ItemId, State.AgentId, modelId);
        Bridge.OnTurnFinished = (stopReason, cancelled, durationSeconds, totalTokens, error) =>
            PluginHost?.Agents.NotifyTurnFinished(ItemId, State.AgentId, stopReason, cancelled, durationSeconds, totalTokens, error);
        Bridge.OnToolCalled = (toolName, toolKind, status) =>
            PluginHost?.Agents.NotifyToolCalled(ItemId, State.AgentId, toolName, toolKind, status);
        Bridge.TitleUpdated += HandleBridgeTitleUpdated;
        Bridge.CustomConfigOptionChanged += HandleBridgeCustomConfigOptionChanged;
        Bridge.OnPlanRevisionFeedback = HandlePlanRevisionFeedback;
        Bridge.OnActivityChanged = activity =>
        {
            RecordActivity();
            _activityService?.ReportStatus(ItemId, activity);
            NotifyPluginSessionState(activity);
        };
        if (_activityService is not null)
        {
            Bridge.OnTurnCancelledActivity = () =>
            {
                RecordActivity();
                _activityService.ReportCancelled(ItemId);
            };
            Bridge.OnSessionClosedActivity = () => _activityService.ResetToIdle(ItemId);
            Bridge.OnBackgroundWorkLost = () => _activityService.ClearBackgroundWork(ItemId);
            State.ActivityTray.PropertyChanged += HandleActivityTrayPropertyChanged;
        }

        SyncSettingsToComposer();
        _settings?.Changed += HandleSettingsChanged;
        if (_catalog is not null)
        {
            State.Composer.PermissionModesOf = id => _catalog.Find(id)?.GuiPermissionModes();
            if (_catalog.Find(State.AgentId) is { } initialDefinition)
            {
                State.Composer.SetSupportedPermissions(initialDefinition.GuiPermissionModes());
            }
        }

        State.Composer.PropertyChanged += HandleComposerPropertyChanged;
        State.HostVisibilityChanged += HandleHostVisibilityChanged;
    }

    public AwAgentGuiTabState State { get; }

    public AwAgentTurnBridge Bridge { get; }

    public AwPluginRuntimeHost? PluginHost { get; init; }

    /// <summary>Where this session reports its speed, token and context figures; null reports nothing.</summary>
    public ISessionTelemetryService? Telemetry
    {
        get;
        init
        {
            field = value;
            Bridge.Telemetry = value is null ? null : new AwSessionTelemetryReporter(value, ItemId, State, _timeProvider);
        }
    }

    public string? ProjectId { get; init; }

    /// <summary>Usage budget circuit breaker consulted before every turn; null leaves turns ungated.</summary>
    public IUsageBudgetGuard? BudgetGuard { get; init; }

    public string ItemId { get; }

    public string AgentId => State.AgentId;

    public string DisplayTitle => string.IsNullOrWhiteSpace(State.AgentName) ? State.AgentId : State.AgentName;

    public string WorkingDirectory => State.WorkingDirectory;

    public bool IsBusy => State.IsBusy || Bridge.IsTurnActive || Volatile.Read(ref _promptSendInFlight) != 0;

    bool ICollabSessionBridge.IsBusy => IsBusy || Volatile.Read(ref _collabDeliveryInFlight) != 0;

    public bool IsConnected => _transport?.IsConnected ?? false;

    /// <summary>True while an ACP session start or reconnect is currently running.</summary>
    public bool IsConnectInFlight
    {
        get
        {
            lock (_connectGate)
            {
                return _connectTask is { IsCompleted: false };
            }
        }
    }

    public bool IsAwaitingIdle => _transport?.IsAwaitingIdle ?? false;

    public string? CurrentStatusDetail => State.StatusText;

    public string? SessionId => _transport?.SessionId;

    public string? ActiveModelId => State.Composer.SelectedModelId;

    public long? CurrentSessionGeneration => Bridge.SessionGeneration;

    public CollabLaunchEvidence? LaunchedEvidence
    {
        get
        {
            if (!IsConnected) return null;
            var effectiveBackendRef = LaunchedBackendRef ?? ConfiguredBackendRef;
            var isManagedOrTunnel = AgentBackendRefs.TryParseProvider(effectiveBackendRef, out _)
                || AgentBackendRefs.TryParseTunnel(effectiveBackendRef, out _)
                || (!string.IsNullOrWhiteSpace(effectiveBackendRef)
                    && !effectiveBackendRef.StartsWith("account:", StringComparison.OrdinalIgnoreCase));
            var def = _catalog?.Find(State.AgentId);
            var vendor = !isManagedOrTunnel && !string.IsNullOrWhiteSpace(def?.ModelVendor)
                ? def.ModelVendor.Trim().ToLowerInvariant()
                : null;
            var source = vendor is not null ? "agent_catalog" : "unknown";
            return new CollabLaunchEvidence(
                AccountDirectory: null,
                WorkingDirectory: State.WorkingDirectory,
                AccountId: null,
                BackendRef: effectiveBackendRef,
                ModelVendor: vendor,
                ModelVendorSource: source,
                Generation: Bridge.SessionGeneration,
                RuntimeSessionId: SessionId);
        }
    }

    /// <summary>Collaboration isolation mode assigned to this session item (e.g. <c>read_only</c>).</summary>
    public string? CollabIsolation { get; init; }

    /// <summary>Optional callback invoked when a collaboration prompt write reaches the live ACP transport.</summary>
    public Action<string, string?, string?, string?, long?>? OnCollabPromptWritten { get; set; }

    /// <summary>Optional callback invoked whenever a collaboration turn finishes, regardless of queued prompts.</summary>
    public Action<string, CollabTurnRef, bool, string?, string?>? OnCollabTurnEnded { get; set; }

    /// <summary>Optional callback invoked once the session is truly idle (including after collab delivery release and ACP v2 settling).</summary>
    public Action<string>? OnCollabSessionIdle { get; set; }

    /// <summary>Optional callback invoked when this session controller is disposed/closed.</summary>
    public Action<string>? OnCollabSessionDisposed { get; set; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CollabTurnRef> _queuedCollabTurnRefs = new(StringComparer.Ordinal);

    public bool TracksActiveTurn => true;

    public bool HasActiveTurn => Bridge.IsTurnActive;

    /// <summary>Wall-clock UTC timestamp of the last user/session activity used by <see cref="AwAcpIdleReaper"/> (#431).</summary>
    public DateTimeOffset LastActivityAt => new(Interlocked.Read(ref _lastActivityUtcTicks), TimeSpan.Zero);

    /// <summary>True after the background ACP transport was automatically disconnected due to inactivity while preserving session history (#431).</summary>
    public bool IsIdleSuspended => Volatile.Read(ref _isIdleSuspended);

    internal bool IsDisposed => _disposed;

    /// <summary>
    /// Raised when this controller releases its live transport (idle suspension, handoff, or disposal) so any
    /// attached remote mirror can instruct remote peers to re-attach via headless recovery.
    /// </summary>
    internal event EventHandler? RemoteMirrorDetached;

    /// <summary>When true, prevents automatic idle suspension for this session (#431).</summary>
    public bool KeepAlivePinned
    {
        get => Volatile.Read(ref _keepAlivePinned);
        set => Volatile.Write(ref _keepAlivePinned, value);
    }

    private void NotifyPluginSessionState(ItemActivity activity)
    {
        var host = PluginHost;
        if (host is null)
        {
            return;
        }

        var nextState = activity switch
        {
            ItemActivity.Working => "working",
            ItemActivity.Waiting => "waiting",
            ItemActivity.Error => "error",
            _ => "ready",
        };
        var isWaitingApproval = activity == ItemActivity.Waiting || Bridge.HasPendingApprovals;
        if (string.Equals(_lastPluginState, nextState, StringComparison.Ordinal)
            && _lastPluginWaitingApproval == isWaitingApproval)
        {
            return;
        }

        _lastPluginState = nextState;
        _lastPluginWaitingApproval = isWaitingApproval;
        host.Agents.NotifySessionStateChanged(
            ItemId,
            State.AgentId,
            nextState,
            phase: nextState,
            statusDetail: State.StatusText,
            activeTool: null,
            isWaitingApproval: isWaitingApproval);
    }

    /// <summary>Records wall-clock activity to reset the idle disconnect countdown (#431).</summary>
    public void RecordActivity() =>
        Interlocked.Exchange(ref _lastActivityUtcTicks, _timeProvider.GetUtcNow().UtcTicks);

    /// <summary>The idle countdown starts when the user leaves the tab, not at the last turn they were still reading.</summary>
    private void HandleHostVisibilityChanged(object? sender, bool visible) => RecordActivity();

    private void HandleActivityTrayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AwActivityTrayState.HasBackgroundWork))
        {
            _activityService?.ReportBackgroundWork(ItemId, State.ActivityTray.HasBackgroundWork);
        }
    }

    /// <summary>
    /// Remembers work that lives inside the agent process and outlasts its turn. The agent reports these tool calls as
    /// completed as soon as they are started, so the activity tray cannot tell that they are still running.
    /// </summary>
    private void TrackProcessBoundWork(AcpRuntimeEvent evt)
    {
        if (evt is not AcpToolCallEvent { IsReplay: false, Update: { } update })
        {
            return;
        }

        var isBackgroundCommand = update is { IsBackground: true, IsSubagentLaunch: false }
            && string.IsNullOrWhiteSpace(update.SubagentType);
        if (isBackgroundCommand || IsSchedulingTool(update.Name) || IsSchedulingTool(update.Kind))
        {
            Volatile.Write(ref _holdsProcessBoundWork, true);
        }
    }

    private static bool IsSchedulingTool(string? name) =>
        name is "ScheduleWakeup" or "CronCreate" or "Monitor" or "Workflow";

    private string? CaptureLaunchedCodexCuaPipe(
        IReadOnlyDictionary<string, string>? launchEnv,
        IReadOnlyList<AcpMcpServerConfig> mcpServers)
    {
        if (!string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var codexHome = ResolveEnvValue(launchEnv, "CODEX_HOME") ?? Path.Combine(ResolveUserHome(), ".codex");
        var fromConfig = CodexNativeConfigSync.TryReadSkyCuaPipe(Path.Combine(codexHome, "config.toml"));
        if (!string.IsNullOrWhiteSpace(fromConfig))
        {
            return fromConfig;
        }

        foreach (var server in mcpServers)
        {
            if (server.Env is null) continue;
            foreach (var (k, v) in server.Env)
            {
                if (string.Equals(k, CodexNativeConfigSync.SkyCuaNativePipeDirectoryEnv, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(v))
                {
                    return v.Trim();
                }
            }
        }

        return null;
    }

    private string? ResolveEffectiveCodexCuaPipe() =>
        CodexNativeConfigSync.ResolveEffectiveSkyCuaPipe(
            CodexNativeConfigSync.NativeConfigPath(ResolveUserHome()),
            CodexWindowsPipeEnumerator);

    private bool ShouldReconnectForCodexCuaPipeChange()
    {
        if (!string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase)
            || !IsConnected
            || State.IsBusy
            || Bridge.IsTurnActive
            || Volatile.Read(ref _promptSendInFlight) > 1
            || IsIdleSuspended
            || !CanReopenSession()
            || Volatile.Read(ref _holdsProcessBoundWork))
        {
            return false;
        }

        var currentPipe = ResolveEffectiveCodexCuaPipe();
        if (string.IsNullOrWhiteSpace(currentPipe))
        {
            return false;
        }

        var launchedPipe = _launchedCodexCuaPipe;
        if (!string.IsNullOrWhiteSpace(launchedPipe))
        {
            return !string.Equals(launchedPipe, currentPipe, StringComparison.OrdinalIgnoreCase);
        }

        return Volatile.Read(ref _codexCuaPipeFailureObserved) != 0;
    }

    private void ObserveCodexComputerUseFailure(AcpRuntimeEvent evt)
    {
        if (!string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase)
            || evt is not AcpToolCallEvent { IsReplay: false, Update: { } update }
            || !HasComputerUsePipeError(update))
        {
            return;
        }

        if (Interlocked.Exchange(ref _codexCuaPipeFailureObserved, 1) != 0)
        {
            return;
        }

        CodexNativeConfigSync.TryRefreshManagedCodexHome(
            _transport?.LaunchEnvironment ?? AccountEnvironment,
            ResolveUserHome(),
            CodexWindowsPipeEnumerator);

        var banner = AppLangResources.Get(AppLangResourceKind.AgentGuiCodexCuaPipeChanged);
        RunOnUi(() =>
        {
            if (!_disposed && string.IsNullOrWhiteSpace(State.ErrorBanner))
            {
                State.ErrorBanner = banner;
            }
        });
    }

    private static bool HasComputerUsePipeError(AcpToolCallUpdate update)
    {
        if (CodexNativeConfigSync.IsComputerUsePipeError(update.Stderr)
            || CodexNativeConfigSync.IsComputerUsePipeError(update.Stdout))
        {
            return true;
        }

        foreach (var text in update.TextOutputs)
        {
            if (CodexNativeConfigSync.IsComputerUsePipeError(text))
            {
                return true;
            }
        }

        if (update.RawOutput is { } raw)
        {
            var text = raw.ValueKind == JsonValueKind.String ? raw.GetString() : raw.GetRawText();
            if (CodexNativeConfigSync.IsComputerUsePipeError(text))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Timeouts below a day only apply to sessions nobody is looking at and whose process holds nothing that would be
    /// lost with it. Every other session keeps the long timeout.
    /// </summary>
    private TimeSpan ResolveIdleThreshold(TimeSpan configured) =>
        configured < TimeSpan.FromDays(1) && (State.IsHostVisible || Volatile.Read(ref _holdsProcessBoundWork))
            ? TimeSpan.FromDays(TerminalSettings.DefaultIdleDisconnectDays)
            : configured;

    /// <summary>False when the agent cannot reopen a session: reconnecting would silently start one without its context.</summary>
    private bool CanReopenSession() =>
        _transport?.Initialized?.AgentCapabilities is not { } capabilities
        || capabilities.LoadSession
        || capabilities.SessionCapabilities.SupportsResume;

    /// <summary>
    /// Returns true when the session is connected, idle, and safe to suspend without interrupting active turns,
    /// queued prompts, pending approvals/elicitations, or running background activities (#431).
    /// </summary>
    public bool CanSuspendForIdle()
    {
        if (_disposed || !IsConnected || IsIdleSuspended || KeepAlivePinned || !CanReopenSession())
        {
            return false;
        }

        if (IsBusy || Bridge.IsTurnActive)
        {
            return false;
        }

        if (HasRunningActivityOrQueuedPrompts())
        {
            return false;
        }

        if (Bridge.HasPendingApprovals)
        {
            return false;
        }

        lock (_connectGate)
        {
            if (_connectTask is { IsCompleted: false })
            {
                return false;
            }
        }

        return true;
    }

    private bool HasRunningActivityOrQueuedPrompts()
    {
        try
        {
            if (State.QueuedPrompts.HasQueuedPrompts)
            {
                return true;
            }

            var tray = State.ActivityTray;
            if (!tray.HasAny)
            {
                return false;
            }

            // Exclude CollabSessions (which mirrors other live sessions, not this controller's own work).
            return tray.HasBackgroundWork
                || tray.WorkflowTasks.Any(static t => t.IsInProgress);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or NullReferenceException)
        {
            // Concurrent UI mutation means this session is actively changing; conservatively defer idle suspension.
            return true;
        }
    }

    /// <summary>
    /// Suspends the underlying ACP child process when this session has been idle for at least <paramref name="idleThreshold"/>.
    /// Preserves <see cref="ConfiguredResumeSessionId"/> and all local timeline history without calling <c>session/delete</c> (#431).
    /// </summary>
    public async Task<bool> TrySuspendForIdleAsync(TimeSpan idleThreshold, CancellationToken cancellationToken = default)
    {
        if (_disposed || idleThreshold <= TimeSpan.Zero || !CanSuspendForIdle())
        {
            return false;
        }

        var elapsed = _timeProvider.GetUtcNow() - LastActivityAt;
        if (elapsed < ResolveIdleThreshold(idleThreshold))
        {
            return false;
        }

        var suspended = false;
        await _idleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || !CanSuspendForIdle())
            {
                return false;
            }

            if (_timeProvider.GetUtcNow() - LastActivityAt < ResolveIdleThreshold(idleThreshold))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(SessionId))
            {
                ConfiguredResumeSessionId = SessionId;
            }

            await DisposeTransportAsync().ConfigureAwait(false);
            lock (_connectGate)
            {
                _lastStartResult = null;
            }

            Volatile.Write(ref _isIdleSuspended, true);
            suspended = true;
        }
        finally
        {
            _idleGate.Release();
        }

        if (suspended)
        {
            RemoteMirrorDetached?.Invoke(this, EventArgs.Empty);
            PostOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                State.IsBusy = false;
                State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusIdleSuspended);
                _activityService?.ResetToIdle(ItemId);
            });
        }

        return suspended;
    }

    /// <summary>
    /// Optional async hook invoked before resuming or starting a transport so a conflicting idle headless
    /// conversation for the same item or <c>acpSessionId</c> is closed and awaited first (#470).
    /// </summary>
    public Func<string, string?, CancellationToken, Task<SessionHandoffResult>>? ReleaseConflictingHostSessionAsync { get; set; }

    internal bool HasLiveTransportForSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || _disposed)
        {
            return false;
        }

        bool hasConnecting;
        lock (_connectGate)
        {
            hasConnecting = _connectTask is { IsCompleted: false };
        }

        var transport = _transport;
        if (transport is null && !hasConnecting)
        {
            return false;
        }

        return string.Equals(SessionId, sessionId, StringComparison.Ordinal)
            || string.Equals(ConfiguredResumeSessionId, sessionId, StringComparison.Ordinal);
    }

    internal bool IsBusyForHandoff()
    {
        if (_disposed)
        {
            return false;
        }

        if (IsBusy || Bridge.IsTurnActive)
        {
            return true;
        }

        if (HasRunningActivityOrQueuedPrompts())
        {
            return true;
        }

        if (Bridge.HasPendingApprovals)
        {
            return true;
        }

        lock (_connectGate)
        {
            if (_connectTask is { IsCompleted: false })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Releases the underlying ACP transport when this desktop session is idle so a remote host conversation can
    /// resume the same session id without writer-lock conflicts. Preserves timeline history and
    /// <see cref="ConfiguredResumeSessionId"/>. Returns <see cref="SessionHandoffResult.Busy"/> without interrupting
    /// active turns, queued prompts, pending approvals, or in-flight connects (#470).
    /// </summary>
    public async Task<SessionHandoffResult> TryReleaseTransportForHandoffAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return SessionHandoffResult.NotHeld;
        }

        if (IsBusyForHandoff())
        {
            return SessionHandoffResult.Busy;
        }

        if (_transport is null)
        {
            return SessionHandoffResult.NotHeld;
        }

        await _idleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return SessionHandoffResult.NotHeld;
            }

            if (IsBusyForHandoff())
            {
                return SessionHandoffResult.Busy;
            }

            if (_transport is null)
            {
                return SessionHandoffResult.NotHeld;
            }

            if (!string.IsNullOrWhiteSpace(SessionId))
            {
                ConfiguredResumeSessionId = SessionId;
            }

            await DisposeTransportAsync().ConfigureAwait(false);
            lock (_connectGate)
            {
                _lastStartResult = null;
            }

            Volatile.Write(ref _isIdleSuspended, true);
        }
        finally
        {
            _idleGate.Release();
        }

        RemoteMirrorDetached?.Invoke(this, EventArgs.Empty);
        PostOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            State.IsBusy = false;
            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusRemoteHandoff);
            _activityService?.ReportStatus(ItemId, ItemActivity.Idle);
        });

        return SessionHandoffResult.Released;
    }

    /// <summary>
    /// Wakes a hibernated ACP session by reconnecting with its preserved <see cref="ConfiguredResumeSessionId"/>
    /// while keeping the existing timeline intact without duplicate messages (#431).
    /// </summary>
    public async Task<AcpSessionStartResult?> ResumeFromIdleAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return null;
        }

        RecordActivity();
        await _idleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return null;
            }

            if (!IsIdleSuspended && IsConnected)
            {
                lock (_connectGate)
                {
                    return _lastStartResult;
                }
            }

            if (ReleaseConflictingHostSessionAsync is { } releaseConflict)
            {
                var handoff = await releaseConflict(ItemId, ConfiguredResumeSessionId ?? SessionId, cancellationToken)
                    .ConfigureAwait(false);
                if (handoff == SessionHandoffResult.Busy)
                {
                    PostOnUi(() =>
                    {
                        if (!_disposed)
                        {
                            State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.AgentGuiErrorRemoteActive);
                            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusRemoteHandoff);
                        }
                    });
                    return null;
                }
            }

            Volatile.Write(ref _isIdleSuspended, false);
        }
        finally
        {
            _idleGate.Release();
        }

        PostOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusResuming);
        });

        return await EnsureStartedAsync(
            ConfiguredResumeSessionId,
            cancellationToken,
            preserveExistingTimeline: HasExistingTimelineMessages()).ConfigureAwait(false);
    }

    private bool HasExistingTimelineMessages()
    {
        try
        {
            return State.Messages.Count > 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            return true;
        }
    }

    /// <summary>Custom agents discovered from the configured agent file locations.</summary>
    public IReadOnlyList<DiscoveredCustomization> DiscoveredCustomAgents =>
        _discoveredCustomAgents.Values.ToList();

    /// <summary>Persisted ACP session id to resume on initial connect or reconnect.</summary>
    public string? ConfiguredResumeSessionId { get; set; }

    /// <summary>Unified backend reference configured for the next connection attempt (e.g. <c>provider:&lt;id&gt;</c> or <c>account:default</c>).</summary>
    public string? ConfiguredBackendRef { get; set; }

    /// <summary>Unified backend reference actually materialized for the currently connected transport.</summary>
    public string? LaunchedBackendRef { get; private set; }

    /// <summary>Optional account-isolation environment variables forwarded to <see cref="AcpLaunchResolver"/>.</summary>
    public IReadOnlyDictionary<string, string>? AccountEnvironment { get; set; }

    /// <summary>Optional host environment variables to unset for account isolation.</summary>
    public IReadOnlyList<string>? UnsetEnvironment { get; set; }

    /// <summary>Optional host environment variables to force-unset even if inherited or configured (e.g. default subscription account opt-out).</summary>
    public IReadOnlyList<string>? ForceUnsetEnvironment { get; set; }

    /// <summary>Optional managed provider model id prefix (e.g. <c>octopus/</c> for OpenCode/Pi/MiniMax).</summary>
    public string? ModelPrefix { get; set; }

    /// <summary>Optional managed provider extra CLI arguments forwarded to <see cref="AcpLaunchResolver"/>.</summary>
    public IReadOnlyList<string>? BackendExtraArgs { get; set; }

    /// <summary>Optional explicit initial model id from launch options or agent profile to enforce after <c>session/new</c>.</summary>
    public string? ConfiguredInitialModelId { get; set; }
    internal bool SkipInitialModelFallback { get; set; }
    private Func<CancellationToken, Task>? _refreshBotDefaultsAsync;

    internal void FollowBotDefaults(ProjectItem item, Func<BotDefinition?> getBot)
    {
        // The dock owns a copy of the launch. Compare defaults at turn boundaries, never during a running turn.
        var previousModel = item.Launch?.Model;
        var previousBackend = item.Launch?.BackendRef;
        _refreshBotDefaultsAsync = async ct =>
        {
            var bot = getBot();
            if (bot is null || !string.Equals(bot.AgentId, AgentId, StringComparison.OrdinalIgnoreCase)
                || bot.Chats.Find(c => c.Id == item.Id) is not { } chat)
            {
                return;
            }

            var model = bot.Model;
            var backend = bot.BackendRef;
            var changeModel = string.IsNullOrWhiteSpace(chat.Model) && previousModel != model;
            var changeBackend = chat.BackendRef is null && string.IsNullOrWhiteSpace(chat.AccountId) && previousBackend != backend;
            if (!changeModel && !changeBackend) return;

            var launch = item.Launch ??= new AgentLaunchOptions();
            if (changeModel) launch.Model = model;
            if (changeBackend) launch.BackendRef = backend;
            if (!changeBackend && !string.IsNullOrWhiteSpace(model))
            {
                await SelectModelAsync(model, ct).ConfigureAwait(false);
            }
            else
            {
                // Backend environment and clearing an inherited model require a fresh process.
                if (!CanReopenSession())
                {
                    throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.TakeoverReconnect));
                }

                if (changeBackend)
                {
                    FollowsTakeover = false;
                    ConfiguredBackendRef = backend;
                }

                var nextModel = !string.IsNullOrWhiteSpace(chat.Model) ? chat.Model : model;
                ConfiguredInitialModelId = nextModel ?? _settings?.Current.Agents.ProfileOf(AgentId).Model;
                if (string.IsNullOrWhiteSpace(ConfiguredInitialModelId))
                {
                    lock (_modelSyncGate) _pendingModelId = null;
                    SyncSelectedModelOnUi(string.Empty);
                }

                await StartWithTimelinePreservationAsync(SessionId ?? ConfiguredResumeSessionId, ct).ConfigureAwait(false);
            }

            previousModel = model;
            previousBackend = backend;
        };
    }

    /// <summary>Optional explicit initial effort id from launch options or agent profile to enforce after <c>session/new</c>.</summary>
    public string? ConfiguredInitialEffortId { get; set; }

    /// <summary>Optional explicit initial fast mode preference to enforce after <c>session/new</c>.</summary>
    public bool? ConfiguredInitialFastMode { get; set; }

    /// <summary>Optional explicit initial permission mode from launch options to enforce after <c>session/new</c>.</summary>
    public string? ConfiguredInitialPermissionId { get; set; }

    /// <summary>
    /// Optional async hook invoked inside <see cref="StartCoreAsync"/> right before constructing the transport launch
    /// request so provider materialization and secret resolution always complete before any connect path spawns a process.
    /// </summary>
    public Func<CancellationToken, Task>? PrepareBackendBeforeConnectAsync { get; set; }

    /// <summary>Optional application data directory used when searching alternate managed account folders for local transcripts.</summary>
    public string? AppDataDirectory { get; set; }

    /// <summary>Optional user home directory override for local transcript discovery (isolated in tests).</summary>
    public string? UserHomeDirectory { get; set; }

    /// <summary>True when the session spans multiple agents (e.g. restored from a multi-agent <c>timeline.json</c> or switched in place).</summary>
    public bool HasMultiAgentHistory { get; set; }

    /// <summary>True when turns should be persisted back to <c>&lt;DataDirectory&gt;/sessions/&lt;itemId&gt;/timeline.json</c>.</summary>
    public bool PersistMultiAgentTimeline { get; set; }

    /// <summary>Optional per-session MCP server allowlist (normalized names) overriding global defaults.</summary>
    public IReadOnlyList<string>? SessionMcpServerNames { get; set; }

    /// <summary>Optional custom MCP server resolver invoked when starting an ACP session.</summary>
    public Func<string, string, IReadOnlyList<AcpMcpServerConfig>>? McpServerResolver { get; set; }

    /// <summary>
    /// Optional provider of all candidate user/team/legacy MCP servers eligible for this session before per-session
    /// allowlist filtering (#529).
    /// </summary>
    public Func<IReadOnlyList<AcpMcpServerConfig>>? CandidateMcpServersProvider
    {
        get => Bridge.CandidateMcpServersProvider;
        set => Bridge.CandidateMcpServersProvider = value;
    }

    /// <summary>Optional provider of extra session-scoped MCP servers (e.g. bot schedule/team/collab servers).</summary>
    public Func<IReadOnlyList<AcpMcpServerConfig>>? ExtraMcpServersProvider { get; set; }

    internal Func<CancellationToken, Task<IReadOnlyList<AcpMcpServerConfig>>>? BotConnectorsProvider { get; set; }

    /// <summary>Optional <see cref="BotScheduleMcpServer"/> injected automatically for open Bot chats.</summary>
    public BotScheduleMcpServer? BotScheduleMcp { get; set; }

    /// <summary>Optional built-in <see cref="CollabMcpServer"/> backing first-party <c>octopus-collab</c> auto-approval.</summary>
    public CollabMcpServer? CollabMcp { get; set; }

    /// <summary>Optional deferred resolver for the built-in <see cref="CollabMcpServer"/> when it may start after controller creation.</summary>
    public Func<CollabMcpServer?>? CollabMcpProvider { get; set; }

    /// <summary>
    /// Staged handoff context (<c>&lt;session_handoff&gt;</c>) injected automatically on the next prompt
    /// after switching agents or forking.
    /// </summary>
    public string? PendingHandoffContext
    {
        get => Volatile.Read(ref _pendingHandoffContext);
        set => Volatile.Write(ref _pendingHandoffContext, string.IsNullOrWhiteSpace(value) ? null : value);
    }

    /// <summary>
    /// Initial launch prompt supplied by the agent launcher (see <see cref="AgentLaunchOptions.Prompt"/>)
    /// that is dispatched automatically as soon as the ACP session finishes starting.
    /// </summary>
    public string? PendingInitialPrompt
    {
        get => Volatile.Read(ref _pendingInitialPrompt);
        set => Volatile.Write(ref _pendingInitialPrompt, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    /// <summary>True while an initial launch prompt is waiting to start or currently being dispatched.</summary>
    public bool IsInitialPromptPendingOrDispatching =>
        Volatile.Read(ref _pendingInitialPrompt) is not null
        || Volatile.Read(ref _initialPromptDispatchInFlight) != 0;

    /// <summary>True while a user-requested model change has not yet been confirmed on the live transport.</summary>
    public bool HasPendingModelSwitch
    {
        get
        {
            lock (_modelSyncGate)
            {
                return !string.IsNullOrWhiteSpace(_pendingModelId)
                    || (_inFlightModelSwitchTask is { IsCompleted: false });
            }
        }
    }

    /// <summary>True while an in-place agent or backend switch is currently running on this tab.</summary>
    public bool IsAgentSwitchInFlight
    {
        get
        {
            lock (_modelSyncGate)
            {
                return _inFlightAgentSwitchTask is { IsCompleted: false };
            }
        }
    }

    /// <summary>
    /// Tracks an in-place agent/backend switch orchestrated by the workbench runtime so concurrent send and
    /// steer-while-running callers wait for the switch to finish instead of racing against the outgoing transport.
    /// </summary>
    public async Task TrackAgentSwitchAsync(Func<Task> switchAction)
    {
        ArgumentNullException.ThrowIfNull(switchAction);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? previous;
        lock (_modelSyncGate)
        {
            previous = _inFlightAgentSwitchTask;
            _inFlightAgentSwitchTask = tcs.Task;
        }

        try
        {
            if (previous is { IsCompleted: false })
            {
                try
                {
                    await previous.ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            await switchAction().ConfigureAwait(false);
        }
        finally
        {
            tcs.TrySetResult();
            lock (_modelSyncGate)
            {
                if (ReferenceEquals(_inFlightAgentSwitchTask, tcs.Task))
                {
                    _inFlightAgentSwitchTask = null;
                }
            }

            if (!_disposed && IsConnected && !IsBusy)
            {
                ScheduleQueueDrainIfReady();
            }
        }
    }

    /// <summary>Waits for any in-flight agent/backend switch to finish before interacting with the live transport.</summary>
    public async Task WaitForInFlightAgentSwitchAsync(CancellationToken cancellationToken = default)
    {
        Task? pending;
        lock (_modelSyncGate)
        {
            pending = _inFlightAgentSwitchTask;
        }

        if (pending is { IsCompleted: false })
        {
            try
            {
                await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>Raised whenever an ACP session successfully connects or reconnects.</summary>
    public event EventHandler<AcpSessionStartResult>? SessionStarted;

    /// <summary>Raised when the live ACP session reports an updated conversation title.</summary>
    public event EventHandler<string>? SessionTitleUpdated;

    /// <summary>Raised when the user selects a permission mode in the composer so the host can persist it across restarts (#443).</summary>
    public event EventHandler<string>? PermissionChanged;

    /// <summary>Raised when the user selects a model in the composer so the host can persist it on the session item (#543).</summary>
    public event EventHandler<string>? ModelChanged;

    /// <summary>
    /// Ensures the underlying ACP transport is connected, coalescing concurrent startup and send callers onto a
    /// single in-flight connect task so a tab never tears down and double-starts while initial connect is running.
    /// </summary>
    public Task<AcpSessionStartResult> EnsureStartedAsync(
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default) =>
        EnsureStartedAsync(resumeSessionId, cancellationToken, preserveExistingTimeline: IsIdleSuspended && State.Messages.Count > 0);

    private async Task<AcpSessionStartResult> EnsureStartedAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Volatile.Write(ref _isIdleSuspended, false);
        RecordActivity();

        Task<AcpSessionStartResult> task;
        TaskCompletionSource<AcpSessionStartResult>? start = null;
        string? effectiveResume = null;
        lock (_connectGate)
        {
            if (_transport is { IsConnected: true } && _lastStartResult is { } cached)
            {
                return cached;
            }

            if (_connectTask is { IsCompleted: false } inFlight)
            {
                task = inFlight;
            }
            else
            {
                effectiveResume = !string.IsNullOrWhiteSpace(resumeSessionId)
                    ? resumeSessionId
                    : ConfiguredResumeSessionId;
                start = ReserveConnectLocked();
                task = start.Task;
            }
        }

        if (start is not null)
        {
            _ = CompleteStartAsync(start, effectiveResume, _lifetimeCts.Token, preserveExistingTimeline);
        }

        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts (or reconnects) the underlying <see cref="IAwAgentTransport"/> session, wires interactive approval
    /// callbacks, populates composer options, discovers custom agents, and registers with <see cref="AwCollabBridge"/>.
    /// </summary>
    public async Task<AcpSessionStartResult> StartAsync(
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        TaskCompletionSource<AcpSessionStartResult> start;
        lock (_connectGate)
        {
            start = ReserveConnectLocked();
        }

        _ = CompleteStartAsync(start, resumeSessionId, cancellationToken, preserveExistingTimeline: false);
        return await start.Task.ConfigureAwait(false);
    }

    private TaskCompletionSource<AcpSessionStartResult> ReserveConnectLocked()
    {
        var start = new TaskCompletionSource<AcpSessionStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectTask = start.Task;
        return start;
    }

    // Startup runs synchronously up to its first real await and blocks on the UI thread (RunOnUi), so it must never
    // run under _connectGate: a UI caller waiting for the gate would deadlock with a background caller holding it.
    private async Task CompleteStartAsync(
        TaskCompletionSource<AcpSessionStartResult> start,
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline)
    {
        try
        {
            var started = await StartAndTrackAsync(resumeSessionId, cancellationToken, preserveExistingTimeline).ConfigureAwait(false);
            start.TrySetResult(started);
            if (!_disposed && IsConnected && !IsBusy)
            {
                ScheduleQueueDrainIfReady();
            }
        }
        catch (OperationCanceledException e)
        {
            start.TrySetCanceled(e.CancellationToken);
        }
        catch (Exception e)
        {
            start.TrySetException(e);
        }
    }

    /// <summary>Reconnects the current ACP session (preserving the session id) to refresh live models and config options.</summary>
    public Task<AcpSessionStartResult> RefreshModelsAsync(CancellationToken cancellationToken = default) =>
        StartAsync(resumeSessionId: SessionId ?? ConfiguredResumeSessionId, cancellationToken: cancellationToken);

    /// <summary>
    /// Enables or disables a single MCP server for this session only without mutating global MCP configuration (#529).
    /// Returns the updated session MCP allowlist to persist on the session item / Bot chat.
    /// </summary>
    public IReadOnlyList<string> SetSessionMcpServerEnabled(
        string serverName,
        bool enabled,
        IReadOnlyList<AcpMcpServerConfig>? candidateServers = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);

        var normalizedTarget = serverName.Trim();
        var candidates = candidateServers ?? CandidateMcpServersProvider?.Invoke() ?? [];
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var disabledReason = isZh ? "已在当前会话禁用" : "Disabled in this session";
        var reconnectReason = isZh ? "重连后生效" : "Applies on reconnect";
        var connected = IsConnected;

        var nextAllowed = new List<string>();
        RunOnUi(() =>
        {
            var existingByName = new Dictionary<string, AwSessionMcpItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in State.SessionMcpServers)
            {
                if (!string.IsNullOrWhiteSpace(item.Name))
                {
                    existingByName[item.Name] = item;
                }
            }

            var updatedItems = new List<AwSessionMcpItem>(Math.Max(State.SessionMcpServers.Count, candidates.Count));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Preserve existing order while applying the toggle.
            foreach (var item in State.SessionMcpServers)
            {
                if (string.IsNullOrWhiteSpace(item.Name) || !seen.Add(item.Name))
                {
                    continue;
                }

                if (!item.IsToggleable || AwAgentTurnBridge.IsBuiltInSessionMcp(item.Name))
                {
                    updatedItems.Add(item);
                    continue;
                }

                var isTarget = string.Equals(item.Name, normalizedTarget, StringComparison.OrdinalIgnoreCase);
                var nextEnabled = isTarget ? enabled : item.IsEnabled;
                if (nextEnabled)
                {
                    nextAllowed.Add(item.Name);
                }

                updatedItems.Add(isTarget
                    ? item with
                    {
                        IsEnabled = nextEnabled,
                        State = nextEnabled ? (connected ? "skipped" : "loaded") : "disabled",
                        Reason = nextEnabled ? (connected ? reconnectReason : null) : disabledReason,
                    }
                    : item);
            }

            // Include any candidate server not yet present in State.SessionMcpServers.
            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate.Name)
                    || AwAgentTurnBridge.IsBuiltInSessionMcp(candidate.Name)
                    || !seen.Add(candidate.Name))
                {
                    continue;
                }

                var isTarget = string.Equals(candidate.Name, normalizedTarget, StringComparison.OrdinalIgnoreCase);
                var nextEnabled = isTarget
                    ? enabled
                    : (SessionMcpServerNames is null
                        || SessionMcpServerNames.Contains(candidate.Name, StringComparer.OrdinalIgnoreCase));
                if (nextEnabled)
                {
                    nextAllowed.Add(candidate.Name);
                }

                updatedItems.Add(new AwSessionMcpItem(
                    Name: candidate.Name,
                    Transport: string.IsNullOrWhiteSpace(candidate.Transport) ? "stdio" : candidate.Transport,
                    State: nextEnabled ? (connected ? "skipped" : "loaded") : "disabled",
                    Reason: nextEnabled ? (connected ? reconnectReason : null) : disabledReason,
                    IsEnabled: nextEnabled,
                    IsToggleable: true,
                    IsBuiltIn: false));
            }

            SessionMcpServerNames = nextAllowed;

            State.SessionMcpServers.Clear();
            foreach (var item in updatedItems)
            {
                State.SessionMcpServers.Add(item);
            }

            State.McpServerCount = updatedItems.Count(static m => m.IsEnabled && !m.IsFailed);
            State.HasMcpIssues = updatedItems.Any(static m => m.IsFailed);
            State.HasPendingSessionMcpChanges = connected;
        });

        return nextAllowed;
    }

    /// <summary>Reconnects the active ACP session so updated per-session MCP toggles take effect (#529).</summary>
    public async Task ApplySessionMcpChangesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RunOnUi(() => State.HasPendingSessionMcpChanges = false);
        if (IsConnected)
        {
            _ = await RefreshModelsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lists past sessions for this agent and working directory, combining live ACP <c>session/list</c> entries
    /// (when connected) with locally discovered transcripts from <see cref="IAgentSessionService"/> / local sources.
    /// </summary>
    public Task<IReadOnlyList<AcpSessionInfo>> ListHistorySessionsAsync(
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default) =>
        ListHistorySessionsAsync(sessionService, previousWorkspaceFolders: null, cancellationToken);

    public async Task<IReadOnlyList<AcpSessionInfo>> ListHistorySessionsAsync(
        IAgentSessionService? sessionService,
        IReadOnlyCollection<string>? previousWorkspaceFolders,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var byId = new Dictionary<string, AcpSessionInfo>(StringComparer.Ordinal);
        List<string> folders = [State.WorkingDirectory];
        if (previousWorkspaceFolders is { Count: > 0 })
        {
            foreach (var prev in previousWorkspaceFolders)
            {
                if (!string.IsNullOrWhiteSpace(prev) && !folders.Contains(prev, StringComparer.Ordinal))
                {
                    folders.Add(prev);
                }
            }
        }

        if (_transport is { IsConnected: true } transport)
        {
            foreach (var folder in folders)
            {
                try
                {
                    var listed = await transport.ListSessionsAsync(folder, cancellationToken: cancellationToken).ConfigureAwait(false);
                    foreach (var info in listed.Sessions)
                    {
                        if (!string.IsNullOrWhiteSpace(info.SessionId))
                        {
                            byId[info.SessionId] = info;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
        }

        var localSessions = await ListLocalSessionsAsync(sessionService, cancellationToken).ConfigureAwait(false);
        foreach (var local in localSessions)
        {
            if (string.IsNullOrWhiteSpace(local.SessionId) || byId.ContainsKey(local.SessionId))
            {
                continue;
            }

            byId[local.SessionId] = ToSessionInfo(local);
        }

        if (folders.Count > 1)
        {
            List<string> previousOnly = [.. folders.Skip(1)];
            foreach (var local in await ListLocalIndexAsync(previousOnly, sessionService, cancellationToken).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(local.SessionId) || byId.ContainsKey(local.SessionId))
                {
                    continue;
                }

                byId[local.SessionId] = ToSessionInfo(local);
            }
        }

        return byId.Values
            .OrderByDescending(static s => s.UpdatedAt ?? s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// Loads a past session by <paramref name="sessionId"/>, resetting the current timeline and resuming via ACP
    /// <c>session/load</c> with automatic fallback to local transcript hydration.
    /// </summary>
    public async Task<bool> LoadHistorySessionAsync(
        string sessionId,
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (IsBusy)
        {
            await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
        }

        Interlocked.Exchange(ref _pendingInitialPrompt, null);
        BeginHistoryLoading();
        try
        {
            EnsureLocalMarkdownImageRoots();
            Bridge.ResetTimeline();
            PendingHandoffContext = null;
            _taskMemory = null;
            _memoryReminder = null;
            ConfiguredResumeSessionId = sessionId;

            try
            {
                await StartAsync(resumeSessionId: sessionId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Even when the live CLI cannot connect, try hydrating the local transcript from disk so history is visible.
            }

            if (State.Messages.Count == 0)
            {
                await TryHydrateLocalTranscriptFallbackAsync(
                    sessionId,
                    _transport?.LaunchEnvironment,
                    replaceExisting: false,
                    sessionService: sessionService,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return State.Messages.Count > 0 || IsConnected;
        }
        finally
        {
            EndHistoryLoading();
        }
    }

    /// <summary>
    /// Hydrates a persisted <c>timeline.json</c> snapshot immediately into <see cref="State"/> without waiting
    /// for ACP transport startup. Multi-agent timelines lock replay replacement so single-agent <c>session/load</c>
    /// replays never wipe prior agents' turns.
    /// </summary>
    public int HydrateSavedTimeline(AwSavedTimelineDocument document, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_disposed)
        {
            return 0;
        }

        EnsureLocalMarkdownImageRoots();
        var added = Bridge.HydrateSavedTimeline(document, replaceExisting);
        if (added > 0)
        {
            _taskMemory = document.TaskMemory;
            if (replaceExisting) PendingHandoffContext = null;
            _memoryReminder = new object();
            PersistMultiAgentTimeline = true;
            if (AwMultiAgentTimelineLoader.IsMultiAgentDocument(document))
            {
                HasMultiAgentHistory = true;
            }

            if (document.Entries.Count > 0
                && string.IsNullOrWhiteSpace(PendingHandoffContext)
                && document.Entries[^1] is { } lastEntry
                && string.Equals(lastEntry.Kind, "agent_switch", StringComparison.OrdinalIgnoreCase))
            {
                var handoff = BuildHandoffContext(
                    maxMessages: null,
                    fromAgentName: lastEntry.FromAgentName,
                    toAgentName: lastEntry.ToAgentName ?? State.AgentName,
                    isFork: false);
                if (!string.IsNullOrWhiteSpace(handoff))
                {
                    PendingHandoffContext = handoff;
                }
            }
        }

        return added;
    }

    /// <summary>Persists the current conversation timeline to <c>&lt;DataDirectory&gt;/sessions/&lt;itemId&gt;/timeline.json</c>.</summary>
    public async Task PersistSavedTimelineAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(AppDataDirectory)
            || (!HasMultiAgentHistory && !PersistMultiAgentTimeline))
        {
            return;
        }

        AwSavedTimelineDocument? doc = null;
        RunOnUi(() =>
        {
            if (State.Messages.Count > 0)
            {
                doc = AwMultiAgentTimelineLoader.Capture(ItemId, State.Messages);
                doc.TaskMemory = _taskMemory;
                doc.MemorySessionId = SessionId;
            }
        });

        if (doc is { Entries.Count: > 0 })
        {
            await AwMultiAgentTimelineLoader.SaveAsync(AppDataDirectory, doc, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fallback that reads locally persisted transcript turns from disk when an ACP adapter loaded or resumed an
    /// existing session without replaying prior turns (or when opening a restored tab offline).
    /// </summary>
    public async Task<int> TryHydrateLocalTranscriptFallbackAsync(
        string sessionId,
        IReadOnlyDictionary<string, string>? environment = null,
        bool replaceExisting = false,
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sessionId))
        {
            return 0;
        }

        if (!replaceExisting && State.Messages.Count > 0)
        {
            return 0;
        }

        BeginHistoryLoading();
        try
        {
            IReadOnlyList<SessionTurn>? turns = null;
            try
            {
                turns = await ReadLocalTranscriptTurnsAsync(sessionId, environment, sessionService, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                return 0;
            }

            if (turns is null || turns.Count == 0 || _disposed)
            {
                return 0;
            }

            EnsureLocalMarkdownImageRoots();
            return Bridge.HydrateSessionTurns(turns, replaceExisting);
        }
        finally
        {
            EndHistoryLoading();
        }
    }

    private void EnsureLocalMarkdownImageRoots()
    {
        if (!State.LocalPathActionsEnabled)
        {
            return;
        }

        AwMarkdownImages.AllowDirectory(State.ProjectDirectory);
        AwMarkdownImages.AllowDirectory(State.WorkingDirectory);
    }

    private async Task<AcpSessionStartResult> StartAndTrackAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline = false)
    {
        var currentTask = StartCoreAsync(resumeSessionId, cancellationToken, preserveExistingTimeline);
        try
        {
            return await currentTask.ConfigureAwait(false);
        }
        finally
        {
            lock (_connectGate)
            {
                if (_connectTask is { IsCompleted: true })
                {
                    _connectTask = null;
                }
            }
        }
    }

    private async Task<AcpSessionStartResult> StartCoreAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_transport is null && ReleaseConflictingHostSessionAsync is { } releaseConflict)
        {
            var effectiveConflictSessionId = !string.IsNullOrWhiteSpace(resumeSessionId)
                ? resumeSessionId
                : ConfiguredResumeSessionId;
            var handoff = await releaseConflict(ItemId, effectiveConflictSessionId, cancellationToken)
                .ConfigureAwait(false);
            if (handoff == SessionHandoffResult.Busy)
            {
                var message = AppLangResources.Get(AppLangResourceKind.AgentGuiErrorRemoteActive);
                Volatile.Write(ref _isIdleSuspended, true);
                RunOnUi(() =>
                {
                    State.IsConnecting = false;
                    State.ErrorBanner = message;
                    State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusRemoteHandoff);
                });
                throw new InvalidOperationException(message);
            }
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        LaunchedBackendRef = null;
        lock (_connectGate)
        {
            _lastStartResult = null;
        }

        var definition = _catalog?.Find(State.AgentId);
        Bridge.SetAgentDefinition(definition);
        UpdateAgentMetadataOnUi(State.AgentId);
        RunOnUi(() =>
        {
            State.ErrorBanner = null;
            State.IsAuthRequired = false;
            State.IsConnecting = true;
            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting);
        });

        IReadOnlyList<AcpMcpServerConfig>? connectors = null;
        if (PrepareBackendBeforeConnectAsync is not null || BotConnectorsProvider is not null)
        {
            try
            {
                if (PrepareBackendBeforeConnectAsync is { } prepareBackend)
                {
                    await prepareBackend(cancellationToken).ConfigureAwait(false);
                }

                // Resolve credentials only for the live session, never in the UI's candidate list.
                if (BotConnectorsProvider is { } resolveConnectors)
                {
                    connectors = await resolveConnectors(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RunOnUi(() =>
                {
                    State.IsConnecting = false;
                    if (!State.IsBusy)
                    {
                        _activityService?.ResetToIdle(ItemId);
                    }
                });
                throw;
            }
            catch (Exception ex)
            {
                var message = FormatControllerError(ex.Message);
                RunOnUi(() =>
                {
                    State.IsConnecting = false;
                    State.AppendDiagnosticLine(message);
                    var summary = FormatErrorBannerSummary(message);
                    State.ErrorBanner = summary;
                    State.StatusText = AwAgentTurnBridge.FormatErrorStatusText(summary);
                    _activityService?.ReportStatus(ItemId, ItemActivity.Error);
                });
                throw;
            }
        }

        var transport = _transportFactory.Create(State.AgentId);
        var generation = Bridge.BeginSession(transport.ProtocolVersion, markReady: false);
        var hasReplaceablePreHydration = !preserveExistingTimeline
            && State.Messages.Count > 0
            && (Bridge.HydrationSource == AwTimelineHydrationSource.LocalTranscript
                || (Bridge.HydrationSource == AwTimelineHydrationSource.SavedMultiAgentTimeline && !HasMultiAgentHistory));
        var acceptReplay = !preserveExistingTimeline && (State.Messages.Count == 0 || hasReplaceablePreHydration);
        Bridge.BeginHistoryReplay(generation, acceptReplay, replaceExistingOnNonEmptyReplay: hasReplaceablePreHydration);

        Volatile.Write(ref _holdsProcessBoundWork, false);
        Volatile.Write(ref _codexCuaPipeFailureObserved, 0);
        void OnTransportEvent(AcpRuntimeEvent evt)
        {
            TrackProcessBoundWork(evt);
            ObserveCodexComputerUseFailure(evt);
            Bridge.EnqueueEvent(evt, generation);
        }

        // Only now: releasing a headless conversation of the same item above removed the item's telemetry.
        Bridge.Telemetry?.Register();
        transport.EventReceived += OnTransportEvent;
        _transport = transport;
        _transportEventHandler = OnTransportEvent;

        var agentSettings = _settings?.Current.Agents;
        var enablePromptSuggestions = agentSettings?.IsPromptSuggestionsEnabled(State.AgentId) ?? true;
        _sessionStartedWithPromptSuggestions = enablePromptSuggestions;
        SyncPromptSuggestionSettingsToComposer(isConnectedOverride: false);

        var (resolvedMcpServers, hasActiveBuiltInCollab, hasActiveBuiltInBot) = ResolveSessionMcpServersWithProvenance(connectors);
        SyncBuiltInAutoApprovePredicate(hasActiveBuiltInCollab, hasActiveBuiltInBot);
        var callbacks = new AcpSessionCallbacks
        {
            PreferredProtocolVersion = AcpProtocolConstants.DefaultPreferredProtocolVersion,
            EnableFormElicitation = agentSettings?.AcpEnableFormElicitation ?? true,
            EnableUrlElicitation = agentSettings?.AcpEnableUrlElicitation ?? true,
            EnablePromptSuggestions = enablePromptSuggestions,
            EnableClientFileSystem = agentSettings?.AcpEnableClientFileSystem ?? false,
            EnableClientTerminal = agentSettings?.AcpEnableClientTerminal ?? false,
            McpServers = resolvedMcpServers,
            AllowedFileSystemRoots = string.IsNullOrWhiteSpace(State.WorkingDirectory) ? null : [State.WorkingDirectory],
            GetActivePermissionMode = () => NormalizePermissionMode(State.Composer.SelectedPermissionId),
            AutoApproveToolCall = CreateTransportAutoApprovePredicate(),
            OnPermissionRequest = Bridge.HandlePermissionRequestAsync,
            OnQuestionRequest = Bridge.HandleQuestionRequestAsync,
            OnFormElicitationRequest = Bridge.HandleFormElicitationRequestAsync,
            OnUrlElicitationRequest = Bridge.HandleUrlElicitationRequestAsync,
        };

        string? pendingModelId;
        lock (_modelSyncGate)
        {
            pendingModelId = string.IsNullOrWhiteSpace(_pendingModelId) ? null : _pendingModelId.Trim();
        }

        bool hasStartedOnce;
        lock (_connectGate)
        {
            hasStartedOnce = _hasStartedOnce;
        }

        var hasActiveEngineCatalogModels = State.Composer.EnginePicker.Models.Any(
            m => string.Equals(m.EngineId, State.AgentId, StringComparison.OrdinalIgnoreCase));
        var explicitInitialModelId = string.IsNullOrWhiteSpace(ConfiguredInitialModelId) ? null : ConfiguredInitialModelId.Trim();
        var userRequestedModelId = explicitInitialModelId ?? pendingModelId;
        var selectedModelId = string.IsNullOrWhiteSpace(State.Composer.SelectedModelId) ? null : State.Composer.SelectedModelId.Trim();
        var configuredProfileModel = string.IsNullOrWhiteSpace(agentSettings?.ProfileOf(State.AgentId).Model)
            ? null
            : agentSettings!.ProfileOf(State.AgentId).Model!.Trim();
        var configuredDefaultModel = string.IsNullOrWhiteSpace(agentSettings?.DefaultModel)
            ? null
            : agentSettings!.DefaultModel!.Trim();
        var selectedIsConfiguredDefault = selectedModelId is not null
            && ((configuredProfileModel is not null && string.Equals(selectedModelId, configuredProfileModel, StringComparison.OrdinalIgnoreCase))
                || (configuredDefaultModel is not null && string.Equals(selectedModelId, configuredDefaultModel, StringComparison.OrdinalIgnoreCase)));
        var managedProviderCatalogActive = hasActiveEngineCatalogModels
            && AwAgentTurnBridge.IsManagedProviderBackendRef(ConfiguredBackendRef ?? State.Composer.RunningBackendRef);
        // A catalog fallback shown before connecting is only a display placeholder for a native CLI: leaving
        // InitialModelId null lets the agent start with its own configured default model (#543).
        var rawInitialModelId = userRequestedModelId
            ?? (hasStartedOnce || (!SkipInitialModelFallback && (selectedIsConfiguredDefault || managedProviderCatalogActive))
                ? selectedModelId
                : null);
        if (AccountEnvironment is ManagedClientEnvironment { DefaultModel: { Length: > 0 } routedModel }
            && (AgentBackendRefs.IsPool(ConfiguredBackendRef) || AgentBackendRefs.TryParseTunnel(ConfiguredBackendRef, out _)))
        {
            rawInitialModelId = routedModel;
        }
        var effectiveInitialModelId = ApplyModelPrefixIfNeeded(rawInitialModelId, ModelPrefix);
        var preserveCustomModel = userRequestedModelId is not null
            || selectedIsConfiguredDefault
            || hasStartedOnce
            || _reconnectingForCustomModel
            || managedProviderCatalogActive;
        var explicitInitialEffortId = string.IsNullOrWhiteSpace(ConfiguredInitialEffortId) ? null : ConfiguredInitialEffortId.Trim();
        var initialEffortId = explicitInitialEffortId ?? ResolveSelectedEffortWireValue();
        var explicitInitialFastMode = ConfiguredInitialFastMode;
        var explicitInitialPermissionId = string.IsNullOrWhiteSpace(ConfiguredInitialPermissionId) ? null : ConfiguredInitialPermissionId.Trim();
        var launchBackendRef = ConfiguredBackendRef;

        string? preStartCodexHome = null;
        string? preStartCodexCuaPipe = null;
        if (string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            CodexNativeConfigSync.TryRefreshManagedCodexHome(
                AccountEnvironment,
                ResolveUserHome(),
                CodexWindowsPipeEnumerator);
            // Capture the pipe before spawning codex-acp so a background config sync while the process is booting
            // cannot mask the stale pipe value that the child node_repl process actually inherited.
            preStartCodexHome = ResolveEnvValue(AccountEnvironment, "CODEX_HOME") ?? Path.Combine(ResolveUserHome(), ".codex");
            preStartCodexCuaPipe = CaptureLaunchedCodexCuaPipe(AccountEnvironment, resolvedMcpServers);
        }

        var request = new AwAgentTransportStartRequest(
            AgentId: State.AgentId,
            WorkingDirectory: State.WorkingDirectory,
            ResumeSessionId: resumeSessionId,
            PermissionMode: NormalizePermissionMode(explicitInitialPermissionId ?? State.Composer.SelectedPermissionId),
            InitialModelId: effectiveInitialModelId,
            InitialEffortId: initialEffortId,
            AccountEnvironment: AccountEnvironment,
            UnsetEnvironment: UnsetEnvironment,
            McpServers: resolvedMcpServers,
            ExtraArgs: BackendExtraArgs,
            ForceUnsetEnvironment: ForceUnsetEnvironment);

        AcpSessionStartResult started;
        try
        {
            started = await transport.StartAsync(request, callbacks, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpAuthRequiredException ex)
        {
            Bridge.FinishHistoryReplay(generation, discard: true);
            await DisposeTransportAsync().ConfigureAwait(false);
            RunOnUi(() =>
            {
                State.IsConnecting = false;
                State.IsAuthRequired = true;
                State.AppendDiagnosticLine(ex.Message);
                State.ErrorBanner = FormatErrorBannerSummary(ex.Message);
                State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiAuthRequiredTitle);
                _activityService?.ReportStatus(ItemId, ItemActivity.Waiting);
            });
            throw;
        }
        catch (OperationCanceledException)
        {
            Bridge.FinishHistoryReplay(generation, discard: true);
            await DisposeTransportAsync().ConfigureAwait(false);
            RunOnUi(() =>
            {
                State.IsConnecting = false;
                if (!State.IsBusy)
                {
                    _activityService?.ResetToIdle(ItemId);
                }
            });
            throw;
        }
        catch (Exception ex)
        {
            Bridge.FinishHistoryReplay(generation, discard: true);
            await DisposeTransportAsync().ConfigureAwait(false);
            var message = FormatControllerError(ex.Message);
            RunOnUi(() =>
            {
                State.IsConnecting = false;
                State.AppendDiagnosticLine(message);
                var summary = FormatErrorBannerSummary(message);
                State.ErrorBanner = summary;
                State.StatusText = AwAgentTurnBridge.FormatErrorStatusText(summary);
                _activityService?.ReportStatus(ItemId, ItemActivity.Error);
            });
            throw;
        }

        var fellBackToNew = !string.IsNullOrWhiteSpace(resumeSessionId)
            && string.Equals(started.Kind, "new", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            var actualCodexHome = ResolveEnvValue(transport.LaunchEnvironment ?? AccountEnvironment, "CODEX_HOME")
                ?? Path.Combine(ResolveUserHome(), ".codex");
            var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            _launchedCodexCuaPipe = string.Equals(actualCodexHome, preStartCodexHome, pathComparison)
                ? preStartCodexCuaPipe
                : CaptureLaunchedCodexCuaPipe(transport.LaunchEnvironment ?? AccountEnvironment, resolvedMcpServers);
        }
        else
        {
            _launchedCodexCuaPipe = null;
        }
        LaunchedBackendRef = launchBackendRef;
        Bridge.FinishHistoryReplay(generation, discard: fellBackToNew);
        Bridge.ApplySessionStart(started, transport.SourceLabel, transport.ProtocolVersion, transport.Initialized);

        var confirmedModel = GetTransportReportedModelId(transport, started)
            ?? (string.IsNullOrWhiteSpace(request.InitialModelId) ? null : request.InitialModelId);
        lock (_modelSyncGate)
        {
            _confirmedTransportModelId = confirmedModel;
            if (!string.IsNullOrWhiteSpace(_pendingModelId)
                && !string.IsNullOrWhiteSpace(confirmedModel)
                && (string.Equals(_pendingModelId, confirmedModel, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ApplyModelPrefixIfNeeded(_pendingModelId, ModelPrefix), confirmedModel, StringComparison.OrdinalIgnoreCase)))
            {
                _pendingModelId = null;
            }
        }

        await ApplyInitialLaunchPreferencesAsync(
            transport,
            started,
            rawInitialModelId,
            effectiveInitialModelId,
            preserveCustomModel,
            explicitInitialEffortId,
            explicitInitialFastMode,
            explicitInitialPermissionId,
            cancellationToken).ConfigureAwait(false);

        ConfiguredInitialModelId = null;
        ConfiguredInitialEffortId = null;
        ConfiguredInitialFastMode = null;
        if (!string.IsNullOrWhiteSpace(explicitInitialPermissionId))
        {
            // Keep the configured/user-selected permission across reconnects and idle resumes (#443).
            ConfiguredInitialPermissionId = NormalizePermissionMode(explicitInitialPermissionId);
        }

        SyncPromptSuggestionSettingsToComposer();
        RunOnUi(() =>
        {
            if (!State.IsBusy && !State.IsAuthRequired)
            {
                _activityService?.ResetToIdle(ItemId);
            }
        });

        if (!string.IsNullOrWhiteSpace(started.SessionId))
        {
            ConfiguredResumeSessionId = started.SessionId;
        }

        lock (_connectGate)
        {
            _lastStartResult = started;
            _hasStartedOnce = true;
        }

        Volatile.Write(ref _isIdleSuspended, false);
        RecordActivity();

        if (!string.IsNullOrWhiteSpace(resumeSessionId) && State.Messages.Count == 0)
        {
            // If session/load fell back to session/new, started.SessionId is a brand-new empty id while the
            // saved transcript on disk still lives under resumeSessionId. Always try to hydrate so restored
            // sessions never remain empty when local history exists.
            var primaryId = !fellBackToNew && !string.IsNullOrWhiteSpace(started.SessionId)
                ? started.SessionId
                : resumeSessionId;
            var hydrated = await TryHydrateLocalTranscriptFallbackAsync(
                primaryId,
                transport.LaunchEnvironment,
                replaceExisting: false,
                sessionService: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (hydrated == 0 && !string.Equals(primaryId, resumeSessionId, StringComparison.Ordinal))
            {
                await TryHydrateLocalTranscriptFallbackAsync(
                    resumeSessionId,
                    transport.LaunchEnvironment,
                    replaceExisting: false,
                    sessionService: null,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            if (_taskMemory is null && !string.IsNullOrWhiteSpace(AppDataDirectory))
            {
                var saved = await Task.Run(() => AwMultiAgentTimelineLoader.TryLoad(AppDataDirectory, ItemId, memoryOnly: true),
                    cancellationToken).ConfigureAwait(false);
                if (saved?.ItemId == ItemId && saved.MemorySessionId == resumeSessionId) _taskMemory = saved.TaskMemory;
            }

            _memoryReminder = new object();
        }

        RunOnUi(() => State.CanLogout = SupportsLogout);
        RefreshCustomAgents(_customAgentLocationsOverride);
        _collabBridge?.RegisterSession(this);
        if (Interlocked.CompareExchange(ref _pluginSessionStartedNotified, 1, 0) == 0)
        {
            PluginHost?.Agents.NotifySessionStarted(ItemId, State.AgentId, State.AgentName, DisplayTitle, State.WorkingDirectory);
        }

        SessionStarted?.Invoke(this, started);
        return started;
    }

    /// <summary>Sends a prompt produced by <see cref="AwAgentComposerView"/>.</summary>
    public Task<AcpPromptResult> SendPromptAsync(
        AwComposerSendPayload payload,
        IReadOnlyList<CollabMentionReference>? mentions = null,
        CancellationToken cancellationToken = default) =>
        SendPromptAsync(payload, mentions, cancellationToken, collabTurnRef: null);

    private Task<AcpPromptResult> SendPromptAsync(
        AwComposerSendPayload payload,
        IReadOnlyList<CollabMentionReference>? mentions,
        CancellationToken cancellationToken,
        CollabTurnRef? collabTurnRef)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!string.IsNullOrWhiteSpace(payload.CustomAgentId))
        {
            SelectCustomAgent(payload.CustomAgentId);
        }

        var promptText = payload.Text ?? string.Empty;
        if (payload.Quotes is { Count: > 0 } quotes && !AwComposerState.HasFormattedQuotePrefix(promptText))
        {
            promptText = AwComposerState.FormatQuotedPrompt(quotes, promptText);
        }

        if (State.Composer.HasQuotes && !payload.KeepsDraft)
        {
            RunOnUi(() => State.Composer.ClearQuotes());
        }

        var effectiveMentions = mentions is { Count: > 0 } ? mentions : payload.Mentions;
        return SendPromptCoreAsync(promptText, payload.Attachments, effectiveMentions, payload.Quotes, payload, cancellationToken, collabTurnRef);
    }

    /// <summary>
    /// Edits a previously sent user message and rewinds the conversation (#215): cancels any active turn,
    /// clears queued prompts on the abandoned branch, truncates <see cref="AwAgentGuiTabState.Messages"/> at
    /// <paramref name="messageId"/>, rewinds the backend ACP session via native <c>session/fork</c> at the
    /// tracked pre-turn cursor (or starts a fresh session carrying an <c>&lt;octopus-edited-context&gt;</c>
    /// preamble of the kept prior turns), and sends the edited prompt.
    /// </summary>
    public async Task SendEditedTurnAsync(
        string messageId,
        AwComposerSendPayload payload,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(payload);

        // Exit edit mode immediately on submit so the composer banner never lingers while cancelling an active turn.
        RunOnUi(() => State.ClearEditingTurnState(restoreDraft: false));

        using var drainHold = HoldQueueDrain();
        if (IsBusy)
        {
            await CancelTurnForFollowUpAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            State.QueuedPrompts.Clear();
            State.ClearEditingTurnState(restoreDraft: false);
        });

        if (await RewindToTurnAsync(messageId, payload, restartSession: true, cancellationToken).ConfigureAwait(false))
        {
            await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Regenerates a reply: the prompt that led to <paramref name="message"/> and everything after it leave the
    /// timeline, the agent session rewinds to before that prompt, and the same prompt is sent again.
    /// </summary>
    /// <param name="message">The reply to regenerate.</param>
    /// <param name="send">Sends the prompt once the session is rewound; defaults to this controller.</param>
    /// <param name="switchPending">
    /// <paramref name="send"/> moves the conversation to another agent or backend first, so the rewound session is not
    /// restarted here.
    /// </param>
    /// <param name="cancellationToken">Cancels the rewind and the send.</param>
    public async Task RetryTurnAsync(
        AwTimelineMessageItem message,
        Func<AwComposerSendPayload, CancellationToken, Task>? send = null,
        bool switchPending = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(message);

        // A second click while the session restarts would rewind further back.
        if (IsBusy || Interlocked.Exchange(ref _retryInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            using var drainHold = HoldQueueDrain();
            await WaitForInFlightAgentSwitchAsync(cancellationToken).ConfigureAwait(false);

            AwTimelineMessageItem? prompt = null;
            AwComposerSendPayload? payload = null;
            RunOnUi(() =>
            {
                for (var i = State.Messages.IndexOf(message); i >= 0; i--)
                {
                    var candidate = State.Messages[i];
                    if (candidate.Kind == AwTimelineItemKind.User
                        && (!string.IsNullOrWhiteSpace(candidate.VisibleUserText) || candidate.Attachments.Count > 0))
                    {
                        prompt = candidate;
                        break;
                    }
                }

                if (prompt is null)
                {
                    return;
                }

                payload = new AwComposerSendPayload(
                    Text: AwBuiltinSkills.Attach(prompt.VisibleUserText, prompt.SentSkills),
                    Attachments: [.. prompt.Attachments],
                    ModeId: State.Composer.SelectedModeId,
                    CustomAgentId: State.Composer.SelectedCustomAgentId,
                    ModelId: State.Composer.SelectedModelId,
                    PermissionId: State.Composer.SelectedPermissionId,
                    EffortIndex: State.Composer.SelectedEffortIndex,
                    FastMode: State.Composer.FastMode,
                    ThinkingEnabled: State.Composer.ThinkingEnabled,
                    Quotes: prompt.SentQuotes.Count > 0 ? [.. prompt.SentQuotes] : null,
                    KeepsDraft: true);

                State.ClearEditingTurnState(restoreDraft: true);
                State.QueuedPrompts.Clear();
            });

            if (prompt is null || payload is null
                || !await RewindToTurnAsync(prompt.Id, payload, restartSession: !switchPending, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (send is null)
            {
                await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await send(payload, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Volatile.Write(ref _retryInFlight, 0);
        }
    }

    /// <summary>
    /// Drops the user message <paramref name="messageId"/> and everything after it, and takes the agent session back
    /// to the same point. False when <paramref name="payload"/> must not be sent: the session did not restart, and the
    /// prompt is back in the timeline with the reason.
    /// </summary>
    private async Task<bool> RewindToTurnAsync(
        string messageId,
        AwComposerSendPayload payload,
        bool restartSession,
        CancellationToken cancellationToken)
    {
        // A reply from another agent means the tracked cursor does not belong to the session running now.
        var fromAnotherAgent = false;
        RunOnUi(() => fromAnotherAgent = State.Messages
            .SkipWhile(m => !string.Equals(m.Id, messageId, StringComparison.Ordinal))
            .Any(m => m.Kind != AwTimelineItemKind.User
                && !string.IsNullOrEmpty(m.AgentId)
                && !string.Equals(m.AgentId, State.AgentId, StringComparison.OrdinalIgnoreCase)));

        var editIndex = Bridge.TruncateTimelineAtMessage(messageId, out var priorCursorId, out var priorContextPreamble);
        if (editIndex < 0)
        {
            return true;
        }

        _taskMemory = null;
        _memoryReminder = null;
        RunOnUi(() =>
        {
            State.ActivityTray.WorkflowTasks.Clear();
            State.ActivityTray.NotifyDerivedChanged();
        });
        var hasPriorTurns = !string.IsNullOrEmpty(priorContextPreamble);
        string? forkedSessionId = null;

        if (hasPriorTurns
            && !fromAnotherAgent
            && PendingHandoffContext is null
            && !string.IsNullOrWhiteSpace(priorCursorId)
            && _transport is { IsConnected: true, Initialized.AgentCapabilities.SessionCapabilities.SupportsFork: true } currentTransport)
        {
            try
            {
                var forked = await currentTransport.ForkSessionAsync(
                    State.WorkingDirectory,
                    cursorId: priorCursorId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(forked.SessionId))
                {
                    forkedSessionId = forked.SessionId;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or IOException or ObjectDisposedException)
            {
                // Fall back to starting a fresh session with an <octopus-edited-context> preamble.
            }
        }

        var resumesFork = forkedSessionId is not null;
        ConfiguredResumeSessionId = forkedSessionId;
        _pendingEditedContextPreamble = !resumesFork && hasPriorTurns ? priorContextPreamble : null;
        if (!resumesFork)
        {
            _customAgentPrompt.Reset();

            // A staged agent handoff still summarizes the turns just dropped; the preamble replaces it.
            PendingHandoffContext = null;
        }

        if (!restartSession)
        {
            await DisposeTransportAsync().ConfigureAwait(false);
        }
        else
        {
            try
            {
                await StartWithTimelinePreservationAsync(ConfiguredResumeSessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The prompt already left the timeline: put it back with the reason so it is not lost.
                Bridge.FailUserTurn(Bridge.BeginUserTurn(payload.Text, payload.Attachments, payload.Quotes), ex.Message);
                return false;
            }
        }

        Bridge.LatestSessionCursorId = resumesFork ? priorCursorId : null;
        return !_disposed;
    }

    /// <summary>Enqueues a prompt to be sent automatically when the active turn finishes (or immediately if idle).</summary>
    public AwQueuedPromptItem EnqueuePrompt(AwComposerSendPayload payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(payload);

        AwQueuedPromptItem? item = null;
        RunOnUi(() =>
        {
            if (State.IsEditingTurn || State.Composer.IsEditingTurn)
            {
                State.ClearEditingTurnState(restoreDraft: false);
            }

            item = State.EnqueuePrompt(payload);
        });

        if (!IsBusy && !IsInitialPromptPendingOrDispatching && !IsAgentSwitchInFlight && !IsConnectInFlight && !State.QueuedPrompts.IsQueuePaused)
        {
            ScheduleQueueDrainIfReady();
        }

        return item ?? new AwQueuedPromptItem(
            Id: "queued-" + Guid.NewGuid().ToString("N")[..8],
            PreviewText: AwAgentGuiTabState.BuildSingleLinePreview(payload.Text, 120),
            FullTooltip: payload.Text ?? string.Empty,
            AttachmentCount: payload.Attachments.Count,
            Payload: payload);
    }

    /// <summary>
    /// Interrupts/cancels any running turn and immediately sends the queued prompt identified by
    /// <paramref name="queuedId"/> (steer-while-running).
    /// </summary>
    public async Task SendQueuedNowAsync(string queuedId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(queuedId))
        {
            return;
        }

        // The cancelled turn drains the queue as it settles; without the hold the next item would race the chosen one.
        using var drainHold = HoldQueueDrain();
        AwQueuedPromptItem? queued = null;
        RunOnUi(() => queued = State.QueuedPrompts.TakeById(queuedId));
        if (queued is null)
        {
            return;
        }

        await WaitForInFlightAgentSwitchAsync(cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            return;
        }

        if (IsBusy)
        {
            await CancelTurnForFollowUpAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_disposed)
        {
            return;
        }

        if (!IsConnected)
        {
            await EnsureStartedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var payload = queued.Payload ?? BuildFallbackPayload(queued);
        if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
        {
            return;
        }

        await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resumes a paused prompt queue and drains the next queued item if no turn is active.</summary>
    public Task ResumeQueueAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RunOnUi(() => State.QueuedPrompts.Resume());
        if (!IsBusy && State.QueuedPrompts.QueuedPrompts.Count > 0)
        {
            return DrainQueuedPromptsAsync(cancellationToken);
        }

        return Task.CompletedTask;
    }

    /// <summary>Pauses automatic sending of queued prompts without clearing them.</summary>
    public void PauseQueue() => RunOnUi(() => State.QueuedPrompts.Pause());

    /// <summary>Removes all queued prompts.</summary>
    public void ClearQueue() => RunOnUi(() => State.QueuedPrompts.Clear());

    /// <summary>Removes a single queued prompt by id.</summary>
    public bool RemoveQueuedPrompt(string queuedId)
    {
        var removed = false;
        RunOnUi(() => removed = State.QueuedPrompts.Remove(queuedId));
        return removed;
    }

    /// <summary>
    /// Builds a concise, sanitized <c>&lt;session_handoff&gt;</c> summary from the current timeline
    /// (modeled on <c>TimelineHandoffBuilder</c>, excluding private thinking scratchpads) suitable for
    /// switching agents in place or forking a session into a new tab.
    /// </summary>
    public string BuildHandoffContext(int? maxMessages = null) =>
        BuildHandoffContext(maxMessages, fromAgentName: DisplayTitle, toAgentName: DisplayTitle, isFork: true);

    private string BuildHandoffContext(
        int? maxMessages,
        string? fromAgentName,
        string? toAgentName,
        bool isFork)
    {
        const int maxPromptChars = 12_000;
        const int maxTurnChars = 1_500;
        const int maxToolLineChars = 180;
        const int maxToolOutputChars = 400;
        const int recentToolOutputs = 6;

        List<AwTimelineMessageItem> snapshot = [];
        List<string> impactedFiles = [];
        RunOnUi(() =>
        {
            snapshot = State.Messages.ToList();
            foreach (var file in State.ImpactedFiles)
            {
                if (!string.IsNullOrWhiteSpace(file.Path))
                {
                    impactedFiles.Add(file.Path);
                }
            }
        });

        if (maxMessages is { } limit && limit > 0 && snapshot.Count > limit)
        {
            snapshot = snapshot.GetRange(snapshot.Count - limit, limit);
        }

        var blocks = new List<string>(snapshot.Count * 2);
        var changedFiles = new SortedSet<string>(impactedFiles, StringComparer.Ordinal);
        var memory = (maxMessages is null ? _taskMemory : null) ?? new AwSessionTaskMemory().Advance(snapshot, []);
        var toolBlockIndices = new List<int>();

        foreach (var msg in snapshot)
        {
            if (msg.Kind == AwTimelineItemKind.User)
            {
                var visible = msg.VisibleUserText.Trim();
                if (visible.Length == 0 && msg.Attachments.Count > 0)
                {
                    visible = $"[Attachments: {string.Join(", ", msg.Attachments.Select(static a => a.Label))}]";
                }

                if (visible.Length == 0)
                {
                    continue;
                }

                blocks.Add($"**User:**\n{TruncateHandoffText(visible, maxTurnChars)}");
            }
            else if (msg.Kind == AwTimelineItemKind.Assistant)
            {
                // Deliberately omit private ThinkingText scratchpads so model-specific reasoning does not pollute the next agent.
                foreach (var tool in msg.ToolCalls)
                {
                    if (!string.IsNullOrWhiteSpace(tool.DiffFilePath))
                    {
                        changedFiles.Add(tool.DiffFilePath.Trim());
                    }

                    var target = !string.IsNullOrWhiteSpace(tool.CommandPreview)
                        ? tool.CommandPreview
                        : (!string.IsNullOrWhiteSpace(tool.Target) ? tool.Target : tool.Title);
                    var exitSuffix = tool.ExitCode is { } code && code != 0 ? $" [exit {code}]" : string.Empty;
                    var targetPreview = TruncateHandoffText(
                        AwAgentGuiTabState.BuildSingleLinePreview(target, maxToolLineChars),
                        maxToolLineChars);
                    var line = $"- {tool.Title}: {targetPreview}{exitSuffix}";
                    if (!string.IsNullOrWhiteSpace(tool.TerminalOutput))
                    {
                        toolBlockIndices.Add(blocks.Count);
                        line += "\n```\n" + TruncateHandoffText(tool.TerminalOutput.Trim(), maxToolOutputChars) + "\n```";
                    }

                    blocks.Add(line);
                }

                var reply = (!string.IsNullOrWhiteSpace(msg.MarkdownText) ? msg.MarkdownText : msg.Text)?.Trim() ?? string.Empty;
                if (reply.Length > 0)
                {
                    var speaker = string.IsNullOrWhiteSpace(msg.AuthorName) ? "Assistant" : $"Assistant ({msg.AuthorName})";
                    blocks.Add($"**{speaker}:**\n{TruncateHandoffText(reply, maxTurnChars)}");
                }
            }
        }

        if (blocks.Count == 0 && memory.Initial is null)
        {
            return string.Empty;
        }

        if (toolBlockIndices.Count > recentToolOutputs)
        {
            var stripCount = toolBlockIndices.Count - recentToolOutputs;
            for (var i = 0; i < stripCount; i++)
            {
                var idx = toolBlockIndices[i];
                var nl = blocks[idx].IndexOf('\n');
                if (nl > 0)
                {
                    blocks[idx] = blocks[idx][..nl];
                }
            }
        }

        var fromLabel = string.IsNullOrWhiteSpace(fromAgentName) ? DisplayTitle : fromAgentName;
        var toLabel = string.IsNullOrWhiteSpace(toAgentName) ? DisplayTitle : toAgentName;
        var head = new StringBuilder();
        head.AppendLine("<session_handoff>");
        head.AppendLine(isFork
            ? $"Forked conversation handoff from {fromLabel} in `{State.WorkingDirectory}`. Continue from the context below."
            : $"Conversation handoff from {fromLabel} to {toLabel} in `{State.WorkingDirectory}`. Continue seamlessly from the context below.");

        var checkpoint = memory.Render();
        if (checkpoint.Length > 0) head.AppendLine().AppendLine(checkpoint);

        if (changedFiles.Count > 0)
        {
            head.AppendLine().AppendLine("### Changed Files");
            foreach (var file in changedFiles.Take(40))
            {
                if (head.Length + file.Length > 9_000) break;
                head.Append("- `").Append(file).AppendLine("`");
            }
        }

        const string tailText = "</session_handoff>";
        const string convHeader = "\n### Conversation\n";
        var headText = head.ToString().TrimEnd();
        var remaining = maxPromptChars - headText.Length - tailText.Length - convHeader.Length - 32;
        if (remaining <= 200)
        {
            return $"{headText}\n\n{tailText}";
        }

        var kept = new List<string>(blocks.Count);
        var used = 0;
        for (var i = blocks.Count - 1; i >= 0; i--)
        {
            var block = blocks[i];
            var cost = block.Length + 2;
            if (used + cost > remaining && kept.Count > 0)
            {
                break;
            }

            if (cost > remaining)
            {
                kept.Add(TruncateHandoffText(block, Math.Max(120, remaining - 4)));
                break;
            }

            kept.Add(block);
            used += cost;
        }

        kept.Reverse();
        var sb = new StringBuilder();
        sb.Append(headText).Append(convHeader);
        if (kept.Count < blocks.Count)
        {
            sb.AppendLine($"({blocks.Count - kept.Count} earlier items omitted)").AppendLine();
        }

        for (var i = 0; i < kept.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine(kept[i]);
        }

        sb.AppendLine(tailText);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Sends a user prompt over the active transport, applying custom agent instruction injection/change detection (#344)
    /// and <c>&lt;octopus-mentions&gt;</c> context assembly (#370/#372) to the wire prompt while keeping the visible
    /// user timeline bubble clean.
    /// </summary>
    public Task<AcpPromptResult> SendPromptAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments = null,
        IReadOnlyList<CollabMentionReference>? mentions = null,
        CancellationToken cancellationToken = default) =>
        SendPromptCoreAsync(text, attachments, mentions, quotes: null, sourcePayload: null, cancellationToken);

    private async Task<AcpPromptResult> SendPromptCoreAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments,
        IReadOnlyList<CollabMentionReference>? mentions,
        IReadOnlyList<AwQuoteChip>? quotes,
        AwComposerSendPayload? sourcePayload,
        CancellationToken cancellationToken,
        CollabTurnRef? collabTurnRef = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var decision = CheckTurnBudget(isBackground: false);
        if (!decision.Allowed)
        {
            HoldPromptOverBudget(decision, text ?? string.Empty, attachments, mentions, quotes);
            return new AcpPromptResult { StopReason = "cancelled" };
        }

        return await SendPromptCoreAsync(
                text ?? string.Empty,
                attachments,
                mentions,
                quotes,
                decision.OverrideModelId,
                sourcePayload,
                cancellationToken,
                collabTurnRef)
            .ConfigureAwait(false);
    }

    private UsageBudgetDecision CheckTurnBudget(bool isBackground) =>
        BudgetGuard?.CheckLaunch(State.AgentId, State.WorkingDirectory, isBackground, consumeOneTimeBypass: !isBackground)
        ?? UsageBudgetDecision.Permit;

    /// <summary>Keeps a prompt the budget blocked at the head of a paused queue, so nothing the user wrote is lost.</summary>
    private void HoldPromptOverBudget(
        UsageBudgetDecision decision,
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments,
        IReadOnlyList<CollabMentionReference>? mentions,
        IReadOnlyList<AwQuoteChip>? quotes) =>
        RunOnUi(() =>
        {
            State.QueuedPrompts.Pause();
            State.QueuedPrompts.EnqueueFirst(new AwComposerSendPayload(
                Text: text,
                Attachments: attachments ?? [],
                ModeId: State.Composer.SelectedModeId,
                CustomAgentId: State.Composer.SelectedCustomAgentId,
                ModelId: State.Composer.SelectedModelId,
                PermissionId: State.Composer.SelectedPermissionId,
                EffortIndex: State.Composer.SelectedEffortIndex,
                FastMode: State.Composer.FastMode,
                ThinkingEnabled: State.Composer.ThinkingEnabled,
                Mentions: mentions,
                Quotes: quotes));
            State.ErrorBanner = AppLangResources.Format(AppLangResourceKind.BudgetTurnHeld, (object?)AwUsageBudgetText.Reason(decision));
        });

    private async Task ApplyBudgetFallbackModelAsync(string? modelId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modelId)
            || string.Equals(State.Composer.SelectedModelId, modelId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await SelectModelAsync(modelId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AcpRpcException or InvalidOperationException or IOException)
        {
            // This agent does not offer the fallback model: the turn still runs, but the user has to know at which cost.
            // A timeline line, because starting the turn clears the banner.
            RunOnUi(() => State.Messages.Add(new AwTimelineMessageItem
            {
                Id = "msg-budget-" + Guid.NewGuid().ToString("N")[..8],
                Kind = AwTimelineItemKind.System,
                Text = AppLangResources.Format(AppLangResourceKind.BudgetFallbackUnavailable, (object?)modelId),
            }));
        }
    }

    private Task<AcpPromptResult> SendPromptCoreAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments,
        IReadOnlyList<CollabMentionReference>? mentions,
        IReadOnlyList<AwQuoteChip>? quotes,
        string? budgetModelId,
        CancellationToken cancellationToken,
        CollabTurnRef? collabTurnRef = null) =>
        SendPromptCoreAsync(text, attachments, mentions, quotes, budgetModelId, sourcePayload: null, cancellationToken, collabTurnRef);

    private async Task<AcpPromptResult> SendPromptCoreAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments,
        IReadOnlyList<CollabMentionReference>? mentions,
        IReadOnlyList<AwQuoteChip>? quotes,
        string? budgetModelId,
        AwComposerSendPayload? sourcePayload,
        CancellationToken cancellationToken,
        CollabTurnRef? collabTurnRef = null)
    {
        Interlocked.Increment(ref _promptSendInFlight);
        var promptInFlightHeld = true;
        RecordActivity();
        string? pendingConnectQueuedId = null;
        var turnStarted = false;
        var promptWrittenConfirmed = 0;
        var userCancelled = false;

        try
        {
            await WaitForInFlightAgentSwitchAsync(cancellationToken).ConfigureAwait(false);
            if (IsIdleSuspended || (_transport is null && !string.IsNullOrWhiteSpace(ConfiguredResumeSessionId)))
            {
                if (sourcePayload is not null && IsConnectInFlight)
                {
                    RunOnUi(() => pendingConnectQueuedId = State.EnqueuePrompt(sourcePayload).Id);
                }

                var resumed = await ResumeFromIdleAsync(cancellationToken).ConfigureAwait(false);
                if (resumed is null && IsIdleSuspended)
                {
                    throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiErrorRemoteActive));
                }
            }
            else if (IsConnectInFlight || (_transport is not { IsConnected: true } && _hasStartedOnce))
            {
                if (sourcePayload is not null && IsConnectInFlight)
                {
                    RunOnUi(() => pendingConnectQueuedId = State.EnqueuePrompt(sourcePayload).Id);
                }

                await EnsureStartedAsync(
                    resumeSessionId: SessionId ?? ConfiguredResumeSessionId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else if (ShouldReconnectForCodexCuaPipeChange())
            {
                CodexNativeConfigSync.TryRefreshManagedCodexHome(
                    _transport?.LaunchEnvironment ?? AccountEnvironment,
                    ResolveUserHome(),
                    CodexWindowsPipeEnumerator);
                await StartWithTimelinePreservationAsync(
                    SessionId ?? ConfiguredResumeSessionId,
                    cancellationToken).ConfigureAwait(false);
            }

            if (pendingConnectQueuedId is not null)
            {
                var queuedId = pendingConnectQueuedId;
                var keepQueued = false;
                AwQueuedPromptItem? claimed = null;
                RunOnUi(() =>
                {
                    // Exclude our own _promptSendInFlight hold so we only defer when another turn/send claimed the slot.
                    if (State.IsBusy || Bridge.IsTurnActive || Volatile.Read(ref _promptSendInFlight) > 1)
                    {
                        keepQueued = true;
                        return;
                    }

                    claimed = State.QueuedPrompts.TakeById(queuedId);
                });
                pendingConnectQueuedId = null;
                if (keepQueued)
                {
                    return new AcpPromptResult { StopReason = "queued" };
                }

                if (claimed is null)
                {
                    // User edited or removed the queued prompt before reconnect completed.
                    return new AcpPromptResult { StopReason = "cancelled" };
                }
            }

            if (_refreshBotDefaultsAsync is { } refresh && !Bridge.IsTurnActive && !State.IsBusy
                && Volatile.Read(ref _promptSendInFlight) == 1)
            {
                await refresh(cancellationToken).ConfigureAwait(false);
            }

            await EnsurePendingModelAppliedAsync(cancellationToken).ConfigureAwait(false);

            var transport = _transport ?? throw new InvalidOperationException("Session has not been started.");
            await ApplyBudgetFallbackModelAsync(budgetModelId, cancellationToken).ConfigureAwait(false);

            var visibleText = text;
            RunOnUi(() => State.RecordSentPrompt(visibleText));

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
                    _activityService?.ReportStatus(ItemId, ItemActivity.Error);
                });
                throw;
            }

            var wirePrompt = visibleText;
            if (mentions is { Count: > 0 } && _collabBridge is not null)
            {
                wirePrompt = _collabBridge.AppendMentionContext(ItemId, wirePrompt, mentions, linkSessions: true);
            }

            // Agents recognize slash commands only at the start of the prompt, so a command (e.g. /compact) must not get
            // any context block prepended; the pending blocks stay staged for the next regular prompt.
            var isCommandPrompt = AwAgentTurnBridge.IsAgentSlashCommandPrompt(visibleText);
            string? editedContextPreamble = null;
            if (!isCommandPrompt)
            {
                editedContextPreamble = Interlocked.Exchange(ref _pendingEditedContextPreamble, null);
                if (!string.IsNullOrWhiteSpace(editedContextPreamble))
                {
                    wirePrompt = editedContextPreamble + "\n\n" + wirePrompt;
                }
            }

            // A compaction arriving during this prompt must survive acknowledgement of the previous reminder.
            var reminder = isCommandPrompt ? null : Volatile.Read(ref _memoryReminder);
            var handoffContext = isCommandPrompt ? null : PendingHandoffContext;
            if (reminder is not null && handoffContext is null && editedContextPreamble is null)
            {
                RunOnUi(() => _taskMemory ??= new AwSessionTaskMemory().Advance(State.Messages, State.ActivityTray.WorkflowTasks));
                var checkpoint = _taskMemory?.Render();
                if (!string.IsNullOrEmpty(checkpoint)) wirePrompt = $"<session_handoff>\n{checkpoint}\n</session_handoff>\n\n{wirePrompt}";
            }

            if (!string.IsNullOrWhiteSpace(handoffContext))
            {
                wirePrompt = handoffContext + "\n\n" + wirePrompt;
            }

            if (!isCommandPrompt && pendingAgentPrompt is not null)
            {
                wirePrompt = pendingAgentPrompt.Text + "\n\n" + wirePrompt;
            }

            if (PluginHost is { } pluginHost)
            {
                var intercept = await pluginHost.Composer.EvaluateWillSendPromptAsync(
                    ItemId,
                    State.AgentId,
                    ProjectId,
                    State.WorkingDirectory,
                    wirePrompt,
                    cancellationToken).ConfigureAwait(false);
                if (intercept.Cancelled)
                {
                    var reason = string.IsNullOrWhiteSpace(intercept.CancelReason)
                        ? (AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                            ? $"已被插件「{intercept.CancelledByPlugin ?? "Plugin"}」拦截发送。"
                            : $"Prompt send blocked by plugin \"{intercept.CancelledByPlugin ?? "Plugin"}\".")
                        : $"{intercept.CancelledByPlugin ?? "Plugin"}: {intercept.CancelReason}";
                    RunOnUi(() =>
                    {
                        State.Messages.Add(new AwTimelineMessageItem
                        {
                            Id = "msg-plugin-blocked-" + Guid.NewGuid().ToString("N")[..8],
                            Kind = AwTimelineItemKind.Interrupted,
                            Text = reason,
                        });
                    });
                    return new AcpPromptResult { StopReason = "cancelled" };
                }

                wirePrompt = intercept.Prompt;
            }

            var turnStart = 0;
            RunOnUi(() =>
            {
                turnStart = State.Messages.Count;
                _taskMemory ??= new AwSessionTaskMemory().Advance(State.Messages, State.ActivityTray.WorkflowTasks);
            });
            var epoch = Bridge.BeginUserTurn(visibleText, attachments, quotes);
            turnStarted = true;

            var turn = new ActiveTurn(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
            lock (_turnGate)
            {
                _activeTurn = turn;
            }

            // Capture the live session generation before prompt submission so confirmation always binds to the
            // exact generation that wrote the prompt rather than a later reconnected session.
            var promptGeneration = Bridge.SessionGeneration;
            Action onPromptWritten = () =>
            {
                if (Interlocked.Exchange(ref promptWrittenConfirmed, 1) == 0)
                {
                    if (!isCommandPrompt) pendingAgentPrompt?.ConfirmWritten();
                    if (!string.IsNullOrWhiteSpace(handoffContext))
                    {
                        Interlocked.CompareExchange(ref _pendingHandoffContext, null, handoffContext);
                    }

                    if (OnCollabPromptWritten is { } collabWritten
                        && collabTurnRef is { TaskId: { Length: > 0 }, ThreadId: { Length: > 0 }, DeliveryId: { Length: > 0 } })
                    {
                        collabWritten(ItemId, collabTurnRef.TaskId, collabTurnRef.ThreadId, collabTurnRef.DeliveryId, promptGeneration);
                    }
                }
            };

            var completedNormally = false;
            var suppressedCancel = false;
            string? finalAssistantText = null;
            try
            {
                await AwPastedImages.WhenSavedAsync(attachments, turn.Cts.Token).ConfigureAwait(false);
                var acpAttachments = await ConvertAttachmentsAsync(attachments, turn.Cts.Token).ConfigureAwait(false);
                var result = await transport.PromptAsync(wirePrompt, acpAttachments, onPromptWritten, turn.Cts.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(handoffContext))
                {
                    Interlocked.CompareExchange(ref _pendingHandoffContext, null, handoffContext);
                }

                Bridge.EndUserTurn(epoch, result);
                Interlocked.CompareExchange(ref _memoryReminder, null, reminder);
                RunOnUi(() =>
                {
                    _taskMemory = (_taskMemory ?? new AwSessionTaskMemory()).Advance(
                        State.Messages.Skip(turnStart), State.ActivityTray.WorkflowTasks);
                    for (var i = State.Messages.Count - 1; i >= turnStart; i--)
                    {
                        var msg = State.Messages[i];
                        if (msg is null || msg.Kind != AwTimelineItemKind.Assistant) continue;
                        var text = msg.EffectiveSearchableText.Trim();
                        if (text.Length > 0)
                        {
                            finalAssistantText = text;
                            break;
                        }
                    }
                });
                completedNormally = true;
                if (result.Usage is { TotalTokens: > 0 } turnUsage)
                {
                    BudgetGuard?.ReportTurnTokens(turnUsage.TotalTokens);
                }

                if (HasMultiAgentHistory || PersistMultiAgentTimeline)
                {
                    await PersistSavedTimelineAsync().ConfigureAwait(false);
                }
                else if (!string.IsNullOrWhiteSpace(AppDataDirectory) && !string.IsNullOrWhiteSpace(SessionId))
                {
                    // A single-agent session must not shadow native history replay with a partial timeline.
                    var checkpoint = new AwSavedTimelineDocument { ItemId = ItemId, MemorySessionId = SessionId, TaskMemory = _taskMemory };
                    await AwMultiAgentTimelineLoader.SaveAsync(AppDataDirectory, checkpoint, memoryOnly: true, CancellationToken.None).ConfigureAwait(false);
                }

                return result;
            }
            catch (OperationCanceledException) when (turn.CancelRequested || cancellationToken.IsCancellationRequested)
            {
                userCancelled = true;
                Bridge.CancelUserTurn(epoch);
                suppressedCancel = turn.SuppressQueuePause;
                if (!suppressedCancel)
                {
                    RunOnUi(() =>
                    {
                        if (State.QueuedPrompts.HasQueuedPrompts)
                        {
                            State.QueuedPrompts.Pause();
                        }
                    });
                }

                throw;
            }
            catch (Exception ex)
            {
                Bridge.FailUserTurn(epoch, ex.Message);
                RunOnUi(() =>
                {
                    if (State.QueuedPrompts.HasQueuedPrompts)
                    {
                        State.QueuedPrompts.Pause();
                    }
                });
                throw;
            }
            finally
            {
                lock (_turnGate)
                {
                    if (ReferenceEquals(_activeTurn, turn))
                    {
                        _activeTurn = null;
                    }
                }

                turn.Cts.Dispose();
                turn.Settled.TrySetResult();

                if (promptInFlightHeld)
                {
                    promptInFlightHeld = false;
                    Interlocked.Decrement(ref _promptSendInFlight);
                }

                if (!_disposed && collabTurnRef is { ThreadId: { Length: > 0 } })
                {
                    OnCollabTurnEnded?.Invoke(ItemId, collabTurnRef, completedNormally, finalAssistantText, completedNormally || userCancelled ? null : State.ErrorBanner);
                }

                if ((completedNormally || suppressedCancel) && !_disposed)
                {
                    var hasReadyQueued = false;
                    RunOnUi(() => hasReadyQueued = !State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0);
                    if (hasReadyQueued)
                    {
                        ScheduleQueueDrainIfReady();
                    }
                    else if (completedNormally && HasPendingModelSwitch && IsConnected && !IsBusy)
                    {
                        _ = EnsurePendingModelAppliedAsync(_lifetimeCts.Token);
                    }

                    // Only notify idle here for non-collab turns; collab deliveries notify idle AFTER releasing _collabDeliveryInFlight.
                    if (!hasReadyQueued && !IsBusy && Volatile.Read(ref _collabDeliveryInFlight) == 0)
                    {
                        NotifyCollabIdleWhenReady();
                    }
                }
                else if (!_disposed && !IsBusy && Volatile.Read(ref _collabDeliveryInFlight) == 0)
                {
                    NotifyCollabIdleWhenReady();
                }
            }
        }
        catch (Exception ex)
        {
            if (pendingConnectQueuedId is not null)
            {
                var queuedId = pendingConnectQueuedId;
                RunOnUi(() => State.QueuedPrompts.Remove(queuedId));
            }

            // Restore composer draft when the prompt never reached the transport (reconnect failed, disconnected,
            // or pre-write transport error). Never restore once written or when the user explicitly stopped (#517).
            var cancelledByCaller = userCancelled || (ex is OperationCanceledException && cancellationToken.IsCancellationRequested);
            if (!_disposed
                && !cancelledByCaller
                && sourcePayload is { KeepsDraft: false }
                && Volatile.Read(ref promptWrittenConfirmed) == 0)
            {
                RunOnUi(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    State.Composer.RestoreDraft(sourcePayload);
                    if (!turnStarted && string.IsNullOrWhiteSpace(State.ErrorBanner) && ex is not OperationCanceledException)
                    {
                        State.ErrorBanner = FormatErrorBannerSummary(ex.Message);
                    }
                });
            }

            throw;
        }
        finally
        {
            if (promptInFlightHeld)
            {
                Interlocked.Decrement(ref _promptSendInFlight);
            }
        }
    }

    /// <summary>
    /// Consumes and sends <see cref="PendingInitialPrompt"/> once the session is connected. If another turn is
    /// already active, the prompt is enqueued so it runs immediately afterward without racing.
    /// </summary>
    public async Task<bool> TryDispatchPendingInitialPromptAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !IsConnected)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _initialPromptDispatchInFlight, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            var prompt = Interlocked.Exchange(ref _pendingInitialPrompt, null);
            if (string.IsNullOrWhiteSpace(prompt) || _disposed || !IsConnected)
            {
                return false;
            }

            AwComposerSendPayload? payload = null;
            RunOnUi(() =>
            {
                payload = new AwComposerSendPayload(
                    Text: prompt,
                    Attachments: [],
                    ModeId: State.Composer.SelectedModeId,
                    CustomAgentId: State.Composer.SelectedCustomAgentId,
                    ModelId: State.Composer.SelectedModelId,
                    PermissionId: State.Composer.SelectedPermissionId,
                    EffortIndex: State.Composer.SelectedEffortIndex,
                    FastMode: State.Composer.FastMode,
                    ThinkingEnabled: State.Composer.ThinkingEnabled);
            });

            if (payload is null || _disposed || !IsConnected)
            {
                return false;
            }

            if (IsBusy)
            {
                EnqueuePrompt(payload);
                return true;
            }

            try
            {
                await SendPromptAsync(payload, cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // SendPromptAsync already records a structured error turn via AwAgentTurnBridge.FailUserTurn.
                return false;
            }
        }
        finally
        {
            Volatile.Write(ref _initialPromptDispatchInFlight, 0);
            if (!_disposed && IsConnected && !IsBusy)
            {
                ScheduleQueueDrainIfReady();
            }
        }
    }

    /// <summary>Interrupts the running turn, cancels pending approvals, and drops late trailing events.</summary>
    public Task CancelTurnAsync(CancellationToken cancellationToken = default) =>
        CancelTurnCoreAsync(suppressQueuePause: false, cancellationToken);

    /// <summary>
    /// Cancels the running turn and waits for it to settle, so a prompt sent right after it neither overlaps the old
    /// turn nor puts its user message above the old turn's "interrupted" marker.
    /// </summary>
    private async Task CancelTurnForFollowUpAsync(CancellationToken cancellationToken)
    {
        if (await CancelTurnCoreAsync(suppressQueuePause: true, cancellationToken).ConfigureAwait(false) is not { } turn)
        {
            return;
        }

        try
        {
            await turn.Settled.Task.WaitAsync(CancelledTurnSettleTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A transport that ignores cancellation must not block the follow-up; the bridge ignores the superseded turn.
            RunOnUi(() => State.AppendDiagnosticLine("Cancelled turn did not settle in time; continuing with the next prompt."));
        }
    }

    private async Task<ActiveTurn?> CancelTurnCoreAsync(bool suppressQueuePause, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _pendingInitialPrompt, null);
        ActiveTurn? turn;
        lock (_turnGate)
        {
            turn = _activeTurn;
            if (turn is not null)
            {
                turn.SuppressQueuePause |= suppressQueuePause;
                turn.CancelRequested = true;
            }
        }

        Bridge.CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));

        if (turn is not null)
        {
            try
            {
                await turn.Cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        else if (Bridge.IsTurnActive)
        {
            Bridge.CancelUserTurn(epoch: 0);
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

        return turn;
    }

    /// <summary>Switches the active agent in place, restarting the transport and resetting custom-agent prompt state.</summary>
    public Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default) =>
        SwitchAgentAsync(agentId, modelId: null, cancellationToken);

    /// <summary>
    /// Switches the active agent in place, restarting the transport, resetting custom-agent prompt state,
    /// recording an agent-switch divider when prior turns exist, and optionally selecting <paramref name="modelId"/>.
    /// </summary>
    public Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        string? modelId,
        CancellationToken cancellationToken = default) =>
        SwitchAgentAsync(
            agentId,
            modelId,
            previousAgentNameOverride: null,
            addSwitchDivider: true,
            cancellationToken);

    internal async Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        string? modelId,
        string? previousAgentNameOverride,
        bool addSwitchDivider,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        if (IsBusy)
        {
            await CancelTurnCoreAsync(suppressQueuePause: true, cancellationToken).ConfigureAwait(false);
        }

        lock (_modelSyncGate)
        {
            _confirmedTransportModelId = null;
            _pendingModelId = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
            _inFlightModelSwitchTask = null;
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        ResetSessionTelemetry();
        _customAgentPrompt.Reset();
        ConfiguredResumeSessionId = null;

        var previousAgentId = State.AgentId;
        var previousAgentName = !string.IsNullOrWhiteSpace(previousAgentNameOverride)
            ? previousAgentNameOverride.Trim()
            : DisplayTitle;
        var isAgentChange = !string.Equals(previousAgentId, agentId, StringComparison.OrdinalIgnoreCase);

        UpdateAgentMetadataOnUi(agentId, modelId);

        var hasTimelineMessages = false;
        RunOnUi(() => hasTimelineMessages = State.Messages.Count > 0);

        if (hasTimelineMessages || _taskMemory?.Initial is not null)
        {
            // SwitchAgentAsync always starts a fresh ACP session (resumeSessionId: null), so stage a handoff
            // summary whenever prior turns exist—even when the runtime already pre-updated State.AgentId or
            // restarted the same agent on a different backend/account.
            var handoff = BuildHandoffContext(
                maxMessages: null,
                fromAgentName: previousAgentName,
                toAgentName: State.AgentName,
                isFork: false);
            if (!string.IsNullOrWhiteSpace(handoff))
            {
                PersistMultiAgentTimeline = true;
                PendingHandoffContext = handoff;
                _pendingEditedContextPreamble = null;
            }

            if (addSwitchDivider && isAgentChange)
            {
                HasMultiAgentHistory = true;
                PersistMultiAgentTimeline = true;
                RunOnUi(() =>
                {
                    State.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = "msg-switch-" + Guid.NewGuid().ToString("N")[..8],
                        Kind = AwTimelineItemKind.System,
                        AgentId = State.AgentId,
                        AuthorName = State.AgentName,
                        Text = $"{previousAgentName} → {State.AgentName}",
                        TimestampUtc = DateTimeOffset.UtcNow,
                        TimestampText = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    });
                });
            }
        }

        var started = await StartAsync(resumeSessionId: null, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(modelId))
        {
            var expectedTransportModel = ApplyModelPrefixIfNeeded(modelId, ModelPrefix) ?? modelId;
            var needsModelApply = false;
            lock (_modelSyncGate)
            {
                needsModelApply = !string.Equals(_confirmedTransportModelId, expectedTransportModel, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(_confirmedTransportModelId, modelId, StringComparison.OrdinalIgnoreCase);
            }

            if (needsModelApply)
            {
                try
                {
                    await SelectModelAsync(modelId, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is AcpRpcException or InvalidOperationException or IOException or ObjectDisposedException)
                {
                }
            }
        }

        if (HasMultiAgentHistory || PersistMultiAgentTimeline)
        {
            await PersistSavedTimelineAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!_disposed && IsConnected && !IsBusy && !IsAgentSwitchInFlight)
        {
            ScheduleQueueDrainIfReady();
        }

        return started;
    }

    /// <summary>Switches the active model on the live transport and updates <see cref="AwComposerState"/>.</summary>
    public async Task SelectModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        var normalized = modelId.Trim();
        ConfiguredInitialModelId = normalized;
        lock (_modelSyncGate)
        {
            _pendingModelId = normalized;
        }

        if (_transport is { IsConnected: true })
        {
            await ApplyModelToTransportCoreAsync(
                normalized,
                allowReconnectOnCustomModel: !IsBusy,
                throwOnFailure: true,
                cancellationToken).ConfigureAwait(false);
        }

        SyncSelectedModelOnUi(normalized);
        SyncPromptSuggestionSettingsToComposer();
    }

    /// <summary>Switches the active ACP session mode on the live transport and updates <see cref="AwComposerState"/>.</summary>
    public async Task SelectModeAsync(string modeId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modeId);

        if (_transport is { IsConnected: true } transport)
        {
            if (!string.IsNullOrWhiteSpace(Bridge.ModeConfigId))
            {
                await transport.SetConfigOptionAsync(Bridge.ModeConfigId, modeId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transport.SetModeAsync(modeId, cancellationToken).ConfigureAwait(false);
            }
        }

        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.Composer.SelectMode(modeId);
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });

        SyncPromptSuggestionSettingsToComposer();
    }

    /// <summary>Updates the active permission level and forwards supported mode/config changes to the transport.</summary>
    public async Task SelectPermissionAsync(string permissionId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionId);

        var normalized = NormalizePermissionMode(permissionId);
        ConfiguredInitialPermissionId = normalized;
        var uiPerm = ToUiPermissionId(normalized);
        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.Composer.SelectPermission(uiPerm);
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });

        PermissionChanged?.Invoke(this, normalized);
        await ForwardPermissionToTransportAsync(uiPerm, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Dismisses one background shell entry from <see cref="AwActivityTrayState"/>.</summary>
    public bool DismissBackgroundShell(string id) => Bridge.DismissBackgroundShell(id);

    /// <summary>Clears all background async task entries from <see cref="AwActivityTrayState"/>.</summary>
    public void ClearBackgroundActivities() => Bridge.ClearBackgroundActivities();

    /// <summary>
    /// Clears timeline messages, persisted <c>timeline.json</c>, and the stored resume session id, then restarts
    /// the transport with a fresh ACP session (<c>session/new</c>) so prior turns cannot replay back.
    /// </summary>
    public async Task ResetForFreshSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        if (IsBusy)
        {
            await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_modelSyncGate)
        {
            _confirmedTransportModelId = null;
            _pendingModelId = null;
            _inFlightModelSwitchTask = null;
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        ResetSessionTelemetry();
        _customAgentPrompt.Reset();
        ConfiguredResumeSessionId = null;
        PendingHandoffContext = null;
        _taskMemory = null;
        _memoryReminder = null;
        Interlocked.Exchange(ref _pendingInitialPrompt, null);
        HasMultiAgentHistory = false;
        PersistMultiAgentTimeline = false;

        Bridge.ResetTimeline();
        ClearQueue();
        RunOnUi(() =>
        {
            State.Composer.ClearQuotes();
            State.ClearEditingTurnState(restoreDraft: false);
            State.ErrorBanner = null;
        });

        if (!string.IsNullOrWhiteSpace(AppDataDirectory))
        {
            try
            {
                File.Delete(AwMultiAgentTimelineLoader.MemoryPathFor(AppDataDirectory, ItemId));
                var path = AwMultiAgentTimelineLoader.FilePathFor(AppDataDirectory, ItemId);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        try
        {
            await StartAsync(resumeSessionId: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Non-fatal: the timeline and resume id are already cleared; user can send a prompt or reconnect.
        }
    }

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
        tabView.OnSend = payload => _ = SendPromptFromComposerAsync(payload);
        tabView.OnEditTurnSubmitted = (messageId, payload) => _ = SendEditedTurnAsync(messageId, payload);
        tabView.OnEnqueuePrompt = payload => EnqueuePrompt(payload);
        tabView.OnSendQueuedNow = item =>
        {
            if (item is not null)
            {
                _ = SendQueuedNowAsync(item.Id);
            }
        };
        tabView.OnResumeQueue = () => _ = ResumeQueueAsync();
        tabView.OnClearQueue = ClearQueue;
        tabView.OnRemoveQueuedItem = id => RemoveQueuedPrompt(id);
        tabView.OnStop = () => _ = CancelTurnAsync();
        tabView.OnDismissBackgroundActivity = id => DismissBackgroundActivity(id);
        tabView.OnDismissShell = id => DismissBackgroundShell(id);
        tabView.OnClearBackgroundActivities = ClearBackgroundActivities;
        tabView.OnReconnect = () => _ = RefreshModelsAsync();
        tabView.OnPromptSuggestionsGlobalChanged = SetGlobalPromptSuggestions;
        tabView.OnPromptSuggestionsAgentModeChanged = SetAgentPromptSuggestionsMode;
    }

    private async Task SendPromptFromComposerAsync(AwComposerSendPayload payload)
    {
        if (_disposed || payload is null || (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0))
        {
            return;
        }

        if (IsBusy || IsInitialPromptPendingOrDispatching)
        {
            EnqueuePrompt(payload);
            return;
        }

        try
        {
            await SendPromptAsync(payload).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // SendPromptAsync records errors and restores the draft on pre-write failure.
        }
    }

    Task<bool> ICollabSessionBridge.DeliverCollabPromptAsync(
        string promptText,
        string? threadId,
        string? taskId,
        CancellationToken cancellationToken) =>
        DeliverCollabPromptInternalAsync(promptText, new CollabTurnRef(threadId, taskId), cancellationToken);

    Task<bool> ICollabSessionBridge.DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken) =>
        request.RequireIdle
            ? DeliverCollabPromptWhenIdleAsync(request, cancellationToken)
            : request.ShouldCommit is { } shouldCommit && !shouldCommit()
                ? Task.FromResult(false)
                : DeliverCollabPromptInternalAsync(request.PromptText, request.Turn, cancellationToken);

    Task ICollabSessionBridge.CancelActiveTurnAsync() => CancelTurnAsync();

    public string ReadRecentSummary(int maxTurns = 5) => ReadSummary(maxTurns, null);

    string ICollabSessionBridge.ReadSession(int maxTurns, int maxChars) => ReadSummary(maxTurns * 2, maxChars);

    private string ReadSummary(int messageCount, int? maxChars)
    {
        if (_disposed || messageCount <= 0)
        {
            return string.Empty;
        }

        List<AwTimelineMessageItem>? snapshot = null;
        if (_dispatcher is not null && !_dispatcher.CheckAccess() && !_dispatcher.IsShutDown)
        {
            try
            {
                RunOnUi(() => snapshot = SnapshotRecentMessages(messageCount));
            }
            catch (OperationCanceledException)
            {
                return string.Empty;
            }
        }
        else
        {
            snapshot = SnapshotRecentMessages(messageCount);
        }

        if (snapshot is null || snapshot.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = snapshot.Count - 1; i >= 0; i--)
        {
            var msg = snapshot[i];
            var text = msg.EffectiveSearchableText.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var preview = maxChars is int limit
                ? ICollabSessionBridge.LimitMessage(text, limit)
                : text.Length > 200 ? text[..200] + "…" : text;
            sb.Append('[').Append(msg.Kind).Append("] ").Append(preview).Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    private List<AwTimelineMessageItem> SnapshotRecentMessages(int maxTurns)
    {
        var results = new List<AwTimelineMessageItem>(Math.Min(maxTurns, 16));
        try
        {
            for (var i = State.Messages.Count - 1; i >= 0 && results.Count < maxTurns; i--)
            {
                if (i >= State.Messages.Count)
                {
                    continue;
                }

                var msg = State.Messages[i];
                if (msg is null || msg.Kind is not (AwTimelineItemKind.User or AwTimelineItemKind.Assistant))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(msg.EffectiveSearchableText))
                {
                    continue;
                }

                results.Add(msg);
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            // Return whatever consistent tail items were captured before a concurrent mutation.
        }

        return results;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pluginSessionEndedNotified, 1, 0) == 0)
        {
            PluginHost?.Agents.NotifySessionEnded(ItemId, State.AgentId, "closed");
        }

        _disposed = true;
        RemoteMirrorDetached?.Invoke(this, EventArgs.Empty);
        State.Composer.PropertyChanged -= HandleComposerPropertyChanged;
        State.HostVisibilityChanged -= HandleHostVisibilityChanged;
        _settings?.Changed -= HandleSettingsChanged;

        Bridge.TitleUpdated -= HandleBridgeTitleUpdated;
        Bridge.CustomConfigOptionChanged -= HandleBridgeCustomConfigOptionChanged;
        Bridge.OnActivityChanged = null;
        Bridge.OnTurnCancelledActivity = null;
        Bridge.OnSessionClosedActivity = null;
        Bridge.OnBackgroundWorkLost = null;
        State.ActivityTray.PropertyChanged -= HandleActivityTrayPropertyChanged;
        try
        {
            await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        _collabBridge?.UnregisterSession(ItemId);
        OnCollabSessionDisposed?.Invoke(ItemId);
        if (IsBusy || Bridge.HasPendingApprovals)
        {
            using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                await CancelTurnAsync(cancelCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        Bridge.Telemetry?.Remove();
        if (_activityService is not null)
        {
            PostOnUi(() => _activityService.ReportExit(ItemId));
        }

        _lifetimeCts.Dispose();
        _idleGate.Dispose();
        Bridge.Dispose();
    }

    private async Task<bool> DeliverCollabPromptInternalAsync(string promptText, CollabTurnRef? turnRef, CancellationToken cancellationToken)
    {
        // A session suspended for being idle still takes messages: sending the prompt reconnects it.
        if (_disposed || (!IsConnected && !IsIdleSuspended))
        {
            return false;
        }

        // The sending session is told the delivery failed; queueing it here would run it later without that session knowing.
        var decision = CheckTurnBudget(isBackground: true);
        if (!decision.Allowed)
        {
            RunOnUi(() => State.ErrorBanner = AwUsageBudgetText.Reason(decision));
            return false;
        }

        // Starting a turn over a running or still-settling ACP v2 turn would take over its busy state and stop button,
        // or fail with AcpPriorTurnNotIdleException (#484). Queue it so it runs once the agent returns to idle.
        if (Interlocked.CompareExchange(ref _collabDeliveryInFlight, 1, 0) != 0)
        {
            return TryQueueCollabPrompt(promptText, turnRef);
        }

        if (IsBusy || IsAwaitingIdle)
        {
            Volatile.Write(ref _collabDeliveryInFlight, 0);
            return TryQueueCollabPrompt(promptText, turnRef);
        }

        try
        {
            await SendPromptCoreAsync(promptText, attachments: null, mentions: null, quotes: null, decision.OverrideModelId, cancellationToken, turnRef)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            Volatile.Write(ref _collabDeliveryInFlight, 0);
            var hasReadyQueued = false;
            RunOnUi(() => hasReadyQueued = !_disposed && !State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0);
            if (hasReadyQueued)
            {
                ScheduleQueueDrainIfReady();
            }
            else if (!_disposed && !IsBusy)
            {
                NotifyCollabIdleWhenReady();
            }
        }
    }

    /// <summary>
    /// Sends the prompt only if a turn can start right now, and refuses it without a trace in the chat otherwise. The
    /// caller keeps the prompt and tries again, so it is not queued here: the queue does not survive a restart.
    /// </summary>
    private async Task<bool> DeliverCollabPromptWhenIdleAsync(CollabDeliveryRequest request, CancellationToken cancellationToken)
    {
        if (_disposed || (!IsConnected && !IsIdleSuspended))
        {
            return false;
        }

        var decision = CheckTurnBudget(isBackground: true);
        if (!decision.Allowed || Interlocked.CompareExchange(ref _collabDeliveryInFlight, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            // The sender waits for this session, so a session suspended for being idle has to wake up for it.
            if (IsIdleSuspended)
            {
                await ResumeFromIdleAsync(cancellationToken).ConfigureAwait(false);
            }

            if (IsConnected && !IsBusy)
            {
                await EnsurePendingModelAppliedAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_disposed || !IsConnected || IsBusy || IsAwaitingIdle || request.ShouldCommit?.Invoke() == false)
            {
                return false;
            }

            await SendPromptCoreAsync(
                    request.PromptText,
                    attachments: null,
                    mentions: null,
                    quotes: null,
                    decision.OverrideModelId,
                    cancellationToken,
                    request.IsInternalWakeup ? null : request.Turn)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            Volatile.Write(ref _collabDeliveryInFlight, 0);
            var hasReadyQueued = false;
            RunOnUi(() => hasReadyQueued = !_disposed && !State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0);
            if (hasReadyQueued)
            {
                ScheduleQueueDrainIfReady();
            }
            else if (!_disposed && !IsBusy)
            {
                NotifyCollabIdleWhenReady();
            }
        }
    }

    private void NotifyCollabIdleWhenReady()
    {
        if (OnCollabSessionIdle is not { } callback)
        {
            return;
        }

        if (IsAwaitingIdle && _transport is { } settlingTransport)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await settlingTransport.WaitForIdleAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }

                if (!_disposed && !IsBusy && Volatile.Read(ref _collabDeliveryInFlight) == 0)
                {
                    callback(ItemId);
                }
            }, CancellationToken.None);
            return;
        }

        callback(ItemId);
    }

    /// <summary>
    /// Queues a peer's prompt behind the running turn. A queue the user paused refuses it, because nothing says when
    /// the prompt would run.
    /// </summary>
    private bool TryQueueCollabPrompt(string promptText, CollabTurnRef? turnRef = null)
    {
        var queued = false;
        RunOnUi(() =>
        {
            if (_disposed || State.QueuedPrompts.IsQueuePaused)
            {
                return;
            }

            var enqueued = State.EnqueuePrompt(new AwComposerSendPayload(
                Text: promptText,
                Attachments: [],
                ModeId: State.Composer.SelectedModeId,
                CustomAgentId: State.Composer.SelectedCustomAgentId,
                ModelId: State.Composer.SelectedModelId,
                PermissionId: State.Composer.SelectedPermissionId,
                EffortIndex: State.Composer.SelectedEffortIndex,
                FastMode: State.Composer.FastMode,
                ThinkingEnabled: State.Composer.ThinkingEnabled,
                KeepsDraft: true));
            if (turnRef is not null)
            {
                _queuedCollabTurnRefs[enqueued.Id] = turnRef;
            }

            queued = true;
        });

        // The turn may have ended meanwhile. A delivery that is still starting drains the queue when it is done.
        if (queued && Volatile.Read(ref _collabDeliveryInFlight) == 0)
        {
            ScheduleQueueDrainIfReady();
        }

        return queued;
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

    private void UpdateAgentMetadataOnUi(string agentId, string? requestedModelId = null)
    {
        var def = _catalog?.Find(agentId);
        var resolvedId = def?.Id ?? agentId;
        var resolvedName = def?.Name ?? resolvedId;

        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.AgentId = resolvedId;
                State.AgentName = resolvedName;
                if (def is not null)
                {
                    State.AcpProtocolBadgeText = def.SupportsAcp ? "ACP" : "CLI";
                    State.SourceLabel = def.OriginName ?? (def.IsCustom ? "Custom" : "Built-in");
                    State.Composer.SetSupportedPermissions(def.GuiPermissionModes());
                }

                State.Composer.EnginePicker.SelectedEngineId = resolvedId;

                if (State.Composer.EnginePicker.Engines.Count == 0)
                {
                    State.Composer.EnginePicker.Engines.Add(new AwEngineTabItem(
                        Id: resolvedId,
                        Name: resolvedName,
                        AgentId: resolvedId,
                        IsRunning: true));
                }

                if (!string.IsNullOrWhiteSpace(requestedModelId))
                {
                    var activeBackendRef = LaunchedBackendRef ?? ConfiguredBackendRef ?? State.Composer.RunningBackendRef;
                    var normalizedRequested = AgentBackendRefs.NormalizeModelForBackend(requestedModelId, activeBackendRef);
                    var matched = State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                            string.Equals(m.EngineId, resolvedId, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(m.Id, requestedModelId, StringComparison.OrdinalIgnoreCase))
                        ?? (!string.IsNullOrWhiteSpace(normalizedRequested)
                            && !string.Equals(normalizedRequested, requestedModelId, StringComparison.OrdinalIgnoreCase)
                            ? State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                                string.Equals(m.EngineId, resolvedId, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(m.Id, normalizedRequested, StringComparison.OrdinalIgnoreCase))
                            : null);
                    var effectiveModelId = matched?.Id ?? normalizedRequested ?? requestedModelId;
                    State.Composer.SelectedModelId = effectiveModelId;
                    State.Composer.SelectedModelLabel = matched?.Label ?? effectiveModelId;
                    State.Composer.SelectedModelIconKey = matched?.ModelIconKey
                        ?? ModelIcons.KeyFor(effectiveModelId)
                        ?? resolvedId;
                    State.Composer.EnginePicker.SelectModel(effectiveModelId, resolvedId);
                    if (string.Equals(State.Composer.EnginePicker.SelectedEngineId, resolvedId, StringComparison.OrdinalIgnoreCase))
                    {
                        State.Composer.EnginePicker.PreviewEffortModelLabel = State.Composer.SelectedModelLabel;
                        State.Composer.EnginePicker.PreviewEffortModelIconKey = State.Composer.SelectedModelIconKey;
                    }
                    State.Composer.ShowModelSelector = true;
                }
                else
                {
                    State.Composer.SelectedModelIconKey = ModelIcons.KeyFor(State.Composer.SelectedModelId)
                        ?? resolvedId;
                }
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });

        SyncPromptSuggestionSettingsToComposer();
    }

    private void HandleBridgeTitleUpdated(object? sender, string title) =>
        SessionTitleUpdated?.Invoke(this, title);

    private void HandleBridgeCustomConfigOptionChanged(object? sender, AwCustomConfigOption option)
    {
        if (_disposed || _syncingComposerFromController || Bridge.IsSyncingComposer || !IsConnected)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(option.Id))
        {
            return;
        }

        var configId = option.Id;
        if (option.IsBoolean)
        {
            var boolValue = option.BoolValue;
            _ = ForwardSafelyAsync(() =>
                _transport is { IsConnected: true } t
                    ? t.SetBooleanConfigOptionAsync(configId, boolValue, _lifetimeCts.Token)
                    : Task.CompletedTask);
        }
        else if (!string.IsNullOrWhiteSpace(option.SelectedChoiceId))
        {
            var choiceValue = option.SelectedChoiceId;
            _ = ForwardSafelyAsync(() =>
                _transport is { IsConnected: true } t
                    ? t.SetConfigOptionAsync(configId, choiceValue, _lifetimeCts.Token)
                    : Task.CompletedTask);
        }
    }

    private void HandleComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || _syncingComposerFromController || Bridge.IsSyncingComposer)
        {
            return;
        }

        if (e.PropertyName == nameof(AwComposerState.SelectedModelId))
        {
            if (State.Composer.IsSuppressingModelTransportSync)
            {
                return;
            }

            var modelId = State.Composer.SelectedModelId;
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                var normalized = modelId.Trim();
                ConfiguredInitialModelId = normalized;
                ModelChanged?.Invoke(this, normalized);
                if (IsConnected)
                {
                    ScheduleModelSwitch(normalized, allowReconnectOnCustomModel: !IsBusy);
                }
                else
                {
                    lock (_modelSyncGate)
                    {
                        _pendingModelId = normalized;
                    }
                }
            }

            return;
        }

        if (e.PropertyName == nameof(AwComposerState.SelectedPermissionId))
        {
            var permId = State.Composer.SelectedPermissionId;
            if (!string.IsNullOrWhiteSpace(permId))
            {
                var normalized = NormalizePermissionMode(permId);
                ConfiguredInitialPermissionId = normalized;
                PermissionChanged?.Invoke(this, normalized);
                if (IsConnected)
                {
                    _ = ForwardSafelyAsync(() => ForwardPermissionToTransportAsync(permId, _lifetimeCts.Token));
                }
            }

            return;
        }

        if (!IsConnected)
        {
            return;
        }

        switch (e.PropertyName)
        {

            case nameof(AwComposerState.SelectedModeId):
                var modeId = State.Composer.SelectedModeId;
                if (!string.IsNullOrWhiteSpace(modeId))
                {
                    _ = ForwardSafelyAsync(() =>
                    {
                        var transport = _transport;
                        if (transport is not { IsConnected: true })
                        {
                            return Task.CompletedTask;
                        }

                        return !string.IsNullOrWhiteSpace(Bridge.ModeConfigId)
                            ? transport.SetConfigOptionAsync(Bridge.ModeConfigId, modeId, _lifetimeCts.Token)
                            : transport.SetModeAsync(modeId, _lifetimeCts.Token);
                    });
                }

                break;

            case nameof(AwComposerState.SelectedEffortIndex):
                if (!string.IsNullOrWhiteSpace(Bridge.EffortConfigId)
                    && ResolveSelectedEffortWireValue() is { Length: > 0 } effortValue)
                {
                    var configId = Bridge.EffortConfigId;
                    _ = ForwardSafelyAsync(() =>
                        _transport is { IsConnected: true } t
                            ? t.SetConfigOptionAsync(configId, effortValue, _lifetimeCts.Token)
                            : Task.CompletedTask);
                }

                break;

            case nameof(AwComposerState.FastMode):
                if (!string.IsNullOrWhiteSpace(Bridge.FastConfigId))
                {
                    var fastConfigId = Bridge.FastConfigId;
                    var isFast = State.Composer.FastMode;
                    _ = ForwardSafelyAsync(() =>
                    {
                        if (_transport is not { IsConnected: true } t)
                        {
                            return Task.CompletedTask;
                        }

                        return Bridge.FastConfigIsBoolean
                            ? t.SetBooleanConfigOptionAsync(fastConfigId, isFast, _lifetimeCts.Token)
                            : t.SetConfigOptionAsync(fastConfigId, isFast ? "true" : "false", _lifetimeCts.Token);
                    });
                }

                break;

            case nameof(AwComposerState.ThinkingEnabled):
                if (!string.IsNullOrWhiteSpace(Bridge.ThinkingConfigId))
                {
                    var thinkingConfigId = Bridge.ThinkingConfigId;
                    var thinking = State.Composer.ThinkingEnabled;
                    _ = ForwardSafelyAsync(() =>
                        _transport is { IsConnected: true } t
                            ? t.SetBooleanConfigOptionAsync(thinkingConfigId, thinking, _lifetimeCts.Token)
                            : Task.CompletedTask);
                }

                break;
        }
    }

    /// <summary>Returns false when the agent has a native mode for the level but does not offer it in this session.</summary>
    private async Task<bool> ForwardPermissionToTransportAsync(
        string permissionId,
        CancellationToken cancellationToken,
        bool requireVerifiedEnforcement = false)
    {
        if (_transport is not { IsConnected: true } transport)
        {
            return !requireVerifiedEnforcement;
        }

        var normalized = NormalizePermissionMode(permissionId);
        var def = _catalog?.Find(State.AgentId);
        var permMap = def?.Acp?.PermissionModes;
        string? mappedWireValue = null;
        if (permMap is { Count: > 0 }
            && permMap.TryGetValue(normalized, out var wire)
            && !string.IsNullOrWhiteSpace(wire))
        {
            mappedWireValue = wire;
        }
        else if (permMap is null || permMap.Count == 0)
        {
            mappedWireValue = permissionId;
        }
        else if ((((string.Equals(normalized, PermissionModes.Full, StringComparison.OrdinalIgnoreCase)
                    && def.SupportsClientSideFull())
                || string.Equals(normalized, PermissionModes.DontAsk, StringComparison.OrdinalIgnoreCase))
            && permMap.TryGetValue(PermissionModes.Default, out var nativeDefault)
            && !string.IsNullOrWhiteSpace(nativeDefault))
            || (string.Equals(normalized, PermissionModes.Plan, StringComparison.OrdinalIgnoreCase)
                && permMap.TryGetValue(PermissionModes.Default, out nativeDefault)
                && !string.IsNullOrWhiteSpace(nativeDefault)
                && nativeDefault.Contains("read-only", StringComparison.OrdinalIgnoreCase)))
        {
            // Client-side Full/DontAsk handle prompts in Octopus while moving the adapter off non-default modes (e.g. plan/accept-edits).
            var reportedMode = GetReportedNativePermissionMode(transport);
            if (!string.IsNullOrWhiteSpace(reportedMode)
                && string.Equals(reportedMode, nativeDefault, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            mappedWireValue = nativeDefault;
        }

        if (string.IsNullOrWhiteSpace(mappedWireValue))
        {
            return !requireVerifiedEnforcement;
        }

        if (!string.IsNullOrWhiteSpace(Bridge.PermissionConfigId))
        {
            await transport.SetConfigOptionAsync(Bridge.PermissionConfigId, mappedWireValue, cancellationToken).ConfigureAwait(false);
            if (requireVerifiedEnforcement
                && GetReportedNativePermissionMode(transport) is { Length: > 0 } afterConfigMode
                && !string.Equals(afterConfigMode, mappedWireValue, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        if (OffersMode(transport, mappedWireValue, StringComparison.OrdinalIgnoreCase))
        {
            await transport.SetModeAsync(mappedWireValue, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (OffersMode(transport, permissionId, StringComparison.Ordinal))
        {
            await transport.SetModeAsync(permissionId, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (requireVerifiedEnforcement)
        {
            return false;
        }

        return permMap is not { Count: > 0 } || string.IsNullOrWhiteSpace(GetReportedNativePermissionMode(transport));
    }

    /// <summary>ACP v2 sessions have no <c>modes</c>; they list the modes only as a config option (#475).</summary>
    private static AcpSessionConfigOption? FindModeOption(IAwAgentTransport transport) =>
        transport.ConfigOptions.FirstOrDefault(static c =>
            string.Equals(c.Category, "mode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Id, "mode", StringComparison.OrdinalIgnoreCase));

    private static bool OffersMode(IAwAgentTransport transport, string modeId, StringComparison comparison) =>
        transport.Modes?.AvailableModes.Any(m => string.Equals(m.Id, modeId, comparison)) == true
        || FindModeOption(transport)?.Options.Any(o => string.Equals(o.Value, modeId, comparison)) == true;

    private string? GetReportedNativePermissionMode(IAwAgentTransport transport)
    {
        if (!string.IsNullOrWhiteSpace(Bridge.PermissionConfigId))
        {
            var opt = transport.ConfigOptions.FirstOrDefault(c =>
                string.Equals(c.Id, Bridge.PermissionConfigId, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(opt?.CurrentValue))
            {
                return opt.CurrentValue;
            }

            return Bridge.GetReportedNativePermissionMode();
        }

        if (!string.IsNullOrWhiteSpace(transport.Modes?.CurrentModeId))
        {
            return transport.Modes.CurrentModeId;
        }

        return FindModeOption(transport)?.CurrentValue is { Length: > 0 } currentMode
            ? currentMode
            : Bridge.GetReportedNativePermissionMode();
    }

    private async Task ForwardSafelyAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AcpRpcException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
    }

    private void ScheduleModelSwitch(string modelId, bool allowReconnectOnCustomModel)
    {
        Task switchTask;
        lock (_modelSyncGate)
        {
            _pendingModelId = modelId;
            switchTask = ApplyModelToTransportCoreAsync(
                modelId,
                allowReconnectOnCustomModel,
                throwOnFailure: false,
                _lifetimeCts.Token);
            _inFlightModelSwitchTask = switchTask;
        }

        _ = switchTask;
    }

    private async Task EnsurePendingModelAppliedAsync(CancellationToken cancellationToken)
    {
        if (_disposed || !IsConnected)
        {
            return;
        }

        Task? inFlight;
        lock (_modelSyncGate)
        {
            inFlight = _inFlightModelSwitchTask;
        }

        if (inFlight is { IsCompleted: false })
        {
            try
            {
                await inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }

        if (_disposed || !IsConnected)
        {
            return;
        }

        string? targetModelId = null;
        lock (_modelSyncGate)
        {
            if (!string.IsNullOrWhiteSpace(_pendingModelId))
            {
                targetModelId = _pendingModelId;
            }
        }

        if (string.IsNullOrWhiteSpace(targetModelId))
        {
            return;
        }

        await ApplyModelToTransportCoreAsync(
            targetModelId,
            allowReconnectOnCustomModel: true,
            throwOnFailure: false,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyModelToTransportCoreAsync(
        string modelId,
        bool allowReconnectOnCustomModel,
        bool throwOnFailure,
        CancellationToken cancellationToken)
    {
        var transport = _transport;
        if (_disposed || transport is not { IsConnected: true })
        {
            return;
        }

        var transportModelId = ApplyModelPrefixIfNeeded(modelId, ModelPrefix) ?? modelId;
        var succeeded = false;
        var rejectedByAdapter = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(Bridge.ModelConfigId))
            {
                await transport.SetConfigOptionAsync(Bridge.ModelConfigId, transportModelId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transport.SetModelAsync(transportModelId, cancellationToken).ConfigureAwait(false);
            }

            rejectedByAdapter = WasModelSwitchRejectedByAdapter(transport, transportModelId);
            succeeded = !rejectedByAdapter;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AcpRpcException)
        {
            rejectedByAdapter = true;
            if (throwOnFailure && !(allowReconnectOnCustomModel && SupportsReconnectOnCustomModelSwitch() && !_reconnectingForCustomModel))
            {
                throw;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            if (throwOnFailure)
            {
                throw;
            }

            return;
        }

        if (rejectedByAdapter
            && allowReconnectOnCustomModel
            && SupportsReconnectOnCustomModelSwitch()
            && !_reconnectingForCustomModel)
        {
            await ReconnectForCustomModelAsync(modelId, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (succeeded)
        {
            lock (_modelSyncGate)
            {
                _confirmedTransportModelId = transportModelId;
                if (string.Equals(_pendingModelId, modelId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_pendingModelId, transportModelId, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingModelId = null;
                }
            }

            SyncSelectedModelOnUi(transportModelId);
            SyncPromptSuggestionSettingsToComposer();
        }
    }

    private async Task ReconnectForCustomModelAsync(string modelId, CancellationToken cancellationToken)
    {
        if (_disposed || _reconnectingForCustomModel)
        {
            return;
        }

        _reconnectingForCustomModel = true;
        try
        {
            SyncSelectedModelOnUi(modelId);
            var resumeId = SessionId ?? ConfiguredResumeSessionId;
            await StartCoreAsync(
                resumeId,
                cancellationToken,
                preserveExistingTimeline: State.Messages.Count > 0).ConfigureAwait(false);

            var confirmedTransportModel = ApplyModelPrefixIfNeeded(modelId, ModelPrefix) ?? modelId;
            lock (_modelSyncGate)
            {
                _confirmedTransportModelId = confirmedTransportModel;
                if (string.Equals(_pendingModelId, modelId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_pendingModelId, confirmedTransportModel, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingModelId = null;
                }
            }

            SyncSelectedModelOnUi(modelId);
            SyncPromptSuggestionSettingsToComposer();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
        finally
        {
            _reconnectingForCustomModel = false;
        }
    }

    private void SyncSelectedModelOnUi(string modelId)
    {
        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                var activeBackendRef = LaunchedBackendRef ?? ConfiguredBackendRef ?? State.Composer.RunningBackendRef;
                var normalizedModelId = AgentBackendRefs.NormalizeModelForBackend(modelId, activeBackendRef);
                var matched = State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                        string.Equals(m.EngineId, State.AgentId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase))
                    ?? (!string.IsNullOrWhiteSpace(normalizedModelId)
                        && !string.Equals(normalizedModelId, modelId, StringComparison.OrdinalIgnoreCase)
                        ? State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                            string.Equals(m.EngineId, State.AgentId, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(m.Id, normalizedModelId, StringComparison.OrdinalIgnoreCase))
                        : null)
                    ?? State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                        string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
                var effectiveModelId = matched?.Id ?? normalizedModelId ?? modelId;
                State.Composer.EnginePicker.SelectModel(effectiveModelId, State.AgentId);
                State.Composer.SelectedModelId = effectiveModelId;
                State.Composer.SelectedModelLabel = matched?.Label ?? effectiveModelId;
                State.Composer.SelectedModelIconKey = matched?.ModelIconKey
                    ?? ModelIcons.KeyFor(effectiveModelId)
                    ?? State.AgentId;
                if (string.Equals(State.Composer.EnginePicker.SelectedEngineId, State.AgentId, StringComparison.OrdinalIgnoreCase))
                {
                    State.Composer.EnginePicker.PreviewEffortModelLabel = State.Composer.SelectedModelLabel;
                    State.Composer.EnginePicker.PreviewEffortModelIconKey = State.Composer.SelectedModelIconKey;
                }
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });
    }

    private static string? ApplyModelPrefixIfNeeded(string? modelId, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        if (string.IsNullOrWhiteSpace(prefix)
            || trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return prefix + trimmed;
    }

    private async Task ApplyInitialLaunchPreferencesAsync(
        IAwAgentTransport transport,
        AcpSessionStartResult started,
        string? rawInitialModelId,
        string? effectiveInitialModelId,
        bool preserveCustomModel,
        string? explicitInitialEffortId,
        bool? explicitInitialFastMode,
        string? explicitInitialPermissionId,
        CancellationToken cancellationToken)
    {
        if (_disposed || !transport.IsConnected)
        {
            return;
        }

        // 1. Model: enforce the requested launch/profile/custom model whenever the ACP adapter started on a
        // different default (e.g. codex-acp starting on the first catalog entry instead of the user's model).
        if (!string.IsNullOrWhiteSpace(effectiveInitialModelId))
        {
            var reported = GetTransportReportedModelId(transport, started);
            var advertisedMatch = ResolveAdvertisedModelId(transport, started, effectiveInitialModelId, rawInitialModelId);
            var targetModel = advertisedMatch ?? (preserveCustomModel ? effectiveInitialModelId : null);
            if (!string.IsNullOrWhiteSpace(targetModel)
                && !string.Equals(reported, targetModel, StringComparison.OrdinalIgnoreCase))
            {
                await ApplyModelToTransportCoreAsync(
                    targetModel,
                    allowReconnectOnCustomModel: false,
                    throwOnFailure: false,
                    cancellationToken).ConfigureAwait(false);
            }

            if (preserveCustomModel
                && !string.IsNullOrWhiteSpace(rawInitialModelId)
                && !string.Equals(State.Composer.SelectedModelId, rawInitialModelId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(State.Composer.SelectedModelId, effectiveInitialModelId, StringComparison.OrdinalIgnoreCase))
            {
                SyncSelectedModelOnUi(rawInitialModelId);
            }
        }

        // 2. Effort: apply explicit launch/profile effort if the session started on a different default.
        if (!string.IsNullOrWhiteSpace(explicitInitialEffortId)
            && !string.IsNullOrWhiteSpace(Bridge.EffortConfigId)
            && Bridge.EffortOptionValues.Count > 0)
        {
            var targetIdx = -1;
            for (var i = 0; i < Bridge.EffortOptionValues.Count; i++)
            {
                if (string.Equals(Bridge.EffortOptionValues[i], explicitInitialEffortId, StringComparison.OrdinalIgnoreCase))
                {
                    targetIdx = i;
                    break;
                }
            }

            if (targetIdx >= 0 && targetIdx != State.Composer.SelectedEffortIndex)
            {
                var wireEffort = Bridge.EffortOptionValues[targetIdx];
                try
                {
                    await transport.SetConfigOptionAsync(Bridge.EffortConfigId, wireEffort, cancellationToken).ConfigureAwait(false);
                    RunOnUi(() =>
                    {
                        _syncingComposerFromController = true;
                        try
                        {
                            State.Composer.SelectedEffortIndex = targetIdx;
                            State.Composer.EnginePicker.EffortIndex = targetIdx;
                        }
                        finally
                        {
                            _syncingComposerFromController = false;
                        }
                    });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is AcpRpcException or ObjectDisposedException or InvalidOperationException or IOException)
                {
                }
            }
        }

        // 3. Fast mode: apply explicit launch/profile fast mode preference.
        if (explicitInitialFastMode is { } targetFast
            && !string.IsNullOrWhiteSpace(Bridge.FastConfigId)
            && State.Composer.FastMode != targetFast)
        {
            try
            {
                if (Bridge.FastConfigIsBoolean)
                {
                    await transport.SetBooleanConfigOptionAsync(Bridge.FastConfigId, targetFast, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await transport.SetConfigOptionAsync(Bridge.FastConfigId, targetFast ? "true" : "false", cancellationToken).ConfigureAwait(false);
                }

                RunOnUi(() =>
                {
                    _syncingComposerFromController = true;
                    try
                    {
                        State.Composer.FastMode = targetFast;
                        State.Composer.EnginePicker.FastMode = targetFast;
                    }
                    finally
                    {
                        _syncingComposerFromController = false;
                    }
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is AcpRpcException or ObjectDisposedException or InvalidOperationException or IOException)
            {
            }
        }

        // 4. Permission: apply explicit launch/profile/default permission mode if the adapter started on a different mode.
        if (!string.IsNullOrWhiteSpace(explicitInitialPermissionId))
        {
            var targetPerm = NormalizePermissionMode(explicitInitialPermissionId);
            var currentPerm = NormalizePermissionMode(State.Composer.SelectedPermissionId);
            var permMap = _catalog?.Find(State.AgentId)?.Acp?.PermissionModes;
            var targetMode = permMap?.GetValueOrDefault(targetPerm);
            var reportedMode = GetReportedNativePermissionMode(transport);
            // The composer starts on the target level and keeps it when the agent reports a mode Octopus cannot map, so
            // the composer alone does not show that the agent runs on something else.
            var runsOnOtherMode = !string.IsNullOrWhiteSpace(targetMode)
                && !string.IsNullOrWhiteSpace(reportedMode)
                && !string.Equals(targetMode, reportedMode, StringComparison.OrdinalIgnoreCase);
            var requireReadOnlyMode = string.Equals(CollabIsolation, "read_only", StringComparison.OrdinalIgnoreCase)
                && string.Equals(targetPerm, PermissionModes.Plan, StringComparison.OrdinalIgnoreCase);
            if (requireReadOnlyMode)
            {
                var supportsEnforcedPlan = permMap is { Count: > 0 }
                    && (permMap.ContainsKey(PermissionModes.Plan)
                        || (permMap.TryGetValue(PermissionModes.Default, out var defaultWire)
                            && defaultWire.Contains("read-only", StringComparison.OrdinalIgnoreCase)));
                if (!supportsEnforcedPlan)
                {
                    await DisposeTransportAsync().ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"Agent '{State.AgentId}' does not advertise a read-only or plan ACP permission mode required for read_only collaboration.");
                }
            }

            if (requireReadOnlyMode || runsOnOtherMode || !string.Equals(targetPerm, currentPerm, StringComparison.OrdinalIgnoreCase))
            {
                var uiPerm = ToUiPermissionId(targetPerm);
                string? failure = null;
                try
                {
                    if (!await ForwardPermissionToTransportAsync(uiPerm, cancellationToken, requireVerifiedEnforcement: requireReadOnlyMode).ConfigureAwait(false))
                    {
                        failure = "the agent does not offer it in this session";
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is AcpRpcException or ObjectDisposedException or InvalidOperationException or IOException)
                {
                    failure = ex.Message;
                }

                // Octopus enforces Don't Ask itself by rejecting the requests, so it holds whatever mode the agent runs in.
                if (failure is not null && requireReadOnlyMode)
                {
                    // Tear down the connected transport so no subsequent prompt can reuse a write-enabled session.
                    await DisposeTransportAsync().ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"Adapter rejected required read-only/plan permission mode for read_only collaboration session: {failure}.");
                }

                if (failure is not null && runsOnOtherMode && targetPerm != PermissionModes.DontAsk)
                {
                    // Show what the agent really runs on, not the level it refused.
                    var reportedPerm = permMap!
                        .FirstOrDefault(kv => string.Equals(kv.Value, reportedMode, StringComparison.OrdinalIgnoreCase)).Key;
                    uiPerm = ToUiPermissionId(reportedPerm);
                    RunOnUi(() => State.AppendDiagnosticLine(
                        $"Permission level '{targetPerm}' was not applied: {failure}. The agent runs in mode '{reportedMode}'."));
                }

                RunOnUi(() =>
                {
                    _syncingComposerFromController = true;
                    try
                    {
                        State.Composer.SelectPermission(uiPerm);
                    }
                    finally
                    {
                        _syncingComposerFromController = false;
                    }
                });
            }
        }
    }

    private string? ResolveAdvertisedModelId(
        IAwAgentTransport transport,
        AcpSessionStartResult started,
        string effectiveModelId,
        string? unprefixedModelId)
    {
        var configOptions = started.ConfigOptions.Count > 0 ? started.ConfigOptions : transport.ConfigOptions;
        var modelOpt = !string.IsNullOrWhiteSpace(Bridge.ModelConfigId)
            ? configOptions.FirstOrDefault(c => string.Equals(c.Id, Bridge.ModelConfigId, StringComparison.OrdinalIgnoreCase))
            : configOptions.FirstOrDefault(c =>
                string.Equals(c.Category, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Id, "model", StringComparison.OrdinalIgnoreCase));
        if (modelOpt is { Options.Count: > 0 })
        {
            foreach (var opt in modelOpt.Options)
            {
                if (string.Equals(opt.Value, effectiveModelId, StringComparison.OrdinalIgnoreCase))
                {
                    return opt.Value;
                }
            }

            if (!string.IsNullOrWhiteSpace(unprefixedModelId))
            {
                foreach (var opt in modelOpt.Options)
                {
                    if (string.Equals(opt.Value, unprefixedModelId, StringComparison.OrdinalIgnoreCase))
                    {
                        return opt.Value;
                    }
                }
            }

            var definition = _catalog?.Find(State.AgentId);
            var dialect = AcpDialectRegistry.Shared.Resolve(definition?.Acp?.Dialect);
            var resolved = dialect.ResolveModelConfigValue(effectiveModelId, modelOpt.Options);
            if (!string.IsNullOrWhiteSpace(resolved)
                && modelOpt.Options.Any(o => string.Equals(o.Value, resolved, StringComparison.OrdinalIgnoreCase)))
            {
                return resolved;
            }
        }

        var models = started.Models ?? transport.Models;
        if (models is { AvailableModels.Count: > 0 })
        {
            foreach (var model in models.AvailableModels)
            {
                if (string.Equals(model.ModelId, effectiveModelId, StringComparison.OrdinalIgnoreCase))
                {
                    return model.ModelId;
                }
            }

            if (!string.IsNullOrWhiteSpace(unprefixedModelId))
            {
                foreach (var model in models.AvailableModels)
                {
                    if (string.Equals(model.ModelId, unprefixedModelId, StringComparison.OrdinalIgnoreCase))
                    {
                        return model.ModelId;
                    }
                }
            }
        }

        return null;
    }

    private bool SupportsReconnectOnCustomModelSwitch()
    {
        var definition = _catalog?.Find(State.AgentId);
        return definition is not null
            && AcpDialectRegistry.Shared.Resolve(definition.Acp?.Dialect).ReconnectOnCustomModelSwitch;
    }

    private bool WasModelSwitchRejectedByAdapter(IAwAgentTransport transport, string requestedModelId)
    {
        var definition = _catalog?.Find(State.AgentId);
        var dialect = AcpDialectRegistry.Shared.Resolve(definition?.Acp?.Dialect);

        var modelOpt = !string.IsNullOrWhiteSpace(Bridge.ModelConfigId)
            ? transport.ConfigOptions.FirstOrDefault(c => string.Equals(c.Id, Bridge.ModelConfigId, StringComparison.OrdinalIgnoreCase))
            : transport.ConfigOptions.FirstOrDefault(c =>
                string.Equals(c.Category, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Id, "model", StringComparison.OrdinalIgnoreCase));
        if (modelOpt is not null && !string.IsNullOrWhiteSpace(modelOpt.CurrentValue))
        {
            var aliased = dialect.ChatModelIdAliases?.GetValueOrDefault(requestedModelId) ?? requestedModelId;
            var expected = dialect.ResolveModelConfigValue(aliased, modelOpt.Options) ?? aliased;
            return !string.Equals(modelOpt.CurrentValue, requestedModelId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(modelOpt.CurrentValue, expected, StringComparison.OrdinalIgnoreCase);
        }

        if (transport.Models is { CurrentModelId.Length: > 0 } models
            && models.AvailableModels.Count > 0
            && !models.AvailableModels.Any(m => string.Equals(m.ModelId, requestedModelId, StringComparison.OrdinalIgnoreCase)))
        {
            return !string.Equals(models.CurrentModelId, requestedModelId, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string? GetTransportReportedModelId(IAwAgentTransport transport, AcpSessionStartResult started)
    {
        var configOptions = started.ConfigOptions.Count > 0 ? started.ConfigOptions : transport.ConfigOptions;
        var modelOpt = configOptions.FirstOrDefault(c =>
            string.Equals(c.Category, "model", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Id, "model", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(modelOpt?.CurrentValue))
        {
            return modelOpt.CurrentValue;
        }

        var models = started.Models ?? transport.Models;
        if (!string.IsNullOrWhiteSpace(models?.CurrentModelId))
        {
            return models.CurrentModelId;
        }

        return null;
    }

    private string? ResolveSelectedEffortWireValue()
    {
        var idx = State.Composer.SelectedEffortIndex;
        if (Bridge.EffortOptionValues.Count > 0 && idx >= 0 && idx < Bridge.EffortOptionValues.Count)
        {
            return Bridge.EffortOptionValues[idx];
        }

        var catalogEfforts = _catalog?.Find(State.AgentId)?.Capabilities.Effort?.Options;
        if (catalogEfforts is { Count: > 0 } && idx >= 0 && idx < catalogEfforts.Count)
        {
            return catalogEfforts[idx].Id;
        }

        return null;
    }

    private async Task<IReadOnlyList<AgentSessionInfo>> ListLocalSessionsAsync(
        IAgentSessionService? sessionService,
        CancellationToken cancellationToken)
    {
        var definition = _catalog?.Find(State.AgentId);
        if (sessionService is not null && definition is not null && sessionService.CanRead(definition.Id))
        {
            try
            {
                var group = await sessionService.ListAsync(definition, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
                return group.Accounts.SelectMany(static a => a.Sessions).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        var home = ResolveUserHome();
        if (string.Equals(State.AgentId, AgySessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var agy = new AgySessionSource();
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment ?? AccountEnvironment, "ANTIGRAVITY_CLI_HOME")
                ?? ResolveEnvValue(_transport?.LaunchEnvironment ?? AccountEnvironment, "AGY_HOME")
                ?? agy.DefaultDirectory(home);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                return await agy.ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, "claude", StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "CLAUDE_CONFIG_DIR") ?? Path.Combine(home, ".claude");
            if (Directory.Exists(dir))
            {
                return await new ClaudeSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "CODEX_HOME") ?? Path.Combine(home, ".codex");
            if (Directory.Exists(dir))
            {
                return await new CodexSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, GrokSessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "GROK_HOME") ?? Path.Combine(home, ".grok");
            if (Directory.Exists(dir))
            {
                return await new GrokSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }

        return [];
    }

    private async Task<IReadOnlyList<SessionTurn>?> ReadLocalTranscriptTurnsAsync(
        string sessionId,
        IReadOnlyDictionary<string, string>? environment,
        IAgentSessionService? sessionService,
        CancellationToken cancellationToken)
    {
        var effectiveEnv = environment ?? AccountEnvironment;
        var home = ResolveUserHome();

        if (string.Equals(State.AgentId, AgySessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var agySource = new AgySessionSource();
            var agyDir = ResolveEnvValue(effectiveEnv, "ANTIGRAVITY_CLI_HOME")
                ?? ResolveEnvValue(effectiveEnv, "AGY_HOME")
                ?? agySource.DefaultDirectory(home);
            if (!string.IsNullOrWhiteSpace(agyDir))
            {
                var transcriptPath = Path.Combine(agyDir, "brain", sessionId, ".system_generated", "logs", "transcript.jsonl");
                if (File.Exists(transcriptPath))
                {
                    var now = DateTimeOffset.UtcNow;
                    var stub = new AgentSessionInfo(AgySessionSource.Id, agyDir, sessionId, sessionId, now, now, 0, null, null, transcriptPath, State.WorkingDirectory);
                    var transcript = await agySource.ReadAsync(stub, cancellationToken).ConfigureAwait(false);
                    return transcript.Turns;
                }
            }
        }

        if (string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var codexHome = ResolveEnvValue(effectiveEnv, "CODEX_HOME") ?? Path.Combine(home, ".codex");
                var rolloutPath = CodexSessionLocator.FindRolloutFile(codexHome, sessionId);
                if (rolloutPath is null)
                {
                    var other = CodexSessionLocator.FindOtherDirectory(home, AppDataDirectory, codexHome, sessionId);
                    if (other is not null)
                    {
                        rolloutPath = CodexSessionLocator.FindRolloutFile(other, sessionId);
                    }
                }

                return rolloutPath is null ? null : CodexSessionSource.ReadTurnsFromFile(rolloutPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(State.AgentId, "claude", StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var configDir = ResolveEnvValue(effectiveEnv, "CLAUDE_CONFIG_DIR");
                var effectiveDir = string.IsNullOrWhiteSpace(configDir) ? Path.Combine(home, ".claude") : configDir;
                var transcriptPath = ClaudeSessionLocator.FindTranscriptFile(effectiveDir, State.WorkingDirectory, sessionId);
                if (transcriptPath is null)
                {
                    var other = ClaudeSessionLocator.FindOtherDirectory(home, configDir, State.WorkingDirectory, sessionId, AppDataDirectory);
                    if (other is not null)
                    {
                        transcriptPath = ClaudeSessionLocator.FindTranscriptFile(other, State.WorkingDirectory, sessionId);
                    }
                }

                return transcriptPath is null ? null : ClaudeSessionSource.ReadTurnsFromFile(transcriptPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(State.AgentId, GrokSessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var grokHome = ResolveEnvValue(effectiveEnv, "GROK_HOME") ?? Path.Combine(home, ".grok");
                var updatesPath = GrokSessionSource.FindUpdatesFile(grokHome, sessionId);
                return updatesPath is null ? null : GrokSessionSource.ReadTurnsFromFile(updatesPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (sessionService is not null && _catalog?.Find(State.AgentId) is { } def && sessionService.CanRead(def.Id))
        {
            var group = await sessionService.ListAsync(def, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            var matched = group.Accounts
                .SelectMany(static a => a.Sessions)
                .FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
            if (matched is not null)
            {
                var transcript = await sessionService.ReadAsync(matched, cancellationToken).ConfigureAwait(false);
                return transcript.Turns;
            }
        }

        return null;
    }

    private string ResolveUserHome() =>
        !string.IsNullOrWhiteSpace(UserHomeDirectory)
            ? UserHomeDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string? ResolveEnvValue(IReadOnlyDictionary<string, string>? env, string key)
    {
        if (env is null || env.Count == 0)
        {
            return null;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var (k, v) in env)
        {
            if (comparer.Equals(k, key) && !string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }

        return null;
    }

    internal static string NormalizePermissionMode(string? permissionId) =>
        permissionId?.Trim() switch
        {
            "bypassPermissions" or "full" => PermissionModes.Full,
            "acceptEdits" => PermissionModes.AcceptEdits,
            "dontAsk" => PermissionModes.DontAsk,
            "plan" => PermissionModes.Plan,
            "auto" => PermissionModes.Auto,
            _ => PermissionModes.Default,
        };

    internal static string ToUiPermissionId(string? permissionMode) =>
        NormalizePermissionMode(permissionMode) switch
        {
            PermissionModes.Full => "bypassPermissions",
            var mode => mode,
        };

    private Task<AcpSessionStartResult> StartWithTimelinePreservationAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<AcpSessionStartResult> start;
        lock (_connectGate)
        {
            start = ReserveConnectLocked();
        }

        _ = CompleteStartAsync(start, resumeSessionId, cancellationToken, preserveExistingTimeline: true);
        return start.Task;
    }

    private (IReadOnlyList<AcpMcpServerConfig> Servers, bool HasActiveBuiltInCollab, bool HasActiveBuiltInBot)
        ResolveSessionMcpServersWithProvenance(IReadOnlyList<AcpMcpServerConfig>? connectors)
    {
        var merged = new List<AcpMcpServerConfig>();
        var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hasActiveBuiltInCollab = false;
        var hasActiveBuiltInBot = false;

        void AddRange(IReadOnlyList<AcpMcpServerConfig>? list)
        {
            if (list is null || list.Count == 0)
            {
                return;
            }

            foreach (var cfg in list)
            {
                if (cfg is null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Name))
                {
                    continue;
                }

                var key = BotCatalog.NormalizeMcpServerName(cfg.Name);
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (indexByName.TryGetValue(key, out var existingIdx))
                {
                    merged[existingIdx] = cfg;
                }
                else
                {
                    indexByName[key] = merged.Count;
                    merged.Add(cfg);
                }
            }
        }

        if (_settings is { Current.Agents: { } agentSettings })
        {
            var browserAccessHost = AwAppHost.TryGetExisting<CodexBrowserAccessHost>();
            var injector = AwAppHost.TryGetExisting<McpConfigInjector>()
                ?? new McpConfigInjector(codexBrowserAccessHost: browserAccessHost);
            var legacy = McpConfigInjector.FilterLegacyAcpServers(
                agentSettings.AcpMcpServers,
                SessionMcpServerNames,
                codexBrowserAccessHost: browserAccessHost);
            var user = injector.ResolveForAgent(
                agentSettings.McpServers,
                State.AgentId,
                State.WorkingDirectory,
                SessionMcpServerNames);
            AddRange(legacy);
            AddRange(user);
        }

        if (McpServerResolver is not null)
        {
            AddRange(McpServerResolver(State.AgentId, State.WorkingDirectory));
        }

        AddRange(connectors);
        if (ExtraMcpServersProvider is { } extraProvider)
        {
            try
            {
                AddRange(extraProvider());
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                State.AppendDiagnosticLine($"Extra MCP server provider skipped: {ex.Message}");
            }
        }

        if (BotScheduleMcp is { } botScheduleMcp)
        {
            try
            {
                botScheduleMcp.Start();
                if (botScheduleMcp.BuildAcpServerConfig(ItemId) is { } botConfig)
                {
                    AddRange([botConfig]);
                    hasActiveBuiltInBot = true;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                State.AppendDiagnosticLine($"Bot schedule MCP server skipped: {ex.Message}");
            }
        }

        var collabEnabled = _settings?.Current.Agents.Collab.Enabled ?? true;
        var collabServer = CollabMcp ?? CollabMcpProvider?.Invoke();
        if (collabEnabled && collabServer is { IsRunning: true, EndpointUrl: { Length: > 0 } collabEndpoint })
        {
            var collabKey = BotCatalog.NormalizeMcpServerName(CollabMcpServer.ServerName);
            var alreadyAttachedBuiltIn = indexByName.TryGetValue(collabKey, out var existingCollabIdx)
                && string.Equals(merged[existingCollabIdx].Url, collabEndpoint, StringComparison.OrdinalIgnoreCase)
                && merged[existingCollabIdx].Headers.TryGetValue("Authorization", out var existingAuth)
                && collabServer.TryAuthenticateBearer(existingAuth, out var tokenOwner)
                && string.Equals(tokenOwner, ItemId, StringComparison.Ordinal);
            if (alreadyAttachedBuiltIn)
            {
                hasActiveBuiltInCollab = true;
            }
            else
            {
                var forwarder = Octopus.App.Services.ItemLaunchService.ResolveForwarderPath();
                if (collabServer.BuildAcpServerConfig(ItemId, forwarder) is { } collabConfig)
                {
                    AddRange([collabConfig]);
                    hasActiveBuiltInCollab = true;
                }
            }
        }

        return (merged, hasActiveBuiltInCollab, hasActiveBuiltInBot);
    }

    private void SyncBuiltInAutoApprovePredicate(bool collabActive, bool botActive)
    {
        var builtInPredicate = CollabMcpToolMatcher.CreatePredicate(collabActive, botActive);
        if (Bridge.AutoApproveToolCall is null || ReferenceEquals(Bridge.AutoApproveToolCall, _controllerAutoApproveToolCall))
        {
            _controllerAutoApproveToolCall = builtInPredicate;
            Bridge.AutoApproveToolCall = builtInPredicate;
        }
    }

    private void ClearBuiltInAutoApprovePredicate()
    {
        var owned = Interlocked.Exchange(ref _controllerAutoApproveToolCall, null);
        if (owned is not null && ReferenceEquals(Bridge.AutoApproveToolCall, owned))
        {
            Bridge.AutoApproveToolCall = null;
        }
    }

    private Func<AcpToolCallUpdate, bool>? CreateTransportAutoApprovePredicate()
    {
        if (Bridge.AutoApproveToolCall is null)
        {
            return null;
        }

        return toolCall =>
        {
            // Defer to Bridge.HandlePermissionRequestAsync when plugin tool middlewares are active so
            // explicit plugin deny/ask verdicts always take precedence over first-party auto-approval.
            if (PluginHost is { ToolMiddleware.HasMiddlewares: true })
            {
                return false;
            }

            return Bridge.AutoApproveToolCall?.Invoke(toolCall) == true;
        };
    }

    private void HandlePlanRevisionFeedback(string feedback)
    {
        if (_disposed || string.IsNullOrWhiteSpace(feedback))
        {
            return;
        }

        var payload = new AwComposerSendPayload(
            Text: feedback,
            Attachments: [],
            ModeId: State.Composer.SelectedModeId,
            CustomAgentId: State.Composer.SelectedCustomAgentId,
            ModelId: State.Composer.SelectedModelId,
            PermissionId: State.Composer.SelectedPermissionId,
            EffortIndex: State.Composer.SelectedEffortIndex,
            FastMode: State.Composer.FastMode,
            ThinkingEnabled: State.Composer.ThinkingEnabled);

        RunOnUi(() =>
        {
            State.QueuedPrompts.Resume();
            State.EnqueuePrompt(payload);
        });

        if (!IsBusy)
        {
            ScheduleQueueDrainIfReady();
        }
    }

    private bool IsQueueDrainHeld => Volatile.Read(ref _queueDrainHolds) != 0;

    /// <summary>Keeps the queue from sending on its own until disposed, then drains whatever became ready meanwhile.</summary>
    private QueueDrainHold HoldQueueDrain() => new(this);

    private void ScheduleQueueDrainIfReady()
    {
        if (_disposed || IsQueueDrainHeld || IsBusy || IsInitialPromptPendingOrDispatching || IsAgentSwitchInFlight || IsConnectInFlight)
        {
            return;
        }

        var hasReadyItem = false;
        RunOnUi(() => hasReadyItem = !State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0);
        if (!hasReadyItem)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _queueDraining, 1, 0) != 0)
        {
            return;
        }

        _ = DrainQueuedPromptsCoreAsync(_lifetimeCts.Token);
    }

    private Task DrainQueuedPromptsAsync(CancellationToken cancellationToken)
    {
        if (_disposed || IsQueueDrainHeld || IsBusy || IsInitialPromptPendingOrDispatching || IsAgentSwitchInFlight)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(ref _queueDraining, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        return DrainQueuedPromptsCoreAsync(cancellationToken);
    }

    private async Task DrainQueuedPromptsCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WaitForInFlightAgentSwitchAsync(cancellationToken).ConfigureAwait(false);
            while (!_disposed && !cancellationToken.IsCancellationRequested && !IsQueueDrainHeld && !IsBusy && !IsAgentSwitchInFlight)
            {
                if (IsAwaitingIdle && _transport is { } settlingTransport)
                {
                    await settlingTransport.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
                    if (_disposed || cancellationToken.IsCancellationRequested || IsQueueDrainHeld || IsBusy || IsAgentSwitchInFlight || IsAwaitingIdle)
                    {
                        break;
                    }
                }

                AwQueuedPromptItem? next = null;
                RunOnUi(() =>
                {
                    if (!State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0)
                    {
                        next = State.QueuedPrompts.DequeueFirst();
                    }
                });

                if (next is null)
                {
                    break;
                }

                var payload = next.Payload ?? BuildFallbackPayload(next);
                if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
                {
                    continue;
                }

                if (!IsConnected)
                {
                    try
                    {
                        await EnsureStartedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
                    {
                        if (!_disposed && !payload.KeepsDraft)
                        {
                            RunOnUi(() =>
                            {
                                State.Composer.RestoreDraft(payload);
                                if (string.IsNullOrWhiteSpace(State.ErrorBanner) && ex is not OperationCanceledException)
                                {
                                    State.ErrorBanner = FormatErrorBannerSummary(ex.Message);
                                }
                            });
                        }

                        break;
                    }
                }

                _queuedCollabTurnRefs.TryRemove(next.Id, out var queuedCollabTurnRef);
                await SendPromptAsync(payload, payload.Mentions, cancellationToken, queuedCollabTurnRef).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException or AcpException)
        {
        }
        finally
        {
            Volatile.Write(ref _queueDraining, 0);
        }
    }

    private AwComposerSendPayload BuildFallbackPayload(AwQueuedPromptItem item)
    {
        var text = !string.IsNullOrWhiteSpace(item.FullTooltip) ? item.FullTooltip : item.PreviewText;
        return new AwComposerSendPayload(
            Text: text,
            Attachments: [],
            ModeId: State.Composer.SelectedModeId,
            CustomAgentId: State.Composer.SelectedCustomAgentId,
            ModelId: State.Composer.SelectedModelId,
            PermissionId: State.Composer.SelectedPermissionId,
            EffortIndex: State.Composer.SelectedEffortIndex,
            FastMode: State.Composer.FastMode,
            ThinkingEnabled: State.Composer.ThinkingEnabled);
    }

    private void HandleSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SyncSettingsToComposer();
    }

    public void SetGlobalPromptSuggestions(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        if (_settings is not null)
        {
            if (_settings.Current.Agents.AcpEnablePromptSuggestions != enabled)
            {
                _settings.Update(s => s.Agents.AcpEnablePromptSuggestions = enabled);
            }

            SyncPromptSuggestionSettingsToComposer();
            return;
        }

        RunOnUi(() =>
        {
            State.Composer.GlobalPromptSuggestionsEnabled = enabled;
            if (string.Equals(State.Composer.PromptSuggestionsAgentMode, "follow", StringComparison.Ordinal))
            {
                State.Composer.EnablePromptSuggestions = enabled;
                if (!enabled)
                {
                    State.Composer.PromptSuggestion = null;
                }
            }
        });
    }

    public void SetAgentPromptSuggestionsMode(string mode)
    {
        if (_disposed)
        {
            return;
        }

        var normalizedMode = mode switch
        {
            "on" => "on",
            "off" => "off",
            _ => "follow",
        };
        bool? next = normalizedMode switch
        {
            "on" => true,
            "off" => false,
            _ => null,
        };

        if (_settings is not null)
        {
            var agentId = State.AgentId;
            if (!string.IsNullOrWhiteSpace(agentId))
            {
                var current = _settings.Current.Agents.ProfileOf(agentId).PromptSuggestions;
                if (current != next)
                {
                    _settings.Update(s =>
                    {
                        var profile = s.Agents.ProfileOf(agentId);
                        s.Agents.Profiles[agentId] = profile;
                        profile.PromptSuggestions = next;
                    });
                }
            }

            SyncPromptSuggestionSettingsToComposer();
            return;
        }

        RunOnUi(() =>
        {
            State.Composer.PromptSuggestionsAgentMode = normalizedMode;
            var effective = next ?? State.Composer.GlobalPromptSuggestionsEnabled;
            State.Composer.EnablePromptSuggestions = effective;
            if (!effective)
            {
                State.Composer.PromptSuggestion = null;
            }
        });
    }

    private void SyncSettingsToComposer()
    {
        if (_settings is null)
        {
            SyncPromptSuggestionSettingsToComposer();
            return;
        }

        var normalizedShortcut = ComposerSendShortcuts.Normalize(_settings.Current.ComposerSendShortcut);
        RunOnUi(() => State.Composer.SendShortcut = normalizedShortcut);
        SyncPromptSuggestionSettingsToComposer();
    }

    private void SyncPromptSuggestionSettingsToComposer(bool? isConnectedOverride = null)
    {
        var definition = _catalog?.Find(State.AgentId);
        var supportsNative = definition is null
            || AcpDialectRegistry.Shared.Resolve(definition.Acp?.Dialect).SupportsPromptSuggestions;
        var agentSettings = _settings?.Current.Agents;
        var globalEnabled = agentSettings?.AcpEnablePromptSuggestions ?? State.Composer.GlobalPromptSuggestionsEnabled;
        var agentMode = agentSettings is not null
            ? agentSettings.ProfileOf(State.AgentId).PromptSuggestions switch
            {
                true => "on",
                false => "off",
                null => "follow",
            }
            : State.Composer.PromptSuggestionsAgentMode;
        var effectiveEnabled = agentSettings?.IsPromptSuggestionsEnabled(State.AgentId)
            ?? (agentMode switch
            {
                "on" => true,
                "off" => false,
                _ => globalEnabled,
            });
        var isConnected = isConnectedOverride ?? IsConnected;
        var showReconnectHint = supportsNative
            && effectiveEnabled
            && isConnected
            && !_sessionStartedWithPromptSuggestions;

        RunOnUi(() =>
        {
            State.Composer.SupportsNativePromptSuggestions = supportsNative;
            State.Composer.GlobalPromptSuggestionsEnabled = globalEnabled;
            State.Composer.PromptSuggestionsAgentMode = agentMode;
            State.Composer.EnablePromptSuggestions = effectiveEnabled;
            State.Composer.ShowPromptSuggestionsReconnectHint = showReconnectHint;
            if (!effectiveEnabled)
            {
                State.Composer.PromptSuggestion = null;
            }
        });
    }

    private static string TruncateHandoffText(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
        {
            return text;
        }

        return maxChars > 1 ? text[..(maxChars - 1)].TrimEnd() + "…" : "…";
    }

    private async Task DisposeTransportAsync()
    {
        ClearBuiltInAutoApprovePredicate();
        SetProviderLease(null);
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

    private void BeginHistoryLoading()
    {
        if (Interlocked.Increment(ref _historyLoadDepth) == 1 && !_disposed)
        {
            RunOnUi(() =>
            {
                State.IsLoadingHistory = true;
                State.LoadingStatusText = AppLangResources.Get(AppLangResourceKind.SessionsLoading);
            });
        }
    }

    private void EndHistoryLoading()
    {
        if (Interlocked.Decrement(ref _historyLoadDepth) <= 0)
        {
            Interlocked.Exchange(ref _historyLoadDepth, 0);
            if (!_disposed)
            {
                RunOnUi(() =>
                {
                    State.IsLoadingHistory = false;
                    State.LoadingStatusText = string.Empty;
                });
            }
        }
    }

    private void ResetSessionTelemetry()
    {
        Bridge.Telemetry?.Remove();
        RunOnUi(() =>
        {
            State.Composer.TelemetrySpeedText = string.Empty;
            State.Composer.TelemetryAverageTpsText = string.Empty;
        });
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess() || _dispatcher.IsShutDown)
        {
            action();
            return;
        }

        _dispatcher.InvokeAsync(action).GetAwaiter().GetResult();
    }

    private void PostOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess() || _dispatcher.IsShutDown)
        {
            action();
            return;
        }

        _dispatcher.Post(action);
    }

    private const long MaxInlineImageBytes = 20L * 1024 * 1024;

    private static async Task<IReadOnlyList<AcpPromptAttachment>?> ConvertAttachmentsAsync(
        IReadOnlyList<AwAttachmentChip>? chips,
        CancellationToken cancellationToken)
    {
        if (chips is not { Count: > 0 })
        {
            return null;
        }

        var list = new List<AcpPromptAttachment>(chips.Count);
        foreach (var chip in chips)
        {
            var path = chip.FullPath ?? chip.Label;
            string? mimeType = null;
            string? base64Data = null;

            if (chip.IsImage && !string.IsNullOrWhiteSpace(chip.FullPath))
            {
                (mimeType, base64Data) = await TryReadInlineImageAsync(chip.FullPath, cancellationToken).ConfigureAwait(false);
            }

            list.Add(new AcpPromptAttachment
            {
                Kind = chip.IsImage ? "image" : "file",
                Path = path,
                DisplayName = chip.Label,
                MimeType = mimeType,
                Base64Data = base64Data,
            });
        }

        return list;
    }

    private static async Task<(string? MimeType, string? Base64Data)> TryReadInlineImageAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > MaxInlineImageBytes)
            {
                return (null, null);
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return (null, null);
            }

            var mime = ImageMimeSniffer.Sniff(bytes) ?? ResolveInlineImageMimeType(path);
            if (mime is null)
            {
                return (null, null);
            }

            return (mime, Convert.ToBase64String(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return (null, null);
        }
    }

    private static string? ResolveInlineImageMimeType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => null,
        };

    private static string FormatControllerError(string message)
    {
        if (AcpAdapterInstaller.IsIncompatibleNativeExecutableError(message))
        {
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var hint = isZh
                ? "检测到本机 Claude Code 版本过旧，与当前 ACP 适配器不兼容。请先执行 `claude update` 升级后再重试。"
                : "Your local Claude Code CLI is too old for the installed ACP adapter. Run `claude update` and try again.";
            return $"{hint}\n{message}";
        }

        return message;
    }

    internal static string FormatErrorBannerSummary(string? rawError) =>
        AwAgentTurnBridge.FormatErrorBannerSummary(rawError);

    /// <summary>
    /// One prompt in flight. The cancel flags live here rather than on the controller: a cancelled turn can unwind after
    /// the next one has begun, and must still see that it was cancelled on purpose.
    /// </summary>
    private sealed class ActiveTurn(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;

        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CancelRequested { get; set; }

        public bool SuppressQueuePause { get; set; }
    }

    private sealed class QueueDrainHold : IDisposable
    {
        private readonly AwAcpSessionController _owner;

        public QueueDrainHold(AwAcpSessionController owner)
        {
            _owner = owner;
            Interlocked.Increment(ref owner._queueDrainHolds);
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _owner._queueDrainHolds) == 0)
            {
                _owner.ScheduleQueueDrainIfReady();
            }
        }
    }

    private sealed class SingleTransportFactory(IAwAgentTransport transport) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => transport;
    }
}
