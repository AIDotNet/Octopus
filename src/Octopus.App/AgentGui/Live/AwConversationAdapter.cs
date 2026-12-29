using System.ComponentModel;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Octopus.Agents.Subagents;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Shows a conversation that speaks the remote ACP messages in a <see cref="AwAgentGuiTabState"/>, and sends what the
/// user does there to an <see cref="IAwConversationEndpoint"/>. Used for background sessions of this device
/// (<see cref="AwHeadlessConversationAdapter"/>) and for Bots on other devices, so the two cannot drift apart.
/// </summary>
public class AwConversationAdapter : IDisposable
{
    private readonly AwUiDispatcher? _dispatcher;
    private readonly Action? _onActivityStateChanged;
    private readonly List<string> _effortOptionIds = [];
    private readonly CancellationTokenSource _lifetime = new();

    private IReadOnlyList<AcpSwitchableAgentMessage> _switchableAgents = [];
    private IReadOnlyList<AcpOptionMessage> _liveModels = [];
    private long _sequence;
    private bool _syncingComposer;
    private bool _disposed;
    private ITimer? _elapsedTimer;

    public AwConversationAdapter(
        AwAgentGuiTabState state,
        IAwConversationEndpoint endpoint,
        AwUiDispatcher? dispatcher = null,
        Action? onActivityStateChanged = null)
    {
        State = state ?? throw new ArgumentNullException(nameof(state));
        Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _dispatcher = dispatcher;
        _onActivityStateChanged = onActivityStateChanged;
        State.Composer.PropertyChanged += HandleComposerPropertyChanged;
    }

    /// <summary>Raised when updates went missing, so what is shown is stale until a new snapshot is applied.</summary>
    public event Action? ResyncNeeded;

    public AwAgentGuiTabState State { get; }

    /// <summary>Replaced when the connection to the conversation's device is.</summary>
    public IAwConversationEndpoint Endpoint { get; set; }

    public string ItemId => Endpoint.ItemId;

    /// <summary>Tells which models of an agent the user pinned to the top of the picker.</summary>
    public Func<string, string, bool>? IsModelPinned { get; set; }

    /// <summary>
    /// The picker also offers the other agents, accounts and providers the conversation can move to. Only for an
    /// endpoint whose owner handles <see cref="AwAgentGuiTabView.OnSwitchAgent"/>.
    /// </summary>
    public bool OffersAgentSwitch { get; set; }

    public bool CanFork { get; private set; }

    public bool CanListSessions { get; private set; }

    protected bool IsDisposed => _disposed;

    /// <summary>Wires the callbacks of <see cref="AwAgentGuiTabView"/> that act on the conversation itself.</summary>
    public void BindToTabView(AwAgentGuiTabView tabView)
    {
        ArgumentNullException.ThrowIfNull(tabView);

        tabView.OnSend = payload => _ = SendPromptAsync(payload, immediate: false);
        tabView.OnEnqueuePrompt = payload => _ = SendPromptAsync(payload, immediate: false);
        tabView.OnStop = () => _ = CancelTurnAsync();
        tabView.OnReconnect = () => _ = ReconnectAsync(clearResumeSession: false);
        tabView.OnClearTimeline = () => _ = ResetConversationAsync();
        tabView.OnRetryTurn = message => _ = RetryTurnAsync(message);
        tabView.OnClearQueue = () => _ = ManageQueueAsync(AcpQueueActions.Clear, promptId: null);
        tabView.OnRemoveQueuedItem = promptId => _ = ManageQueueAsync(AcpQueueActions.Remove, promptId);
        tabView.OnMoveQueuedItem = (promptId, up) =>
            _ = ManageQueueAsync(up ? AcpQueueActions.MoveUp : AcpQueueActions.MoveDown, promptId);
        tabView.OnResumeQueue = () =>
        {
            if (State.QueuedPrompts.QueuedPrompts.FirstOrDefault() is { } next)
            {
                _ = ManageQueueAsync(AcpQueueActions.SendNow, next.Id);
            }
        };
        tabView.OnStopSubagent = subagent => _ = StopSubagentAsync(subagent.Id);
        tabView.OnDismissShell = id => State.ActivityTray.DismissBackgroundShell(id);
        tabView.OnSendQueuedNow = queued =>
        {
            if (queued is not null && !string.IsNullOrWhiteSpace(queued.Id))
            {
                _ = ManageQueueAsync(AcpQueueActions.SendNow, queued.Id);
            }
        };
    }

    /// <summary>Sends a prompt, or queues it while a turn runs. The draft comes back when it could not be sent.</summary>
    public async Task<bool> SendPromptAsync(
        AwComposerSendPayload payload,
        bool immediate = false,
        CancellationToken cancellationToken = default)
    {
        if (_disposed
            || payload is null
            || (string.IsNullOrWhiteSpace(payload.Text) && !payload.Attachments.Any(static a => !string.IsNullOrWhiteSpace(a.FullPath))))
        {
            return false;
        }

        RunOnUi(() => State.ErrorBanner = null);
        if (await InvokeAsync(ct => Endpoint.SendPromptAsync(payload, immediate, ct), cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // The composer clears itself right after handing the payload over; a call that fails at once must not restore
        // the draft before that.
        PostToUi(() => RestoreDraft(payload));
        return false;
    }

    /// <summary>
    /// Regenerates <paramref name="message"/>. The conversation's owner drops the prompt behind it and everything after,
    /// then sends that prompt again.
    /// </summary>
    public Task<bool> RetryTurnAsync(AwTimelineMessageItem message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (State.IsBusy)
        {
            return Task.FromResult(false);
        }

        RunOnUi(() => State.ErrorBanner = null);
        return InvokeAsync(ct => Endpoint.RetryTurnAsync(message.Id, ct));
    }

    public Task CancelTurnAsync(CancellationToken cancellationToken = default) =>
        InvokeAsync(Endpoint.CancelTurnAsync, cancellationToken);

    public Task ReconnectAsync(bool clearResumeSession = false, CancellationToken cancellationToken = default) =>
        InvokeAsync(ct => Endpoint.ReconnectAsync(clearResumeSession, ct), cancellationToken);

    public Task ResetConversationAsync(CancellationToken cancellationToken = default) =>
        InvokeAsync(Endpoint.ResetAsync, cancellationToken);

    public Task StopSubagentAsync(string subagentId, CancellationToken cancellationToken = default) =>
        InvokeAsync(ct => Endpoint.StopSubagentAsync(subagentId, ct), cancellationToken);

    /// <summary>Replaces everything shown with the conversation as it is now.</summary>
    public void ApplySnapshot(AcpSnapshotMessage snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        RunOnUi(() =>
        {
            if (!_disposed)
            {
                ApplySnapshotCore(snapshot);
            }
        });
    }

    public void ApplyUpdate(AcpUpdateMessage update)
    {
        ArgumentNullException.ThrowIfNull(update);
        RunOnUi(() =>
        {
            if (!_disposed)
            {
                ApplyUpdateCore(update);
            }
        });
    }

    /// <summary>Shows the models and backends of <paramref name="engineId"/> in the picker, without switching to it yet.</summary>
    public void PreviewEngine(string engineId, string? backendRef = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(engineId))
        {
            return;
        }

        var picker = State.Composer.EnginePicker;
        var isRunning = IsRunningAgent(engineId);
        var agent = FindSwitchable(engineId);
        picker.SelectedEngineId = engineId;
        picker.ShowPreviewHeader = !isRunning;
        picker.PreviewAgentName = isRunning ? string.Empty : agent?.Name ?? engineId;
        picker.ShowCarryContext = !isRunning;

        picker.Backends.Clear();
        foreach (var backend in agent?.Backends ?? [])
        {
            picker.Backends.Add(new AwEngineBackendOption(
                backend.Ref,
                backend.Label,
                backend.Meta,
                IsAccount: string.Equals(backend.Kind, AcpSwitchableBackendKinds.Account, StringComparison.Ordinal)));
        }

        var effectiveBackend = backendRef
            ?? (isRunning
                ? State.Composer.RunningBackendRef
                : agent?.Backends?.FirstOrDefault(static b => b.IsDefault)?.Ref ?? string.Empty);
        picker.SelectedBackendRef = effectiveBackend;

        // The running agent reports its live models itself; only another backend of it has a different list.
        if (isRunning && string.Equals(effectiveBackend, State.Composer.RunningBackendRef, StringComparison.Ordinal))
        {
            if (_liveModels.Count > 0)
            {
                ReplaceEngineModels(engineId, _liveModels, State.Composer.SelectedModelId);
            }

            return;
        }

        var models = agent?.Backends?.FirstOrDefault(b => string.Equals(b.Ref, effectiveBackend, StringComparison.Ordinal))?.Models
            ?? agent?.Models;
        if (models is not null)
        {
            ReplaceEngineModels(engineId, [.. models.Select(ToOption)], selectedModelId: null);
        }
    }

    /// <summary>The switch the user asked for in the picker, as the host expects it.</summary>
    public AcpSwitchAgentMessage BuildSwitchRequest(string agentId, string? modelId)
    {
        var picker = State.Composer.EnginePicker;
        var applyBackend = FindSwitchable(agentId) is { Backends.Count: > 0 };
        return new AcpSwitchAgentMessage
        {
            ItemId = ItemId,
            TargetAgentId = agentId,
            CarryContext = picker.CarryContextOnSwitch,
            ApplyBackend = applyBackend,
            TargetBackendRef = applyBackend ? picker.SelectedBackendRef : null,
            TargetModelId = string.IsNullOrWhiteSpace(modelId) ? null : modelId,
        };
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed || !disposing)
        {
            return;
        }

        _disposed = true;
        State.Composer.PropertyChanged -= HandleComposerPropertyChanged;
        ClearCustomOptions();
        _elapsedTimer?.Dispose();
        _elapsedTimer = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    /// <summary>Runs one call to the conversation's device. A failure goes to the error banner; false when it did not get through.</summary>
    protected async Task<bool> InvokeAsync(Func<CancellationToken, Task> call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (_disposed)
        {
            return false;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
            await call(linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && !cancellationToken.IsCancellationRequested)
            {
                RunOnUi(() =>
                {
                    if (!_disposed && string.IsNullOrWhiteSpace(State.ErrorBanner))
                    {
                        State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteNotConnected);
                    }
                });
            }

            return false;
        }
        catch (ObjectDisposedException e)
        {
            if (!_disposed)
            {
                RunOnUi(() =>
                {
                    if (!_disposed)
                    {
                        State.ErrorBanner = e.Message;
                    }
                });
            }

            return false;
        }
        catch (Exception e) when (e is RemoteException
            or IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or TimeoutException
            or SocketException
            or WebSocketException
            or HandshakeException)
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    State.ErrorBanner = e.Message;
                }
            });
            return false;
        }
    }

    private void RestoreDraft(AwComposerSendPayload payload)
    {
        if (_disposed || payload.KeepsDraft)
        {
            return;
        }

        State.Composer.RestoreDraft(payload);
    }

    private void ApplyAgent(string? agentId, string? agentName)
    {
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            if (IsRunningAgent(agentId) && State.Composer.EnginePicker.Engines.Count > 0)
            {
                ApplyAgentName(agentName);
                return;
            }

            var agentChanged = !IsRunningAgent(agentId);
            if (agentChanged)
            {
                _liveModels = [];
            }

            State.AgentId = agentId;
            State.Composer.AgentId = agentId;
            State.Composer.EnginePicker.SelectedEngineId = agentId;
            RefreshEngines();
            if (agentChanged)
            {
                ClearCommands();
            }
        }

        ApplyAgentName(agentName);
    }

    private void ClearCommands()
    {
        var picker = State.Composer.MentionPicker;
        var removed = false;
        for (var i = picker.AllItems.Count - 1; i >= 0; i--)
        {
            if (picker.AllItems[i].Category == AwMentionCategory.Commands)
            {
                picker.AllItems.RemoveAt(i);
                removed = true;
            }
        }

        if (removed)
        {
            picker.NotifySlashCommandsChanged();
        }
    }

    private void ApplyAgentName(string? agentName)
    {
        if (!string.IsNullOrWhiteSpace(agentName))
        {
            State.AgentName = agentName;
            State.Composer.AgentName = agentName;
        }
    }

    private bool IsRunningAgent(string agentId) =>
        string.Equals(agentId, State.AgentId, StringComparison.OrdinalIgnoreCase);

    private AcpSwitchableAgentMessage? FindSwitchable(string agentId) =>
        _switchableAgents.FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase));

    private void ApplySwitchableAgents(IReadOnlyList<AcpSwitchableAgentMessage> agents)
    {
        if (!OffersAgentSwitch)
        {
            return;
        }

        _switchableAgents = agents;
        RefreshEngines();

        if (FindSwitchable(State.AgentId) is { } running)
        {
            State.Composer.RunningBackendRef = running.CurrentBackendRef ?? string.Empty;
            State.Composer.RunningBackendLabel = running.CurrentBackendLabel ?? string.Empty;
        }

        PreviewEngine(State.AgentId);
    }

    /// <summary>One tab per agent the conversation can run on, with the one it runs on now marked.</summary>
    private void RefreshEngines()
    {
        if (!OffersAgentSwitch)
        {
            return;
        }

        var engines = State.Composer.EnginePicker.Engines;
        engines.Clear();
        foreach (var agent in _switchableAgents)
        {
            if (!string.IsNullOrWhiteSpace(agent.Id))
            {
                engines.Add(new AwEngineTabItem(
                    Id: agent.Id,
                    Name: string.IsNullOrWhiteSpace(agent.Name) ? agent.Id : agent.Name,
                    AgentId: agent.Id,
                    IsRunning: IsRunningAgent(agent.Id)));
            }
        }

        if (!string.IsNullOrWhiteSpace(State.AgentId) && FindSwitchable(State.AgentId) is null)
        {
            engines.Insert(0, new AwEngineTabItem(
                Id: State.AgentId,
                Name: string.IsNullOrWhiteSpace(State.AgentName) ? State.AgentId : State.AgentName,
                AgentId: State.AgentId,
                IsRunning: true));
        }
    }

    private static AcpOptionMessage ToOption(AcpSwitchableModelMessage model) => new()
    {
        Id = model.Id,
        Label = model.Label,
        Detail = model.Note,
        Meta = model.ProviderName,
    };

    private void ApplySnapshotCore(AcpSnapshotMessage snapshot)
    {
        ApplyAgent(snapshot.AgentId, snapshot.AgentName);
        CanFork = snapshot.CanFork;
        CanListSessions = snapshot.CanListSessions;

        _sequence = snapshot.Sequence;

        // A snapshot is the whole truth: what it leaves out is over, such as the status shown while attaching.
        ApplyStateFields(snapshot.State, snapshot.StatusDetail ?? string.Empty, snapshot.ErrorText ?? string.Empty);

        State.BeginMessageBatch();
        try
        {
            State.Messages.Clear();
            foreach (var entry in snapshot.Entries)
            {
                State.Messages.Add(CreateTimelineMessage(entry));
            }
        }
        finally
        {
            State.EndMessageBatch();
        }

        ApplyQueuedPrompts(snapshot.QueuedPrompts);
        ApplyTasks(snapshot.Tasks);
        ApplySubagents(snapshot.Subagents);
        ApplyHandoffBanner(snapshot.PendingHandoffBanner);
        ApplySwitchableAgents(snapshot.SwitchableAgents ?? []);
        if (snapshot.Composer is not null)
        {
            ApplyComposer(snapshot.Composer);
        }

        if (snapshot.Telemetry is not null)
        {
            ApplyTelemetry(snapshot.Telemetry);
        }
    }

    private void ApplyUpdateCore(AcpUpdateMessage update)
    {
        if (update.Sequence > 0 && _sequence > 0)
        {
            if (update.Sequence <= _sequence)
            {
                return;
            }

            if (update.Sequence != _sequence + 1)
            {
                ResyncNeeded?.Invoke();
                return;
            }
        }

        if (update.Sequence > 0)
        {
            _sequence = update.Sequence;
        }

        ApplyAgent(update.AgentId, update.AgentName);

        var stateChanged = false;
        if (update.State is not null || update.StatusDetail is not null || update.ErrorText is not null)
        {
            stateChanged = update.State is not null;
            ApplyStateFields(update.State, update.StatusDetail, update.ErrorText);
        }

        if (update.Removed is { Count: > 0 })
        {
            var removedSet = new HashSet<string>(update.Removed, StringComparer.Ordinal);
            for (var i = State.Messages.Count - 1; i >= 0; i--)
            {
                if (removedSet.Contains(State.Messages[i].Id))
                {
                    State.ClosePlanPreviewForApproval(State.Messages[i].Approval);
                    State.Messages.RemoveAt(i);
                }
            }
        }

        if (update.Upserts is { Count: > 0 })
        {
            foreach (var upsert in update.Upserts)
            {
                UpsertTimelineMessage(upsert);
            }
        }

        if (update.BlockDeltas is { Count: > 0 })
        {
            foreach (var delta in update.BlockDeltas)
            {
                ApplyBlockDelta(delta);
            }
        }

        if (update.QueuedPrompts is not null)
        {
            ApplyQueuedPrompts(update.QueuedPrompts);
        }

        if (update.Tasks is not null)
        {
            ApplyTasks(update.Tasks);
        }

        if (update.Subagents is not null)
        {
            ApplySubagents(update.Subagents);
        }

        if (update.PendingHandoffBanner is not null)
        {
            ApplyHandoffBanner(update.PendingHandoffBanner);
        }

        if (update.SwitchableAgents is not null)
        {
            ApplySwitchableAgents(update.SwitchableAgents);
        }

        if (update.Composer is not null)
        {
            ApplyComposer(update.Composer);
        }

        if (update.Telemetry is not null)
        {
            ApplyTelemetry(update.Telemetry);
        }

        if (stateChanged)
        {
            _onActivityStateChanged?.Invoke();
        }
    }

    private void ApplyStateFields(string? acpState, string? statusDetail, string? errorText)
    {
        if (acpState is not null)
        {
            var isConnecting = string.Equals(acpState, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase);
            var isWorking = string.Equals(acpState, AcpStates.Working, StringComparison.OrdinalIgnoreCase);
            var isWaiting = string.Equals(acpState, AcpStates.Waiting, StringComparison.OrdinalIgnoreCase);

            if (State.IsConnecting && !isConnecting && statusDetail is null)
            {
                State.StatusText = string.Empty;
            }

            State.IsConnecting = isConnecting;
            State.IsBusy = isConnecting || isWorking || isWaiting;
            State.Composer.IsTurnActive = isWorking || isWaiting;
            if (!isWorking && !isWaiting)
            {
                State.Composer.IsCancelling = false;
            }
        }

        if (statusDetail is not null)
        {
            State.StatusText = statusDetail;
            if (State.IsConnecting && !string.IsNullOrWhiteSpace(statusDetail))
            {
                State.LoadingStatusText = statusDetail;
            }
        }
        else if (State.IsConnecting && string.IsNullOrWhiteSpace(State.LoadingStatusText))
        {
            State.LoadingStatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting);
        }

        if (errorText is not null)
        {
            State.ErrorBanner = string.IsNullOrWhiteSpace(errorText) ? null : errorText;
        }
    }

    private void UpsertTimelineMessage(AcpEntryMessage entry)
    {
        var existingIndex = -1;
        for (var i = 0; i < State.Messages.Count; i++)
        {
            if (string.Equals(State.Messages[i].Id, entry.Id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        var mapped = CreateTimelineMessage(entry);
        if (existingIndex >= 0)
        {
            var previousApproval = State.Messages[existingIndex].Approval;
            State.Messages[existingIndex] = mapped;
            if (previousApproval is not null && mapped.Approval is { IsResolved: true })
            {
                State.ClosePlanPreviewForApproval(previousApproval);
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.AfterId))
        {
            var inserted = false;
            for (var i = 0; i < State.Messages.Count; i++)
            {
                if (string.Equals(State.Messages[i].Id, entry.AfterId, StringComparison.Ordinal))
                {
                    State.Messages.Insert(i + 1, mapped);
                    inserted = true;
                    break;
                }
            }

            if (!inserted)
            {
                State.Messages.Add(mapped);
            }
        }
        else
        {
            State.Messages.Add(mapped);
        }

        if (mapped.Approval is { Kind: AwApprovalKind.Plan, IsResolved: false } newPlan
            && (newPlan.HasPlanMarkdown || newPlan.PlanSteps.Count > 0))
        {
            var previewMd = newPlan.HasPlanMarkdown
                ? newPlan.PlanMarkdown
                : string.Join("\n", newPlan.PlanSteps.Select(static (s, i) => $"{i + 1}. {s}"));
            if (!string.IsNullOrWhiteSpace(previewMd))
            {
                State.OpenPlanPreview(newPlan.Title, previewMd, newPlan);
            }
        }
    }

    private void ApplyBlockDelta(AcpBlockDeltaMessage delta)
    {
        if (string.IsNullOrWhiteSpace(delta.EntryId) || string.IsNullOrEmpty(delta.AppendText))
        {
            return;
        }

        var target = State.Messages.FirstOrDefault(m => string.Equals(m.Id, delta.EntryId, StringComparison.Ordinal));
        if (target is null)
        {
            target = new AwTimelineMessageItem
            {
                Id = delta.EntryId,
                Kind = AwTimelineItemKind.Assistant,
                AgentId = State.AgentId,
                AuthorName = State.AgentName,
                IsStreaming = delta.IsStreaming ?? true,
            };
            State.Messages.Add(target);
        }

        if (string.Equals(delta.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase))
        {
            target.ThinkingText += delta.AppendText;
        }
        else
        {
            target.MarkdownText += delta.AppendText;
            target.Text += delta.AppendText;
        }

        if (delta.IsStreaming is { } streaming)
        {
            target.IsStreaming = streaming;
        }

        State.NotifyStreamingChunkReceived();
    }

    private AwTimelineMessageItem CreateTimelineMessage(AcpEntryMessage entry)
    {
        var kind = entry.Kind switch
        {
            AcpEntryKinds.User => AwTimelineItemKind.User,
            AcpEntryKinds.Permission or AcpEntryKinds.Question => AwTimelineItemKind.Approval,
            AcpEntryKinds.AgentSwitch => AwTimelineItemKind.System,
            _ => !string.IsNullOrWhiteSpace(entry.ErrorText) ? AwTimelineItemKind.Error : AwTimelineItemKind.Assistant,
        };

        var markdown = BuildEntryMarkdown(entry);
        var thinking = BuildEntryThinking(entry);
        var entryId = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N")[..8] : entry.Id;

        var item = new AwTimelineMessageItem
        {
            Id = entryId,
            Kind = kind,
            AgentId = entry.AgentId ?? State.AgentId,
            AuthorName = kind == AwTimelineItemKind.User ? "You" : (entry.AgentName ?? State.AgentName),
            Text = entry.Text ?? markdown,
            MarkdownText = markdown,
            ThinkingText = thinking,
            IsStreaming = entry.IsStreaming,
            LiveStatusText = entry.Duration ?? string.Empty,
        };

        if (entry.Attachments is { Count: > 0 })
        {
            foreach (var name in entry.Attachments)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    item.Attachments.Add(new AwAttachmentChip(
                        Id: "att-" + Guid.NewGuid().ToString("N")[..8],
                        Label: name,
                        FullPath: name,
                        CanRemove: false));
                }
            }
        }

        if (entry.Tools is { Count: > 0 })
        {
            foreach (var tool in entry.Tools)
            {
                var status = MapToolStatus(tool.Status);
                var step = new AwToolCallStep
                {
                    Id = string.IsNullOrWhiteSpace(tool.Id) ? Guid.NewGuid().ToString("N")[..8] : tool.Id,
                    Kind = string.IsNullOrWhiteSpace(tool.Kind) ? "other" : tool.Kind,
                    Title = string.IsNullOrWhiteSpace(tool.Title) ? tool.Kind : tool.Title,
                    Target = tool.Path ?? tool.Command ?? string.Empty,
                    PrimaryPath = tool.Path ?? string.Empty,
                    Status = status,
                    CommandPreview = tool.Command ?? string.Empty,
                    TerminalOutput = tool.Output ?? string.Empty,
                    ExitCode = tool.ExitCode,
                    DiffFilePath = tool.Path,
                };
                if (tool.Diff is { Count: > 0 })
                {
                    foreach (var line in tool.Diff)
                    {
                        var diffLine = line ?? string.Empty;
                        var diffKind = diffLine.StartsWith('+')
                            ? AwDiffLineKind.Add
                            : diffLine.StartsWith('-')
                                ? AwDiffLineKind.Remove
                                : AwDiffLineKind.Context;
                        step.DiffLines.Add(new AwDiffLine(diffKind, diffLine));
                    }
                }

                item.ToolCalls.Add(step);
            }
        }

        if (entry.Permission is { } permission)
        {
            item.Approval = BuildPermissionApprovalCard(entryId, permission);
        }
        else if (entry.Question is { } question)
        {
            item.Approval = BuildQuestionApprovalCard(entryId, question);
        }

        return item;
    }

    private AwApprovalCardState BuildPermissionApprovalCard(string entryId, AcpPermissionMessage permission)
    {
        var allowOptionId = permission.Options.FirstOrDefault(static o =>
                string.Equals(o.Detail, "allow_once", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o.Detail, "allow", StringComparison.OrdinalIgnoreCase))?.Id
            ?? permission.Options.FirstOrDefault()?.Id;
        var allowAlwaysOptionId = permission.Options.FirstOrDefault(static o =>
            string.Equals(o.Detail, "allow_always", StringComparison.OrdinalIgnoreCase))?.Id;
        var rejectOptionId = permission.Options.FirstOrDefault(static o =>
            string.Equals(o.Detail, "reject_once", StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.Detail, "reject_always", StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.Detail, "reject", StringComparison.OrdinalIgnoreCase))?.Id;

        var isPlan = string.Equals(permission.Title, "Approve plan", StringComparison.OrdinalIgnoreCase)
            || string.Equals(permission.Title, AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle), StringComparison.OrdinalIgnoreCase);

        var card = new AwApprovalCardState
        {
            Id = entryId,
            Kind = isPlan ? AwApprovalKind.Plan : AwApprovalKind.ToolPermission,
            Title = isPlan ? AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle) : (permission.Title ?? string.Empty),
            Description = isPlan ? string.Empty : (permission.Detail ?? string.Empty),
            PlanMarkdown = isPlan ? (permission.Detail ?? string.Empty) : string.Empty,
            WarningMessage = permission.Warning ?? string.Empty,
            SupportsApproveAlways = !isPlan && !string.IsNullOrWhiteSpace(allowAlwaysOptionId),
            IsResolved = permission.IsResolved,
            ResolutionText = permission.ResolvedSummary ?? string.Empty,
        };

        if (!isPlan)
        {
            foreach (var opt in permission.Options)
            {
                var variant = opt.Detail is "allow_once" or "allow" or "allow_always"
                    ? "primary"
                    : opt.Detail is "reject_once" or "reject_always" or "reject"
                        ? "danger"
                        : "secondary";
                card.ActionOptions.Add(new AwApprovalActionOption(
                    Id: opt.Id,
                    Label: string.IsNullOrWhiteSpace(opt.Label) ? opt.Id : opt.Label,
                    Variant: variant));
            }
        }

        card.OnSelectActionOption = (_, optionId) => Discard(RespondPermissionAsync(entryId, optionId));
        card.OnApprove = c =>
        {
            State.ClosePlanPreviewForApproval(c);
            Discard(RespondPermissionAsync(entryId, allowOptionId));
        };
        card.OnApproveAlways = c =>
        {
            State.ClosePlanPreviewForApproval(c);
            Discard(RespondPermissionAsync(entryId, allowAlwaysOptionId ?? allowOptionId));
        };
        card.OnReject = c =>
        {
            State.ClosePlanPreviewForApproval(c);
            Discard(RespondPermissionAsync(entryId, rejectOptionId));
        };
        card.OnDecline = c =>
        {
            State.ClosePlanPreviewForApproval(c);
            Discard(RespondPermissionAsync(entryId, rejectOptionId));
        };
        if (isPlan)
        {
            card.OnRequestRevisions = (c, feedback) =>
            {
                State.ClosePlanPreviewForApproval(c);
                Discard(RespondPermissionAsync(entryId, rejectOptionId));
                var trimmed = feedback?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    Discard(SendPromptAsync(
                        new AwComposerSendPayload(
                            Text: trimmed,
                            Attachments: [],
                            ModeId: State.Composer.SelectedModeId,
                            CustomAgentId: State.Composer.SelectedCustomAgentId,
                            ModelId: State.Composer.SelectedModelId,
                            PermissionId: State.Composer.SelectedPermissionId,
                            EffortIndex: State.Composer.SelectedEffortIndex,
                            FastMode: State.Composer.FastMode,
                            ThinkingEnabled: State.Composer.ThinkingEnabled),
                        immediate: false));
                }
            };
        }

        return card;
    }

    private AwApprovalCardState BuildQuestionApprovalCard(string entryId, AcpQuestionMessage question)
    {
        var card = new AwApprovalCardState
        {
            Id = entryId,
            Kind = AwApprovalKind.UserInput,
            Title = question.Title ?? string.Empty,
            IsResolved = question.IsResolved,
            ResolutionText = question.ResolvedSummary ?? string.Empty,
        };

        foreach (var field in question.Fields)
        {
            var qState = new AwApprovalQuestionState
            {
                Id = field.Id,
                Prompt = field.Prompt ?? string.Empty,
                MultiSelect = field.MultiSelect,
                AllowFreeText = field.AllowFreeText,
            };
            foreach (var choice in field.Choices)
            {
                qState.Options.Add(new AwChoiceItem(
                    Id: choice.Id,
                    Label: string.IsNullOrWhiteSpace(choice.Label) ? choice.Id : choice.Label,
                    Description: choice.Detail));
            }

            card.Questions.Add(qState);
        }

        if (question.Fields.Count == 1)
        {
            card.QuestionPrompt = question.Fields[0].Prompt ?? string.Empty;
        }

        card.OnSubmitAnswer = (_, answer) =>
        {
            var answers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (question.Fields.Count > 0 && !string.IsNullOrWhiteSpace(answer))
            {
                answers[question.Fields[0].Id] = [answer];
            }

            Discard(RespondQuestionAsync(entryId, answers));
        };
        card.OnSubmitAnswers = (_, answers) =>
        {
            var converted = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (k, v) in answers)
            {
                converted[k] = [.. v];
            }

            Discard(RespondQuestionAsync(entryId, converted));
        };
        card.OnReject = _ => Discard(RespondQuestionAsync(entryId, answers: null));
        card.OnDecline = _ => Discard(RespondQuestionAsync(entryId, answers: null));
        return card;
    }

    private void ApplyQueuedPrompts(IReadOnlyList<AcpQueuedPromptMessage>? prompts)
    {
        State.QueuedPrompts.QueuedPrompts.Clear();
        if (prompts is { Count: > 0 })
        {
            foreach (var q in prompts)
            {
                var preview = q.Text ?? string.Empty;
                State.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem(
                    Id: q.Id,
                    PreviewText: preview,
                    FullTooltip: preview,
                    AttachmentCount: q.Attachments?.Count ?? 0));
            }
        }

        State.Composer.HasQueuedPrompts = State.QueuedPrompts.QueuedPrompts.Count > 0;
    }

    private void ApplyTasks(IReadOnlyList<AcpWorkflowTaskMessage>? tasks)
    {
        State.ActivityTray.WorkflowTasks.Clear();
        if (tasks is { Count: > 0 })
        {
            foreach (var task in tasks)
            {
                State.ActivityTray.WorkflowTasks.Add(new AwWorkflowTaskItem(
                    Id: task.Id,
                    DisplayId: task.Id,
                    DisplayTitle: task.Title,
                    Status: task.Status,
                    ActiveForm: task.ActiveForm,
                    Owner: task.Owner));
            }
        }

        State.ActivityTray.NotifyDerivedChanged();
    }

    private void ApplySubagents(IReadOnlyList<AcpSubagentMessage>? subagents)
    {
        var rows = State.ActivityTray.Subagents;
        var count = subagents?.Count ?? 0;
        for (var i = 0; i < count; i++)
        {
            var row = ToSubagentRow(subagents![i]);
            if (i < rows.Count)
            {
                rows[i] = row;
            }
            else
            {
                rows.Add(row);
            }
        }

        while (rows.Count > count)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        State.ActivityTray.NotifyDerivedChanged();
        SyncElapsedTimer();
    }

    private AwSubagentActivityItem ToSubagentRow(AcpSubagentMessage subagent) =>
        new(subagent.Id, subagent.AgentType, State.AgentId, subagent.StartedAt)
        {
            Description = subagent.Description ?? string.Empty,
            Prompt = subagent.Prompt,
            Model = subagent.Model,
            WorktreeIsolation = subagent.WorktreeIsolation,
            IsBackground = subagent.IsBackground,
            State = subagent.Status switch
            {
                "completed" or "done" => SubagentState.Done,
                "failed" => SubagentState.Failed,
                "interrupted" or "cancelled" => SubagentState.Interrupted,
                _ => SubagentState.Running,
            },
            EndedAt = subagent.EndedAt,
            LastAction = subagent.LastAction ?? string.Empty,
            Summary = subagent.Summary,
            Steps = [.. (subagent.Steps ?? []).Select(static s => new AwSubagentStep(s.Id, s.ToolName, s.Target ?? string.Empty, s.Kind, s.Status))],
        };

    /// <summary>Counts the time of running subagents here; the host only reports what changes about them.</summary>
    private void SyncElapsedTimer()
    {
        var needed = !_disposed && _dispatcher is not null && State.ActivityTray.Subagents.Any(static s => s.IsRunning);
        if (needed)
        {
            _elapsedTimer ??= TimeProvider.System.CreateTimer(
                static state => ((AwConversationAdapter)state!).PostElapsed(),
                this,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(1));
        }
        else
        {
            _elapsedTimer?.Dispose();
            _elapsedTimer = null;
        }
    }

    private void PostElapsed()
    {
        if (_dispatcher is { IsShutDown: false } dispatcher)
        {
            dispatcher.Post(() =>
            {
                if (!_disposed)
                {
                    State.ActivityTray.NotifyElapsedChanged();
                }
            });
        }
    }

    private void ApplyHandoffBanner(string? banner) =>
        State.ForkBannerText = string.IsNullOrEmpty(banner) ? null : AppLangResources.Get(AppLangResourceKind.AgentGuiForkPendingBanner);

    /// <summary>The host's levels, plus the one it is enforcing now if that is not among them, so the slider never misstates it.</summary>
    internal static IReadOnlyList<string>? OfferedPermissions(AcpComposerMessage composer)
    {
        if (composer.Permissions is not { Count: > 0 } offered)
        {
            return null;
        }

        var ids = offered.Select(static p => p.Id).ToList();
        if (!string.IsNullOrWhiteSpace(composer.Permission))
        {
            ids.Add(composer.Permission);
        }

        return ids;
    }

    private void ApplyComposer(AcpComposerMessage composer)
    {
        _syncingComposer = true;
        try
        {
            var picker = State.Composer.EnginePicker;
            if (composer.Models is { Count: > 0 })
            {
                _liveModels = composer.Models;
                picker.IsLoadingModels = false;
                var matched = ReplaceEngineModels(State.AgentId, composer.Models, composer.Model ?? State.Composer.SelectedModelId);
                if (matched is not null)
                {
                    State.Composer.SetSelectedModel(matched.Id, matched.Label, matched.ModelIconKey ?? State.AgentId, suppressTransportSync: true);
                    picker.SelectedEngineId = State.AgentId;
                    picker.SelectModel(matched.Id, State.AgentId);
                    picker.PreviewEffortModelLabel = matched.Label;
                    picker.PreviewEffortModelIconKey = matched.ModelIconKey ?? State.AgentId;
                    State.Composer.ShowModelSelector = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(composer.Model))
            {
                State.Composer.SetSelectedModel(composer.Model, composer.Model, State.AgentId, suppressTransportSync: true);
            }

            State.Composer.SetSupportedPermissions(OfferedPermissions(composer));
            if (!string.IsNullOrWhiteSpace(composer.Permission))
            {
                State.Composer.SelectPermission(MapFromCorePermission(composer.Permission));
            }

            State.Composer.ShowPermissionSelector = composer.Permissions is null || composer.Permissions.Count > 0;

            State.Composer.ModeChoices.Clear();
            State.Composer.ShowModeSelector = composer.Modes is { Count: > 1 };
            if (composer.Modes is { Count: > 1 })
            {
                foreach (var m in composer.Modes)
                {
                    var label = string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label;
                    var isSelected = string.Equals(m.Id, composer.Mode, StringComparison.OrdinalIgnoreCase);
                    State.Composer.ModeChoices.Add(new AwChoiceItem(
                        Id: m.Id,
                        Label: label,
                        Description: m.Detail,
                        IsSelected: isSelected));
                    if (isSelected)
                    {
                        State.Composer.SelectedModeId = m.Id;
                        State.Composer.SelectedModeLabel = label;
                    }
                }
            }

            _effortOptionIds.Clear();
            State.Composer.EffortLabels.Clear();
            picker.EffortLabels.Clear();
            if (composer.Efforts is { Count: > 0 })
            {
                var selectedIdx = 0;
                for (var i = 0; i < composer.Efforts.Count; i++)
                {
                    var eff = composer.Efforts[i];
                    var label = string.IsNullOrWhiteSpace(eff.Label) ? eff.Id : eff.Label;
                    _effortOptionIds.Add(eff.Id);
                    State.Composer.EffortLabels.Add(label);
                    picker.EffortLabels.Add(label);
                    if (!string.IsNullOrWhiteSpace(composer.Effort)
                        && string.Equals(eff.Id, composer.Effort, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                    }
                }

                State.Composer.SelectedEffortIndex = selectedIdx;
                picker.EffortIndex = selectedIdx;
                State.Composer.ShowEffortSelector = true;
            }
            else
            {
                State.Composer.ShowEffortSelector = false;
            }

            State.Composer.ShowFastToggle = composer.ShowFastToggle == true;
            picker.SupportsFastMode = composer.ShowFastToggle == true;
            State.Composer.FastMode = composer.FastMode == true;
            picker.FastMode = composer.FastMode == true;
            State.Composer.ShowThinkingToggle = composer.ShowThinkingToggle == true;
            picker.SupportsThinkingToggle = composer.ShowThinkingToggle == true;
            State.Composer.ThinkingEnabled = composer.ThinkingEnabled ?? true;
            picker.ThinkingEnabled = composer.ThinkingEnabled ?? true;

            if (composer.CustomOptions is not null)
            {
                ApplyCustomOptions(composer.CustomOptions);
            }

            if (composer.Commands is not null)
            {
                ApplyCommands(composer.Commands);
            }

            State.Composer.PromptSuggestion = string.IsNullOrWhiteSpace(composer.PromptSuggestion) ? null : composer.PromptSuggestion;
        }
        finally
        {
            _syncingComposer = false;
        }
    }

    /// <summary>Shows the models of one agent, keeping the pinned ones pinned. Returns the selected model.</summary>
    private AwEngineModelItem? ReplaceEngineModels(string engineId, IReadOnlyList<AcpOptionMessage> models, string? selectedModelId)
    {
        var picker = State.Composer.EnginePicker;
        var pinnedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = picker.Models.Count - 1; i >= 0; i--)
        {
            var existing = picker.Models[i];
            if (string.Equals(existing.EngineId, engineId, StringComparison.OrdinalIgnoreCase))
            {
                if (existing.IsPinned)
                {
                    pinnedIds.Add(existing.Id);
                }

                picker.Models.RemoveAt(i);
            }
        }

        AwEngineModelItem? matched = null;
        var firstIndex = IsRunningAgent(engineId) ? 0 : picker.Models.Count;
        var insertIndex = firstIndex;
        foreach (var model in models)
        {
            if (string.IsNullOrWhiteSpace(model.Id))
            {
                continue;
            }

            var label = string.IsNullOrWhiteSpace(model.Label) ? model.Id : model.Label;
            var isSelected = matched is null
                && !string.IsNullOrWhiteSpace(selectedModelId)
                && string.Equals(model.Id, selectedModelId, StringComparison.OrdinalIgnoreCase);
            var item = new AwEngineModelItem(
                Id: model.Id,
                EngineId: engineId,
                Label: label,
                Description: model.Detail,
                Meta: model.Meta,
                ModelIconKey: ModelIcons.KeyFor(model.Id) ?? ModelIcons.KeyFor(label) ?? engineId,
                IsPinned: pinnedIds.Contains(model.Id) || IsModelPinned?.Invoke(engineId, model.Id) == true,
                IsSelected: isSelected);
            picker.Models.Insert(insertIndex++, item);
            if (isSelected)
            {
                matched = item;
            }
        }

        // Only the running agent always has a model; the list of another one is a preview nothing is chosen from yet.
        if (matched is null && insertIndex > firstIndex && selectedModelId is not null)
        {
            matched = picker.Models[firstIndex] with { IsSelected = true };
            picker.Models[firstIndex] = matched;
        }

        return matched;
    }

    private void ApplyCustomOptions(IReadOnlyList<AcpCustomOptionMessage> options)
    {
        ClearCustomOptions();
        foreach (var option in options)
        {
            if (string.IsNullOrWhiteSpace(option.Id))
            {
                continue;
            }

            var item = new AwCustomConfigOption
            {
                Id = option.Id,
                Name = string.IsNullOrWhiteSpace(option.Name) ? option.Id : option.Name,
                Description = option.Description,
                IsBoolean = option.IsBoolean,
                BoolValue = option.BoolValue,
                SelectedChoiceId = option.SelectedValue ?? string.Empty,
            };
            foreach (var choice in option.Choices ?? [])
            {
                item.Choices.Add(new AwChoiceItem(
                    Id: choice.Id,
                    Label: string.IsNullOrWhiteSpace(choice.Label) ? choice.Id : choice.Label,
                    Description: choice.Detail,
                    IsSelected: string.Equals(choice.Id, option.SelectedValue, StringComparison.Ordinal)));
            }

            item.PropertyChanged += HandleCustomOptionChanged;
            State.Composer.CustomConfigOptions.Add(item);
        }
    }

    private void ClearCustomOptions()
    {
        foreach (var option in State.Composer.CustomConfigOptions)
        {
            option.PropertyChanged -= HandleCustomOptionChanged;
        }

        State.Composer.CustomConfigOptions.Clear();
    }

    private void HandleCustomOptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncingComposer || sender is not AwCustomConfigOption option)
        {
            return;
        }

        if (option.IsBoolean && e.PropertyName == nameof(AwCustomConfigOption.BoolValue))
        {
            _ = SetOptionAsync(AcpOptionKinds.Custom, option.BoolValue ? "true" : "false", option.Id);
        }
        else if (!option.IsBoolean && e.PropertyName == nameof(AwCustomConfigOption.SelectedChoiceId))
        {
            _ = SetOptionAsync(AcpOptionKinds.Custom, option.SelectedChoiceId, option.Id);
        }
    }

    private void ApplyCommands(IReadOnlyList<AcpSlashCommandMessage> commands)
    {
        var picker = State.Composer.MentionPicker;
        for (var i = picker.AllItems.Count - 1; i >= 0; i--)
        {
            if (picker.AllItems[i].Category == AwMentionCategory.Commands)
            {
                picker.AllItems.RemoveAt(i);
            }
        }

        foreach (var command in commands)
        {
            if (string.IsNullOrWhiteSpace(command.Name))
            {
                continue;
            }

            var name = command.Name.TrimStart('/');
            picker.AllItems.Add(new AwMentionRow(
                Id: "cmd:" + name,
                Title: "/" + name,
                InsertText: "/" + name + " ",
                Category: AwMentionCategory.Commands,
                Subtitle: command.Description));
        }

        picker.NotifySlashCommandsChanged();
    }

    private void ApplyTelemetry(AcpTelemetryMessage telemetry) =>
        AwRemoteTelemetry.Apply(State, telemetry);

    private void HandleComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || _syncingComposer || State.Composer.IsSuppressingModelTransportSync)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(AwComposerState.SelectedModelId) when !string.IsNullOrWhiteSpace(State.Composer.SelectedModelId):
                _ = SetOptionAsync(AcpOptionKinds.Model, State.Composer.SelectedModelId);
                break;

            case nameof(AwComposerState.SelectedPermissionId) when !string.IsNullOrWhiteSpace(State.Composer.SelectedPermissionId):
                _ = SetOptionAsync(AcpOptionKinds.Permission, MapToCorePermission(State.Composer.SelectedPermissionId));
                break;

            case nameof(AwComposerState.SelectedModeId) when !string.IsNullOrWhiteSpace(State.Composer.SelectedModeId):
                _ = SetOptionAsync(AcpOptionKinds.Mode, State.Composer.SelectedModeId);
                break;

            case nameof(AwComposerState.SelectedEffortIndex):
                if (State.Composer.SelectedEffortIndex >= 0 && State.Composer.SelectedEffortIndex < _effortOptionIds.Count)
                {
                    _ = SetOptionAsync(AcpOptionKinds.Effort, _effortOptionIds[State.Composer.SelectedEffortIndex]);
                }

                break;

            case nameof(AwComposerState.FastMode):
                _ = SetOptionAsync(AcpOptionKinds.Fast, State.Composer.FastMode ? "true" : "false");
                break;

            case nameof(AwComposerState.ThinkingEnabled):
                _ = SetOptionAsync(AcpOptionKinds.Thinking, State.Composer.ThinkingEnabled ? "true" : "false");
                break;
        }
    }

    private Task RespondPermissionAsync(string entryId, string? optionId) =>
        InvokeAsync(ct => Endpoint.RespondAsync(
            new AcpRespondMessage { ItemId = ItemId, EntryId = entryId, OptionId = optionId },
            ct));

    private Task RespondQuestionAsync(string entryId, Dictionary<string, List<string>>? answers) =>
        InvokeAsync(ct => Endpoint.RespondAsync(
            new AcpRespondMessage { ItemId = ItemId, EntryId = entryId, Answers = answers },
            ct));

    private Task SetOptionAsync(string kind, string value, string? configId = null) =>
        string.IsNullOrWhiteSpace(value)
            ? Task.CompletedTask
            : InvokeAsync(ct => Endpoint.SetOptionAsync(
                new AcpSetOptionMessage { ItemId = ItemId, Kind = kind, Value = value, ConfigId = configId },
                ct));

    private Task ManageQueueAsync(string action, string? promptId) =>
        InvokeAsync(ct => Endpoint.ManageQueueAsync(
            new AcpQueueActionMessage { ItemId = ItemId, Action = action, PromptId = promptId },
            ct));

    private static void Discard(Task _)
    {
    }

    private void PostToUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.IsShutDown)
        {
            action();
            return;
        }

        _dispatcher.Post(action);
    }

    protected void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess() || _dispatcher.IsShutDown)
        {
            action();
            return;
        }

        _dispatcher.Post(action);
    }

    private static string MapToolStatus(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "completed" or "done" => "done",
            "failed" or "error" => "failed",
            _ => "running",
        };

    private static string MapFromCorePermission(string permission) => permission.Trim().ToLowerInvariant() switch
    {
        "acceptedits" or "accept_edits" or "auto_edit" => "acceptEdits",
        "plan" => "plan",
        "auto" => "auto",
        "dontask" or "dont_ask" => "dontAsk",
        "full" or "full_access" or "bypasspermissions" => "bypassPermissions",
        _ => "default",
    };

    private static string MapToCorePermission(string permission) => permission.Trim().ToLowerInvariant() switch
    {
        "acceptedits" or "accept_edits" or "auto_edit" => PermissionModes.AcceptEdits,
        "plan" => PermissionModes.Plan,
        "auto" => PermissionModes.Auto,
        "dontask" or "dont_ask" => PermissionModes.DontAsk,
        "full" or "full_access" or "bypasspermissions" => PermissionModes.Full,
        _ => PermissionModes.Default,
    };

    private static string BuildEntryMarkdown(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Markdown, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append("\n\n");
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.Text))
        {
            return entry.Text;
        }

        return entry.ErrorText ?? string.Empty;
    }

    private static string BuildEntryThinking(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return entry.Thought ?? string.Empty;
    }
}
