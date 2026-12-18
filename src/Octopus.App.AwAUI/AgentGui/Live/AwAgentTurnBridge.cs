using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Octopus.Acp.Client;
using Octopus.Acp.Protocol;
using Octopus.App.AwAUI.Platform;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using StreamMark.AwAUI;
using StreamMark.AwAUI.Extensions;

namespace Octopus.App.AwAUI.AgentGui.Live;

/// <summary>
/// Unified FIFO event pump and state mutator bridging <see cref="AcpRuntimeEvent"/> streams and interactive
/// approval callbacks into <see cref="AwAgentGuiTabState"/> without rebuilding parent timeline containers.
/// Implements turn/idle epoch tracking, #405 trailing late-event dropping, streaming <see cref="MarkdownStream"/>
/// updates, tool/diff/terminal projection, Plan/Tool/UserInput/URL approval cards with timeout/cancellation,
/// and full <see cref="AwActivityTrayState"/> lifecycle management.
/// </summary>
public sealed class AwAgentTurnBridge : IDisposable
{
    private enum QueuedEventKind
    {
        TextDelta,
        ToolStdoutDelta,
        RuntimeEvent,
        BarrierAction,
    }

    private sealed class QueuedUiEvent
    {
        public QueuedEventKind Kind;
        public long SessionGeneration;
        public long TurnEpoch;
        public bool IsTurnScoped;
        public string? Channel;
        public string? MessageId;
        public string? SessionId;
        public string? ToolCallId;
        public bool IsTerminalOutput;
        public StringBuilder? TextBuffer;
        public AcpRuntimeEvent? RuntimeEvent;
        public Action? BarrierAction;
    }

    private sealed class PendingApprovalEntry
    {
        public required AwApprovalCardState Card { get; init; }

        public required Action<string> CancelAction { get; init; }
    }

    private readonly AwAgentGuiTabState _state;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly MarkdownServices _markdownServices;
    private readonly TimeProvider _timeProvider;
    private readonly object _queueGate = new();
    private readonly List<MarkdownStream> _ownedStreams = [];
    private readonly HashSet<string> _autonomousTurnTaskIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trackedSubagentToolIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _subagentChildSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingApprovalEntry> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Action> _pendingUrlServerCompletions = new(StringComparer.Ordinal);

    private List<QueuedUiEvent> _eventQueue = [];
    private List<QueuedUiEvent> _drainBuffer = [];
    private bool _flushPosted;

    private long _sessionGeneration;
    private long _turnEpochCounter;
    private long _currentTurnEpoch;
    private long _uiActiveTurnEpoch;
    private long _cancelledTurnEpoch;
    private int _protocolVersion = AcpProtocolConstants.DefaultPreferredProtocolVersion;
    private bool _v2AutonomousTurnActive;
    private bool _hasSettledTurn;
    private long _droppedTrailingEventCount;
    private int _sequenceCounter;

    private AwTimelineMessageItem? _activeAssistantItem;
    private StringBuilder? _activeMarkdownBuffer;
    private StringBuilder? _activeThinkingBuffer;
    private bool _disposed;

    public AwAgentTurnBridge(
        AwAgentGuiTabState state,
        AwUiDispatcher? dispatcher = null,
        MarkdownServices? markdownServices = null,
        TimeProvider? timeProvider = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _dispatcher = dispatcher;
        _markdownServices = markdownServices ?? AwMarkdownServicesFactory.Shared;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Maximum time an interactive approval card waits before timing out and cancelling cleanly.</summary>
    public TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Optional predicate marking first-party tool calls auto-approved without prompting the user.</summary>
    public Func<AcpToolCallUpdate, bool>? AutoApproveToolCall { get; set; }

    /// <summary>Current session generation stamped onto incoming runtime events.</summary>
    public long SessionGeneration => Volatile.Read(ref _sessionGeneration);

    /// <summary>True while a user prompt turn or autonomous agent turn is actively running.</summary>
    public bool IsTurnActive =>
        Volatile.Read(ref _currentTurnEpoch) != 0
        || _uiActiveTurnEpoch != 0
        || _v2AutonomousTurnActive
        || _autonomousTurnTaskIds.Count > 0;

    /// <summary>Count of trailing or stale-epoch root-session events discarded by the #405 guard.</summary>
    public long DroppedTrailingEventCount => Interlocked.Read(ref _droppedTrailingEventCount);

    /// <summary>Currently unresolved approval cards awaiting user decision, timeout, or cancellation.</summary>
    public IReadOnlyList<AwApprovalCardState> PendingApprovals =>
        _pendingApprovals.Values.Select(static e => e.Card).ToList();

    /// <summary>Starts a new transport session generation and resets per-session tracking state.</summary>
    public long BeginSession(int protocolVersion)
    {
        var generation = Interlocked.Increment(ref _sessionGeneration);
        Volatile.Write(ref _protocolVersion, protocolVersion > 0 ? protocolVersion : AcpProtocolConstants.DefaultPreferredProtocolVersion);
        Volatile.Write(ref _currentTurnEpoch, 0);
        Volatile.Write(ref _cancelledTurnEpoch, 0);

        RunOnUiSync(() =>
        {
            _uiActiveTurnEpoch = 0;
            _v2AutonomousTurnActive = false;
            _hasSettledTurn = false;
            _autonomousTurnTaskIds.Clear();
            _trackedSubagentToolIds.Clear();
            _subagentChildSessions.Clear();
            _activeAssistantItem = null;
            _activeMarkdownBuffer = null;
            _activeThinkingBuffer = null;
            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
        });

        return generation;
    }

    /// <summary>Applies initial session modes, models, config options, and slash commands to <see cref="AwComposerState"/>.</summary>
    public void ApplySessionStart(AcpSessionStartResult start, string? sourceLabel = null, int? protocolVersion = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (protocolVersion is { } pv && pv > 0)
        {
            Volatile.Write(ref _protocolVersion, pv);
        }

        RunOnUiSync(() =>
        {
            if (!string.IsNullOrWhiteSpace(sourceLabel))
            {
                _state.SourceLabel = sourceLabel;
            }

            _state.AcpProtocolBadgeText = Volatile.Read(ref _protocolVersion) >= 2 ? "ACP v2" : "ACP";

            if (start.Modes is { } modes)
            {
                ApplyModesOnUi(modes);
            }

            if (start.Models is { } models)
            {
                ApplyModelsOnUi(models);
            }

            if (start.ConfigOptions.Count > 0)
            {
                ApplyConfigOptionsOnUi(start.ConfigOptions);
            }

            if (start.AvailableCommands is { Count: > 0 } commands)
            {
                ApplyCommandsOnUi(commands);
            }

            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
        });
    }

    /// <summary>
    /// Opens a new user turn on the UI timeline, appends the visible user message and a fresh streaming
    /// assistant message backed by a live <see cref="MarkdownStream"/>, and returns the new turn epoch.
    /// </summary>
    public long BeginUserTurn(string visibleUserText, IReadOnlyList<AwAttachmentChip>? attachments = null)
    {
        var epoch = Interlocked.Increment(ref _turnEpochCounter);
        Volatile.Write(ref _currentTurnEpoch, epoch);

        RunOnUiSync(() =>
        {
            // Settle any autonomous lingering turn before opening the explicit user turn.
            _v2AutonomousTurnActive = false;
            CloseLingeringAssistantOnUi();

            var timestamp = FormatTimestamp();
            var userMsg = new AwTimelineMessageItem
            {
                Id = NextId("msg-user"),
                Kind = AwTimelineItemKind.User,
                AuthorName = "You",
                Text = visibleUserText,
                TimestampText = timestamp,
            };

            if (attachments is { Count: > 0 })
            {
                foreach (var chip in attachments)
                {
                    userMsg.Attachments.Add(chip with { CanRemove = false });
                }
            }

            var stream = AwMarkdownServicesFactory.CreateStream(_markdownServices, smooth: true);
            _ownedStreams.Add(stream);

            var assistantMsg = new AwTimelineMessageItem
            {
                Id = NextId("msg-assistant"),
                Kind = AwTimelineItemKind.Assistant,
                AgentId = _state.AgentId,
                AuthorName = _state.AgentName,
                TimestampText = timestamp,
                MarkdownStream = stream,
                IsStreaming = true,
            };

            _state.Messages.Add(userMsg);
            _state.Messages.Add(assistantMsg);

            _activeAssistantItem = assistantMsg;
            _activeMarkdownBuffer = new StringBuilder();
            _activeThinkingBuffer = new StringBuilder();
            _uiActiveTurnEpoch = epoch;
            _state.IsBusy = true;
            _state.Composer.IsTurnActive = true;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking);
        });

        return epoch;
    }

    /// <summary>Drains remaining events for <paramref name="epoch"/> and settles the turn into idle state.</summary>
    public void EndUserTurn(long epoch, AcpPromptResult? result = null)
    {
        // Flush any events queued before EndUserTurn while the turn epoch is still open on UI.
        RunOnUiSync(() =>
        {
            DrainEventQueueOnUi();

            if (_uiActiveTurnEpoch == epoch)
            {
                _uiActiveTurnEpoch = 0;
            }

            if (Volatile.Read(ref _currentTurnEpoch) == epoch)
            {
                Volatile.Write(ref _currentTurnEpoch, 0);
            }

            _hasSettledTurn = true;
            CompleteActiveAssistantOnUi(removeIfEmpty: false);

            if (result?.Usage is { TotalTokens: > 0 } usage)
            {
                _state.Composer.ContextUsageText = $"{usage.TotalTokens.ToString(CultureInfo.InvariantCulture)} tok";
            }

            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
        });
    }

    /// <summary>Marks <paramref name="epoch"/> cancelled so late events are dropped and settles the active turn.</summary>
    public void CancelUserTurn(long epoch, string? reason = null)
    {
        if (epoch > 0)
        {
            Volatile.Write(ref _cancelledTurnEpoch, epoch);
            if (Volatile.Read(ref _currentTurnEpoch) == epoch)
            {
                Volatile.Write(ref _currentTurnEpoch, 0);
            }
        }
        else
        {
            var active = Interlocked.Exchange(ref _currentTurnEpoch, 0);
            if (active > 0)
            {
                Volatile.Write(ref _cancelledTurnEpoch, active);
            }
        }

        CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));

        RunOnUiSync(() =>
        {
            _uiActiveTurnEpoch = 0;
            _v2AutonomousTurnActive = false;
            _hasSettledTurn = true;
            CompleteActiveAssistantOnUi(removeIfEmpty: false);

            var interruptedText = string.IsNullOrWhiteSpace(reason)
                ? AppLangResources.Get(AppLangResourceKind.AgentGuiInterruptedTurnMessage)
                : reason;

            _state.Messages.Add(new AwTimelineMessageItem
            {
                Id = NextId("msg-interrupted"),
                Kind = AwTimelineItemKind.Interrupted,
                Text = interruptedText,
                TimestampText = FormatTimestamp(),
            });

            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
        });
    }

    /// <summary>Appends an error banner to the timeline and resets busy state when a turn fails.</summary>
    public void FailUserTurn(long epoch, string errorMessage)
    {
        if (epoch > 0 && Volatile.Read(ref _currentTurnEpoch) == epoch)
        {
            Volatile.Write(ref _currentTurnEpoch, 0);
        }

        CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));

        RunOnUiSync(() =>
        {
            DrainEventQueueOnUi();
            if (_uiActiveTurnEpoch == epoch)
            {
                _uiActiveTurnEpoch = 0;
            }

            _hasSettledTurn = true;
            CompleteActiveAssistantOnUi(removeIfEmpty: false);

            _state.Messages.Add(new AwTimelineMessageItem
            {
                Id = NextId("msg-error"),
                Kind = AwTimelineItemKind.Error,
                Text = errorMessage,
                TimestampText = FormatTimestamp(),
            });

            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError);
        });
    }

    /// <summary>Enqueues an <see cref="AcpRuntimeEvent"/> into the unified FIFO pump.</summary>
    public void EnqueueEvent(AcpRuntimeEvent evt, long? sessionGenerationOverride = null)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (_disposed)
        {
            return;
        }

        var generation = sessionGenerationOverride ?? Volatile.Read(ref _sessionGeneration);
        var turnScoped = IsTurnScopedEvent(evt);
        var epoch = turnScoped ? Volatile.Read(ref _currentTurnEpoch) : 0;

        if (evt is AcpTextDeltaEvent textDelta)
        {
            EnqueueTextDelta(textDelta, epoch, generation, turnScoped);
            return;
        }

        if (evt is AcpToolCallEvent toolCall && IsPureStdoutDeltaToolCall(toolCall))
        {
            EnqueueToolStdoutDelta(toolCall, epoch, generation, turnScoped);
            return;
        }

        EnqueueRuntimeEvent(evt, epoch, generation, turnScoped);
    }

    /// <summary>Flushes all queued events synchronously on the UI thread.</summary>
    public void FlushPendingEvents()
    {
        RunOnUiSync(DrainEventQueueOnUi);
    }

    /// <summary>Dismisses a single background async activity row from <see cref="AwActivityTrayState"/>.</summary>
    public bool DismissBackgroundActivity(string id)
    {
        var removed = false;
        RunOnUiSync(() => removed = _state.ActivityTray.DismissBackgroundActivity(id));
        return removed;
    }

    /// <summary>Clears all background async activities from <see cref="AwActivityTrayState"/>.</summary>
    public void ClearBackgroundActivities()
    {
        RunOnUiSync(() => _state.ActivityTray.ClearBackgroundActivities());
    }

    /// <summary>Handles an ACP permission or plan approval request by rendering an interactive approval card.</summary>
    public async Task<string?> HandlePermissionRequestAsync(AcpPermissionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var isPlan = request.IsPlanApproval
            || string.Equals(request.ToolCall.Name, "ExitPlanMode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.ToolCall.WorkflowAction, "exit_plan", StringComparison.OrdinalIgnoreCase);

        var requireManualApproval = isPlan || !string.IsNullOrWhiteSpace(request.WarningMessage);
        if (!requireManualApproval)
        {
            if (AutoApproveToolCall?.Invoke(request.ToolCall) == true)
            {
                return SelectAllowOptionId(request.Options);
            }

            var normalizedMode = NormalizePermissionMode(_state.Composer.SelectedPermissionId);
            var autoOption = AcpPermissionCoordinator.TryAutoSelectOptionId(
                request,
                normalizedMode,
                AcpPermissionStrategy.ClientApproval,
                requireManualApproval: false);
            if (!string.IsNullOrEmpty(autoOption))
            {
                return autoOption;
            }
        }

        var cardId = string.IsNullOrWhiteSpace(request.RequestId) ? NextId("approval") : request.RequestId;
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var card = new AwApprovalCardState
        {
            Id = cardId,
            Kind = isPlan ? AwApprovalKind.Plan : AwApprovalKind.ToolPermission,
            Title = isPlan
                ? AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle)
                : (request.ToolCall.Title ?? request.ToolCall.Name ?? AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionTitle)),
            Description = BuildPermissionDescription(request, isPlan),
            ToolName = request.ToolCall.Name ?? request.ToolCall.Title ?? string.Empty,
            ToolArguments = BuildToolArgumentsPreview(request.ToolCall),
        };

        if (isPlan)
        {
            PopulatePlanSteps(card, request.PlanMarkdown ?? request.ToolCall.PlanMarkdown);
        }

        card.OnApprove = c =>
        {
            var allowId = SelectAllowOptionId(request.Options);
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone));
            _pendingApprovals.TryRemove(cardId, out _);
            tcs.TrySetResult(allowId);
        };

        card.OnReject = c =>
        {
            var rejectId = SelectRejectOptionId(request.Options);
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));
            _pendingApprovals.TryRemove(cardId, out _);
            tcs.TrySetResult(rejectId);
        };

        return await RunApprovalCardAsync(card, tcs, fallbackOnCancelOrTimeout: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Handles an ACP structured user question request.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> HandleQuestionRequestAsync(
        AcpQuestionRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = await HandleFormElicitationRequestAsync(request, cancellationToken).ConfigureAwait(false);
        return response.Action == AcpElicitationAction.Accept ? response.Answers : null;
    }

    /// <summary>Handles an ACP form elicitation (<c>elicitation/create</c> mode=form) request.</summary>
    public async Task<AcpFormElicitationResponse> HandleFormElicitationRequestAsync(
        AcpQuestionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cardId = !string.IsNullOrWhiteSpace(request.RequestId)
            ? request.RequestId
            : (!string.IsNullOrWhiteSpace(request.ElicitationId) ? request.ElicitationId : NextId("question"));

        var firstQuestion = request.Questions.FirstOrDefault();
        var tcs = new TaskCompletionSource<AcpFormElicitationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        var card = new AwApprovalCardState
        {
            Id = cardId,
            Kind = AwApprovalKind.UserInput,
            Title = !string.IsNullOrWhiteSpace(request.Title)
                ? request.Title
                : AppLangResources.Get(AppLangResourceKind.AgentGuiStatusWaiting),
            Description = request.Questions.Count > 1
                ? string.Join("\n", request.Questions.Skip(1).Select(static q => q.Prompt))
                : string.Empty,
            QuestionPrompt = firstQuestion?.Prompt ?? request.Title,
            FreeTextAnswer = firstQuestion?.DefaultValue ?? string.Empty,
        };

        if (firstQuestion is not null)
        {
            foreach (var opt in firstQuestion.Options)
            {
                card.QuestionOptions.Add(string.IsNullOrWhiteSpace(opt.Label) ? opt.Id : opt.Label);
            }
        }

        card.OnSubmitAnswer = (c, answer) =>
        {
            var resolvedAnswer = answer ?? string.Empty;
            var map = BuildQuestionAnswerMap(request, resolvedAnswer);
            CompleteApprovalCard(c, string.IsNullOrWhiteSpace(resolvedAnswer) ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone) : resolvedAnswer);
            _pendingApprovals.TryRemove(cardId, out _);
            tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Accept, map));
        };

        card.OnApprove = c =>
        {
            var answer = !string.IsNullOrWhiteSpace(c.FreeTextAnswer) ? c.FreeTextAnswer : c.SelectedOption;
            c.OnSubmitAnswer?.Invoke(c, answer);
        };

        card.OnReject = c =>
        {
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiQuestionCancel));
            _pendingApprovals.TryRemove(cardId, out _);
            tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Decline));
        };

        return await RunApprovalCardAsync(
            card,
            tcs,
            fallbackOnCancelOrTimeout: new AcpFormElicitationResponse(AcpElicitationAction.Cancel),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Handles an ACP URL elicitation (<c>elicitation/create</c> mode=url) request.</summary>
    public async Task<AcpElicitationAction> HandleUrlElicitationRequestAsync(
        AcpUrlElicitationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cardId = !string.IsNullOrWhiteSpace(request.RequestId)
            ? request.RequestId
            : (!string.IsNullOrWhiteSpace(request.ElicitationId) ? request.ElicitationId : NextId("url-auth"));

        var tcs = new TaskCompletionSource<AcpElicitationAction>(TaskCreationOptions.RunContinuationsAsynchronously);

        var card = new AwApprovalCardState
        {
            Id = cardId,
            Kind = AwApprovalKind.UrlAuth,
            Title = AppLangResources.Get(AppLangResourceKind.AgentGuiAuthRequiredTitle),
            Description = request.Message,
            Url = request.Url,
        };

        card.OnApprove = c =>
        {
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone));
            _pendingApprovals.TryRemove(cardId, out _);
            if (!string.IsNullOrWhiteSpace(request.ElicitationId))
            {
                _pendingUrlServerCompletions.TryRemove(request.ElicitationId, out _);
            }

            tcs.TrySetResult(AcpElicitationAction.Accept);
        };

        card.OnReject = c =>
        {
            CompleteApprovalCard(c, AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));
            _pendingApprovals.TryRemove(cardId, out _);
            if (!string.IsNullOrWhiteSpace(request.ElicitationId))
            {
                _pendingUrlServerCompletions.TryRemove(request.ElicitationId, out _);
            }

            tcs.TrySetResult(AcpElicitationAction.Decline);
        };

        if (!string.IsNullOrWhiteSpace(request.ElicitationId))
        {
            _pendingUrlServerCompletions[request.ElicitationId] = () => card.OnApprove?.Invoke(card);
        }

        try
        {
            return await RunApprovalCardAsync(
                card,
                tcs,
                fallbackOnCancelOrTimeout: AcpElicitationAction.Cancel,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(request.ElicitationId))
            {
                _pendingUrlServerCompletions.TryRemove(request.ElicitationId, out _);
            }
        }
    }

    /// <summary>Programmatically approves a pending approval card by id (or the first pending card when null).</summary>
    public bool TryApprove(string? cardId = null)
    {
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() => card.OnApprove?.Invoke(card));
        return true;
    }

    /// <summary>Programmatically rejects a pending approval card by id (or the first pending card when null).</summary>
    public bool TryReject(string? cardId = null)
    {
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() => card.OnReject?.Invoke(card));
        return true;
    }

    /// <summary>Programmatically submits a user input answer for a pending question card.</summary>
    public bool TrySubmitAnswer(string answer, string? cardId = null)
    {
        if (!TryFindPendingCard(cardId, out var card))
        {
            return false;
        }

        RunOnUiSync(() =>
        {
            card.FreeTextAnswer = answer;
            card.OnSubmitAnswer?.Invoke(card, answer);
        });
        return true;
    }

    /// <summary>Cancels all currently pending approval cards with the supplied resolution label.</summary>
    public void CancelAllPendingApprovals(string? resolutionText = null)
    {
        var label = string.IsNullOrWhiteSpace(resolutionText)
            ? AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel)
            : resolutionText;

        foreach (var key in _pendingApprovals.Keys.ToArray())
        {
            if (_pendingApprovals.TryRemove(key, out var entry))
            {
                entry.CancelAction(label);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelAllPendingApprovals();

        RunOnUiSync(() =>
        {
            CompleteActiveAssistantOnUi(removeIfEmpty: false);
            foreach (var stream in _ownedStreams)
            {
                stream.Dispose();
            }

            _ownedStreams.Clear();
        });
    }

    private async Task<TResult> RunApprovalCardAsync<TResult>(
        AwApprovalCardState card,
        TaskCompletionSource<TResult> tcs,
        TResult fallbackOnCancelOrTimeout,
        CancellationToken cancellationToken)
    {
        _pendingApprovals[card.Id] = new PendingApprovalEntry
        {
            Card = card,
            CancelAction = label =>
            {
                RunOnUiSync(() => CompleteApprovalCard(card, label));
                tcs.TrySetResult(fallbackOnCancelOrTimeout);
            },
        };

        // Enqueue as a FIFO barrier so all preceding streaming text/tool calls materialize above the card.
        EnqueueBarrierAction(() =>
        {
            if (_disposed)
            {
                return;
            }

            _state.Messages.Add(new AwTimelineMessageItem
            {
                Id = NextId("msg-approval"),
                Kind = AwTimelineItemKind.Approval,
                Approval = card,
                TimestampText = FormatTimestamp(),
            });
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusWaiting);
        });

        using var timeoutCts = ApprovalTimeout > TimeSpan.Zero && ApprovalTimeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(ApprovalTimeout, _timeProvider)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        using var reg = linkedCts.Token.Register(() =>
        {
            var timedOut = timeoutCts?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested;
            var label = timedOut
                ? $"{AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel)} (timeout)"
                : AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel);

            if (_pendingApprovals.TryRemove(card.Id, out var entry))
            {
                entry.CancelAction(label);
            }
            else
            {
                tcs.TrySetResult(fallbackOnCancelOrTimeout);
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private bool TryFindPendingCard(string? cardId, [NotNullWhen(true)] out AwApprovalCardState? card)
    {
        if (!string.IsNullOrWhiteSpace(cardId))
        {
            if (_pendingApprovals.TryGetValue(cardId, out var exact))
            {
                card = exact.Card;
                return true;
            }

            card = null;
            return false;
        }

        foreach (var entry in _pendingApprovals.Values)
        {
            card = entry.Card;
            return true;
        }

        card = null;
        return false;
    }

    private static void CompleteApprovalCard(AwApprovalCardState card, string resolutionText)
    {
        if (card.IsResolved)
        {
            return;
        }

        card.IsResolved = true;
        card.ResolutionText = resolutionText;
    }

    private void EnqueueTextDelta(AcpTextDeltaEvent textDelta, long turnEpoch, long sessionGeneration, bool isTurnScoped)
    {
        if (string.IsNullOrEmpty(textDelta.Text))
        {
            return;
        }

        var shouldPost = false;
        lock (_queueGate)
        {
            if (_eventQueue.Count > 0
                && _eventQueue[^1] is { Kind: QueuedEventKind.TextDelta } last
                && last.SessionGeneration == sessionGeneration
                && last.TurnEpoch == turnEpoch
                && last.IsTurnScoped == isTurnScoped
                && string.Equals(last.Channel, textDelta.Channel, StringComparison.Ordinal)
                && string.Equals(last.MessageId, textDelta.MessageId, StringComparison.Ordinal)
                && string.Equals(last.SessionId, textDelta.SessionId, StringComparison.Ordinal))
            {
                last.TextBuffer?.Append(textDelta.Text);
            }
            else
            {
                _eventQueue.Add(new QueuedUiEvent
                {
                    Kind = QueuedEventKind.TextDelta,
                    SessionGeneration = sessionGeneration,
                    TurnEpoch = turnEpoch,
                    IsTurnScoped = isTurnScoped,
                    Channel = textDelta.Channel,
                    MessageId = textDelta.MessageId,
                    SessionId = textDelta.SessionId,
                    TextBuffer = new StringBuilder(textDelta.Text),
                });
            }

            if (!_flushPosted)
            {
                _flushPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            DispatchDrain();
        }
    }

    private void EnqueueToolStdoutDelta(AcpToolCallEvent toolCall, long turnEpoch, long sessionGeneration, bool isTurnScoped)
    {
        var delta = toolCall.Update.StdoutDelta;
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        var shouldPost = false;
        lock (_queueGate)
        {
            if (_eventQueue.Count > 0
                && _eventQueue[^1] is { Kind: QueuedEventKind.ToolStdoutDelta } last
                && last.SessionGeneration == sessionGeneration
                && last.TurnEpoch == turnEpoch
                && last.IsTurnScoped == isTurnScoped
                && last.IsTerminalOutput == toolCall.IsTerminalOutput
                && string.Equals(last.ToolCallId, toolCall.Update.ToolCallId, StringComparison.Ordinal)
                && string.Equals(last.SessionId, toolCall.SessionId, StringComparison.Ordinal))
            {
                last.TextBuffer?.Append(delta);
            }
            else
            {
                _eventQueue.Add(new QueuedUiEvent
                {
                    Kind = QueuedEventKind.ToolStdoutDelta,
                    SessionGeneration = sessionGeneration,
                    TurnEpoch = turnEpoch,
                    IsTurnScoped = isTurnScoped,
                    ToolCallId = toolCall.Update.ToolCallId,
                    SessionId = toolCall.SessionId,
                    IsTerminalOutput = toolCall.IsTerminalOutput,
                    TextBuffer = new StringBuilder(delta),
                });
            }

            if (!_flushPosted)
            {
                _flushPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            DispatchDrain();
        }
    }

    private void EnqueueRuntimeEvent(AcpRuntimeEvent evt, long turnEpoch, long sessionGeneration, bool isTurnScoped)
    {
        var shouldPost = false;
        lock (_queueGate)
        {
            _eventQueue.Add(new QueuedUiEvent
            {
                Kind = QueuedEventKind.RuntimeEvent,
                SessionGeneration = sessionGeneration,
                TurnEpoch = turnEpoch,
                IsTurnScoped = isTurnScoped,
                RuntimeEvent = evt,
            });

            if (!_flushPosted)
            {
                _flushPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            DispatchDrain();
        }
    }

    private void EnqueueBarrierAction(Action action)
    {
        var epoch = Volatile.Read(ref _currentTurnEpoch);
        var generation = Volatile.Read(ref _sessionGeneration);
        var shouldPost = false;
        lock (_queueGate)
        {
            _eventQueue.Add(new QueuedUiEvent
            {
                Kind = QueuedEventKind.BarrierAction,
                SessionGeneration = generation,
                TurnEpoch = epoch,
                IsTurnScoped = false,
                BarrierAction = action,
            });

            if (!_flushPosted)
            {
                _flushPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            DispatchDrain();
        }
    }

    private void DispatchDrain()
    {
        if (_dispatcher is null)
        {
            DrainEventQueueOnUi();
        }
        else
        {
            _dispatcher.Post(DrainEventQueueOnUi);
        }
    }

    private void DrainEventQueueOnUi()
    {
        List<QueuedUiEvent> batch;
        lock (_queueGate)
        {
            _flushPosted = false;
            if (_eventQueue.Count == 0)
            {
                return;
            }

            batch = _eventQueue;
            _eventQueue = _drainBuffer;
            _eventQueue.Clear();
            _drainBuffer = batch;
        }

        if (_disposed)
        {
            batch.Clear();
            return;
        }

        try
        {
            var activeGeneration = Volatile.Read(ref _sessionGeneration);
            for (var i = 0; i < batch.Count; i++)
            {
                if (_disposed)
                {
                    return;
                }

                var item = batch[i];

                if (item.SessionGeneration > 0 && item.SessionGeneration != activeGeneration)
                {
                    Interlocked.Increment(ref _droppedTrailingEventCount);
                    continue;
                }

                if (item.IsTurnScoped && item.TurnEpoch > 0)
                {
                    var cancelledEpoch = Volatile.Read(ref _cancelledTurnEpoch);
                    if (item.TurnEpoch == cancelledEpoch || _uiActiveTurnEpoch == 0 || item.TurnEpoch != _uiActiveTurnEpoch)
                    {
                        Interlocked.Increment(ref _droppedTrailingEventCount);
                        continue;
                    }
                }

                var itemSessionId = item.Kind switch
                {
                    QueuedEventKind.TextDelta or QueuedEventKind.ToolStdoutDelta => item.SessionId,
                    QueuedEventKind.RuntimeEvent => item.RuntimeEvent?.SessionId,
                    _ => null,
                };
                var isChildSessionItem = !string.IsNullOrEmpty(itemSessionId)
                    && _subagentChildSessions.ContainsKey(itemSessionId);

                if (isChildSessionItem && item.Kind is QueuedEventKind.TextDelta or QueuedEventKind.RuntimeEvent)
                {
                    // Child subagent session text/metadata never mutates parent conversation timeline.
                    if (item.RuntimeEvent is not (AcpToolCallEvent or AcpSubagentUpdatedEvent))
                    {
                        continue;
                    }
                }

                // #405 guard: root-session turn-scoped events arriving while idle (no active user turn,
                // no unowned v2 running state, and no autonomous "turn" task) are trailing notifications
                // from an already-settled turn and must be dropped without spawning an orphan turn.
                if (item.IsTurnScoped && !isChildSessionItem && item.TurnEpoch == 0 && !HasActiveRootTurnOnUi())
                {
                    var protocolVersion = Volatile.Read(ref _protocolVersion);
                    if (protocolVersion >= 2)
                    {
                        Interlocked.Increment(ref _droppedTrailingEventCount);
                        continue;
                    }

                    if (item.Kind == QueuedEventKind.ToolStdoutDelta && _activeAssistantItem is null)
                    {
                        Interlocked.Increment(ref _droppedTrailingEventCount);
                        continue;
                    }

                    if (item.Kind == QueuedEventKind.TextDelta && _hasSettledTurn && _activeAssistantItem is null)
                    {
                        Interlocked.Increment(ref _droppedTrailingEventCount);
                        continue;
                    }
                }

                switch (item.Kind)
                {
                    case QueuedEventKind.TextDelta:
                    {
                        var text = item.TextBuffer?.ToString();
                        if (string.IsNullOrEmpty(text))
                        {
                            break;
                        }

                        var assistant = EnsureActiveAssistantOnUi();
                        if (string.Equals(item.Channel, "reasoning", StringComparison.Ordinal))
                        {
                            _activeThinkingBuffer ??= new StringBuilder(assistant.ThinkingText);
                            _activeThinkingBuffer.Append(text);
                            assistant.ThinkingText = _activeThinkingBuffer.ToString();
                        }
                        else
                        {
                            assistant.MarkdownStream?.Push(text);
                            _activeMarkdownBuffer ??= new StringBuilder(assistant.MarkdownText);
                            _activeMarkdownBuffer.Append(text);
                            assistant.MarkdownText = _activeMarkdownBuffer.ToString();
                        }

                        break;
                    }

                    case QueuedEventKind.ToolStdoutDelta:
                    {
                        var text = item.TextBuffer?.ToString();
                        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(item.ToolCallId))
                        {
                            break;
                        }

                        var coalesced = new AcpToolCallEvent(new AcpToolCallUpdate
                        {
                            ToolCallId = item.ToolCallId,
                            StdoutDelta = text,
                        })
                        {
                            SessionId = item.SessionId,
                            IsTerminalOutput = item.IsTerminalOutput,
                            IsToolCallUpdate = true,
                        };
                        ProcessRuntimeEventOnUi(coalesced);
                        break;
                    }

                    case QueuedEventKind.RuntimeEvent when item.RuntimeEvent is { } runtimeEvent:
                    {
                        ProcessRuntimeEventOnUi(runtimeEvent);
                        break;
                    }

                    case QueuedEventKind.BarrierAction when item.BarrierAction is { } barrier:
                    {
                        barrier();
                        break;
                    }
                }
            }
        }
        finally
        {
            batch.Clear();
        }
    }

    private void ProcessRuntimeEventOnUi(AcpRuntimeEvent evt)
    {
        switch (evt)
        {
            case AcpAsyncTaskEvent taskUpdate:
                _state.ActivityTray.ApplyAsyncTask(taskUpdate);
                HandleAutonomousTurnTaskOnUi(taskUpdate);
                break;

            case AcpSessionStateEvent stateEvt:
                HandleSessionStateOnUi(stateEvt);
                break;

            case AcpSubagentUpdatedEvent subEvt:
                HandleSubagentUpdateOnUi(subEvt.Update);
                break;

            case AcpToolCallEvent toolEvt:
                HandleToolCallEventOnUi(toolEvt);
                break;

            case AcpPlanEvent planEvt:
                SyncWorkflowTasksOnUi(planEvt.Entries);
                break;

            case AcpPlanRemovedEvent:
                if (_state.ActivityTray.WorkflowTasks.Count > 0)
                {
                    _state.ActivityTray.WorkflowTasks.Clear();
                    _state.ActivityTray.NotifyDerivedChanged();
                }

                break;

            case AcpModesUpdatedEvent modesEvt:
                ApplyModesOnUi(modesEvt.Modes);
                break;

            case AcpModelsUpdatedEvent modelsEvt:
                ApplyModelsOnUi(modelsEvt.Models);
                break;

            case AcpConfigOptionsUpdatedEvent configEvt:
                ApplyConfigOptionsOnUi(configEvt.Options);
                break;

            case AcpCommandsUpdatedEvent commandsEvt:
                ApplyCommandsOnUi(commandsEvt.Commands);
                break;

            case AcpUsageEvent usageEvt:
                if (usageEvt.Usage.Size > 0)
                {
                    var pct = Math.Clamp((int)Math.Round(usageEvt.Usage.Used * 100.0 / usageEvt.Usage.Size), 0, 100);
                    _state.Composer.ContextUsageText = $"{pct.ToString(CultureInfo.InvariantCulture)}%";
                }
                else if (usageEvt.Usage.Used > 0)
                {
                    _state.Composer.ContextUsageText = $"{usageEvt.Usage.Used.ToString(CultureInfo.InvariantCulture)} tok";
                }

                break;

            case AcpSessionNoticeEvent noticeEvt:
                var text = noticeEvt.Notice.FormatDisplayText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _state.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = NextId("msg-notice"),
                        Kind = string.Equals(noticeEvt.Notice.Severity, "error", StringComparison.OrdinalIgnoreCase)
                            ? AwTimelineItemKind.Error
                            : AwTimelineItemKind.System,
                        Text = text,
                        TimestampText = FormatTimestamp(),
                    });
                }

                break;

            case AcpElicitationCompletedEvent completedEvt:
                if (!string.IsNullOrWhiteSpace(completedEvt.ElicitationId)
                    && _pendingUrlServerCompletions.TryRemove(completedEvt.ElicitationId, out var completeAction))
                {
                    completeAction();
                }

                break;

            case AcpClosedEvent closedEvt:
                _v2AutonomousTurnActive = false;
                _autonomousTurnTaskIds.Clear();
                _uiActiveTurnEpoch = 0;
                Volatile.Write(ref _currentTurnEpoch, 0);
                CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected));
                CompleteActiveAssistantOnUi(removeIfEmpty: false);
                _state.IsBusy = false;
                _state.Composer.IsTurnActive = false;
                _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected);
                if (!string.IsNullOrWhiteSpace(closedEvt.Reason.Message))
                {
                    _state.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = NextId("msg-closed"),
                        Kind = AwTimelineItemKind.System,
                        Text = closedEvt.Reason.Message,
                        TimestampText = FormatTimestamp(),
                    });
                }

                break;
        }
    }

    private void HandleToolCallEventOnUi(AcpToolCallEvent toolEvt)
    {
        var update = toolEvt.Update;
        var suppressOrphanTurn = !HasActiveRootTurnOnUi()
            && _activeAssistantItem is null
            && (toolEvt.IsToolCallUpdate
                || toolEvt.IsTerminalOutput
                || update.Status is "completed" or "failed");

        var isTrackedSubagent = !string.IsNullOrWhiteSpace(update.ToolCallId)
            && _trackedSubagentToolIds.Contains(update.ToolCallId);

        if (suppressOrphanTurn && !update.IsSubagentLaunch && !isTrackedSubagent)
        {
            Interlocked.Increment(ref _droppedTrailingEventCount);
            return;
        }

        if (update.WorkflowTasks.Count > 0)
        {
            SyncWorkflowTasksOnUi(update.WorkflowTasks);
        }

        if (update.IsSubagentLaunch || isTrackedSubagent)
        {
            var id = string.IsNullOrWhiteSpace(update.ToolCallId) ? NextId("subagent") : update.ToolCallId;
            _trackedSubagentToolIds.Add(id);
            if (!string.IsNullOrWhiteSpace(update.SubagentChildSessionId))
            {
                _subagentChildSessions[update.SubagentChildSessionId] = id;
            }

            var isRunning = update.Status is null or "pending" or "in_progress"
                || (update.SubagentRunsAsynchronously && update.Status == "completed");
            UpsertSubagentOnUi(new AwSubagentActivityItem(
                Id: id,
                Name: update.SubagentType ?? update.Title ?? update.Name ?? "Subagent",
                AgentId: _state.AgentId,
                StatusText: update.Description ?? update.Status ?? "running",
                IsRunning: isRunning));
        }

        if (update.IsBackground)
        {
            var shellId = !string.IsNullOrWhiteSpace(update.BackgroundTaskId)
                ? update.BackgroundTaskId
                : (!string.IsNullOrWhiteSpace(update.ToolCallId) ? update.ToolCallId : NextId("shell"));
            var isFailed = string.Equals(update.Status, "failed", StringComparison.OrdinalIgnoreCase);
            var isRunning = update.Status is null or "pending" or "in_progress";
            UpsertBackgroundShellOnUi(new AwBackgroundShellItem(
                Id: shellId,
                Command: update.Command ?? update.Title ?? "Background Shell",
                StatusText: isFailed
                    ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolFailed)
                    : (isRunning
                        ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning)
                        : AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone)),
                IsRunning: isRunning,
                IsFailed: isFailed));
        }

        if (suppressOrphanTurn)
        {
            return;
        }

        var assistant = EnsureActiveAssistantOnUi();
        var stepId = string.IsNullOrWhiteSpace(update.ToolCallId) ? NextId("tool") : update.ToolCallId;
        var step = assistant.ToolCalls.FirstOrDefault(t => string.Equals(t.Id, stepId, StringComparison.Ordinal));
        if (step is null)
        {
            step = new AwToolCallStep
            {
                Id = stepId,
                Title = update.Title ?? update.Name ?? update.Kind ?? "Tool",
                Target = ResolveToolTarget(update),
                Status = MapToolStatus(update.Status),
                CommandPreview = update.Command ?? string.Empty,
            };
            assistant.ToolCalls.Add(step);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(update.Title) || !string.IsNullOrWhiteSpace(update.Name))
            {
                step.Title = update.Title ?? update.Name ?? step.Title;
            }

            var target = ResolveToolTarget(update);
            if (!string.IsNullOrWhiteSpace(target)
                && (string.IsNullOrWhiteSpace(step.Target) || update.Locations.Count > 0))
            {
                step.Target = target;
            }

            if (!string.IsNullOrWhiteSpace(update.Status))
            {
                step.Status = MapToolStatus(update.Status);
            }

            if (!string.IsNullOrWhiteSpace(update.Command))
            {
                step.CommandPreview = update.Command;
            }
        }

        if (!string.IsNullOrEmpty(update.StdoutDelta))
        {
            step.TerminalOutput += update.StdoutDelta;
        }
        else if (!string.IsNullOrEmpty(update.Stdout))
        {
            step.TerminalOutput = update.Stdout;
        }
        else if (update.TextOutputs.Count > 0)
        {
            step.TerminalOutput = string.Join("\n", update.TextOutputs);
        }

        if (!string.IsNullOrEmpty(update.Stderr))
        {
            step.StderrOutput = update.Stderr;
        }

        if (update.Diffs.Count > 0)
        {
            ApplyDiffToToolStep(step, update.Diffs[0]);
        }
    }

    private void HandleSessionStateOnUi(AcpSessionStateEvent stateEvt)
    {
        if (string.Equals(stateEvt.State, "running", StringComparison.Ordinal))
        {
            if (_uiActiveTurnEpoch == 0 && Volatile.Read(ref _currentTurnEpoch) == 0)
            {
                _v2AutonomousTurnActive = true;
                _state.IsBusy = true;
                _state.Composer.IsTurnActive = true;
                _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking);
            }

            return;
        }

        if (!string.Equals(stateEvt.State, "idle", StringComparison.Ordinal))
        {
            return;
        }

        _v2AutonomousTurnActive = false;
        _hasSettledTurn = true;
        if (_uiActiveTurnEpoch != 0 || Volatile.Read(ref _currentTurnEpoch) != 0)
        {
            return;
        }

        CloseLingeringAssistantOnUi();
        _state.IsBusy = false;
        _state.Composer.IsTurnActive = false;
        _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
    }

    private void HandleAutonomousTurnTaskOnUi(AcpAsyncTaskEvent update)
    {
        if (string.Equals(update.TaskType, "turn", StringComparison.OrdinalIgnoreCase))
        {
            _autonomousTurnTaskIds.Add(update.Id);
            if (_uiActiveTurnEpoch == 0 && Volatile.Read(ref _currentTurnEpoch) == 0)
            {
                _state.IsBusy = true;
                _state.Composer.IsTurnActive = true;
            }
        }

        if (update.State is "completed" or "failed" or "stopped"
            && _autonomousTurnTaskIds.Remove(update.Id)
            && !HasActiveRootTurnOnUi())
        {
            _hasSettledTurn = true;
            CloseLingeringAssistantOnUi();
            _state.IsBusy = false;
            _state.Composer.IsTurnActive = false;
            _state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady);
        }
    }

    private void HandleSubagentUpdateOnUi(AcpSubagentUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.ChildSessionId))
        {
            return;
        }

        _subagentChildSessions[update.ChildSessionId] = update.ChildSessionId;
        var isRunning = update.State is null or "running" or "requires_action";
        UpsertSubagentOnUi(new AwSubagentActivityItem(
            Id: update.ChildSessionId,
            Name: update.Title ?? update.ChildSessionId,
            AgentId: _state.AgentId,
            StatusText: update.ErrorMessage ?? update.Description ?? update.State ?? "running",
            IsRunning: isRunning));
    }

    private void UpsertSubagentOnUi(AwSubagentActivityItem item)
    {
        var existing = _state.ActivityTray.Subagents.FirstOrDefault(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            var idx = _state.ActivityTray.Subagents.IndexOf(existing);
            _state.ActivityTray.Subagents[idx] = item;
        }
        else
        {
            _state.ActivityTray.Subagents.Insert(0, item);
        }

        _state.ActivityTray.NotifyDerivedChanged();
    }

    private void UpsertBackgroundShellOnUi(AwBackgroundShellItem item)
    {
        var existing = _state.ActivityTray.BackgroundShells.FirstOrDefault(s => string.Equals(s.Id, item.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            var idx = _state.ActivityTray.BackgroundShells.IndexOf(existing);
            _state.ActivityTray.BackgroundShells[idx] = item;
        }
        else
        {
            _state.ActivityTray.BackgroundShells.Insert(0, item);
        }

        _state.ActivityTray.NotifyDerivedChanged();
    }

    private void SyncWorkflowTasksOnUi(IReadOnlyList<AcpPlanEntry> entries)
    {
        _state.ActivityTray.WorkflowTasks.Clear();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var id = string.IsNullOrWhiteSpace(entry.Id) ? (i + 1).ToString(CultureInfo.InvariantCulture) : entry.Id;
            var blockedBy = entry.BlockedBy.Count > 0 ? string.Join(", ", entry.BlockedBy) : null;
            _state.ActivityTray.WorkflowTasks.Add(new AwWorkflowTaskItem(
                Id: id,
                DisplayId: $"#{id}",
                DisplayTitle: entry.Content,
                Status: entry.Status,
                ActiveForm: entry.ActiveForm,
                Owner: entry.Owner,
                BlockedByText: blockedBy));
        }

        _state.ActivityTray.NotifyDerivedChanged();
    }

    private void ApplyModesOnUi(AcpSessionModeState modes)
    {
        _state.Composer.ModeChoices.Clear();
        foreach (var mode in modes.AvailableModes)
        {
            var selected = string.Equals(mode.Id, modes.CurrentModeId, StringComparison.Ordinal);
            _state.Composer.ModeChoices.Add(new AwChoiceItem(
                Id: mode.Id,
                Label: string.IsNullOrWhiteSpace(mode.Name) ? mode.Id : mode.Name,
                Description: mode.Description,
                IsSelected: selected));
            if (selected && string.IsNullOrWhiteSpace(_state.Composer.SelectedCustomAgentId))
            {
                _state.Composer.SelectedModeId = mode.Id;
                _state.Composer.SelectedModeLabel = string.IsNullOrWhiteSpace(mode.Name) ? mode.Id : mode.Name;
            }
        }
    }

    private void ApplyModelsOnUi(AcpSessionModelState models)
    {
        _state.Composer.EnginePicker.Models.Clear();
        foreach (var model in models.AvailableModels)
        {
            var selected = string.Equals(model.ModelId, models.CurrentModelId, StringComparison.Ordinal);
            var label = string.IsNullOrWhiteSpace(model.Name) ? model.ModelId : model.Name;
            _state.Composer.EnginePicker.Models.Add(new AwEngineModelItem(
                Id: model.ModelId,
                EngineId: _state.AgentId,
                Label: label,
                Description: model.Description,
                ModelIconKey: _state.AgentId,
                IsSelected: selected));
            if (selected)
            {
                _state.Composer.SelectedModelId = model.ModelId;
                _state.Composer.SelectedModelLabel = label;
                _state.Composer.EnginePicker.SelectedModelId = model.ModelId;
            }
        }
    }

    private void ApplyConfigOptionsOnUi(IReadOnlyList<AcpSessionConfigOption> options)
    {
        _state.Composer.CustomConfigOptions.Clear();
        foreach (var opt in options)
        {
            var item = new AwCustomConfigOption
            {
                Id = opt.Id,
                Name = string.IsNullOrWhiteSpace(opt.Name) ? opt.Id : opt.Name,
                Description = opt.Description,
                IsBoolean = string.Equals(opt.Type, "boolean", StringComparison.OrdinalIgnoreCase),
                BoolValue = opt.CurrentBoolValue ?? false,
                SelectedChoiceId = opt.CurrentValue ?? string.Empty,
            };

            foreach (var choice in opt.Options)
            {
                item.Choices.Add(new AwChoiceItem(
                    Id: choice.Value,
                    Label: string.IsNullOrWhiteSpace(choice.Name) ? choice.Value : choice.Name,
                    Description: choice.Description,
                    IsSelected: string.Equals(choice.Value, opt.CurrentValue, StringComparison.Ordinal)));
            }

            _state.Composer.CustomConfigOptions.Add(item);
        }
    }

    private void ApplyCommandsOnUi(IReadOnlyList<AcpAvailableCommand> commands)
    {
        for (var i = _state.Composer.MentionPicker.AllItems.Count - 1; i >= 0; i--)
        {
            if (_state.Composer.MentionPicker.AllItems[i].Category == AwMentionCategory.Commands)
            {
                _state.Composer.MentionPicker.AllItems.RemoveAt(i);
            }
        }

        foreach (var cmd in commands)
        {
            if (string.IsNullOrWhiteSpace(cmd.Name))
            {
                continue;
            }

            var slash = cmd.Name.StartsWith('/') ? cmd.Name : "/" + cmd.Name;
            _state.Composer.MentionPicker.AllItems.Add(new AwMentionRow(
                Id: "cmd-" + cmd.Name,
                Title: slash,
                InsertText: slash,
                Category: AwMentionCategory.Commands,
                Subtitle: cmd.Description));
        }
    }

    private bool HasActiveRootTurnOnUi() =>
        _uiActiveTurnEpoch != 0
        || _v2AutonomousTurnActive
        || _autonomousTurnTaskIds.Count > 0;

    private AwTimelineMessageItem EnsureActiveAssistantOnUi()
    {
        if (_activeAssistantItem is { } existing)
        {
            return existing;
        }

        var stream = AwMarkdownServicesFactory.CreateStream(_markdownServices, smooth: true);
        _ownedStreams.Add(stream);

        var created = new AwTimelineMessageItem
        {
            Id = NextId("msg-assistant"),
            Kind = AwTimelineItemKind.Assistant,
            AgentId = _state.AgentId,
            AuthorName = _state.AgentName,
            TimestampText = FormatTimestamp(),
            MarkdownStream = stream,
            IsStreaming = true,
        };

        _state.Messages.Add(created);
        _activeAssistantItem = created;
        _activeMarkdownBuffer = new StringBuilder();
        _activeThinkingBuffer = new StringBuilder();
        return created;
    }

    private void CloseLingeringAssistantOnUi()
    {
        CompleteActiveAssistantOnUi(removeIfEmpty: true);
    }

    private void CompleteActiveAssistantOnUi(bool removeIfEmpty)
    {
        if (_activeAssistantItem is not { } item)
        {
            return;
        }

        item.MarkdownStream?.Complete();
        item.IsStreaming = false;
        if (_activeMarkdownBuffer is { Length: > 0 } md && string.IsNullOrEmpty(item.MarkdownText))
        {
            item.MarkdownText = md.ToString();
        }

        if (removeIfEmpty
            && string.IsNullOrWhiteSpace(item.MarkdownText)
            && string.IsNullOrWhiteSpace(item.ThinkingText)
            && item.ToolCalls.Count == 0)
        {
            _state.Messages.Remove(item);
        }

        _activeAssistantItem = null;
        _activeMarkdownBuffer = null;
        _activeThinkingBuffer = null;
    }

    private void RunOnUiSync(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.InvokeAsync(action).GetAwaiter().GetResult();
    }

    private string NextId(string prefix) =>
        $"{prefix}-{Interlocked.Increment(ref _sequenceCounter).ToString(CultureInfo.InvariantCulture)}";

    private string FormatTimestamp() =>
        _timeProvider.GetLocalNow().ToString("HH:mm", CultureInfo.InvariantCulture);

    private static bool IsTurnScopedEvent(AcpRuntimeEvent evt) =>
        evt is AcpTextDeltaEvent
            or AcpImageEvent
            or AcpAudioEvent
            or AcpToolCallEvent
            or AcpPlanEvent
            or AcpCompactionEvent;

    private static bool IsPureStdoutDeltaToolCall(AcpToolCallEvent evt)
    {
        var u = evt.Update;
        return !string.IsNullOrEmpty(u.StdoutDelta)
            && !string.IsNullOrEmpty(u.ToolCallId)
            && u.Status is null
            && u.Title is null
            && u.Name is null
            && u.Command is null
            && u.Diffs.Count == 0
            && u.TextOutputs.Count == 0
            && u.WorkflowTasks.Count == 0
            && !u.IsSubagentLaunch
            && !u.IsBackground;
    }

    private static string ResolveToolTarget(AcpToolCallUpdate update)
    {
        if (update.Diffs.Count > 0 && !string.IsNullOrWhiteSpace(update.Diffs[0].Path))
        {
            return update.Diffs[0].Path;
        }

        if (update.Locations.Count > 0 && !string.IsNullOrWhiteSpace(update.Locations[0].Path))
        {
            var loc = update.Locations[0];
            return loc.Line is { } line ? $"{loc.Path}:{line.ToString(CultureInfo.InvariantCulture)}" : loc.Path;
        }

        return update.Description ?? update.WorkingDirectory ?? string.Empty;
    }

    private static string MapToolStatus(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "completed" or "done" => "done",
            "failed" or "error" => "failed",
            _ => "running",
        };

    private static void ApplyDiffToToolStep(AwToolCallStep step, AcpToolDiff diff)
    {
        step.DiffFilePath = diff.Path;
        step.DiffOriginal = diff.OldText ?? string.Empty;
        step.DiffModified = diff.NewText;
        step.DiffLines.Clear();

        if (!string.IsNullOrWhiteSpace(diff.GitPatch))
        {
            foreach (var raw in diff.GitPatch.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (raw.StartsWith("+++", StringComparison.Ordinal) || raw.StartsWith("---", StringComparison.Ordinal))
                {
                    continue;
                }

                if (raw.StartsWith('+'))
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, raw));
                }
                else if (raw.StartsWith('-'))
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Remove, raw));
                }
                else
                {
                    step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Context, raw));
                }
            }

            return;
        }

        if (!string.IsNullOrEmpty(diff.OldText))
        {
            foreach (var oldLine in diff.OldText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Remove, "- " + oldLine));
            }
        }

        if (!string.IsNullOrEmpty(diff.NewText))
        {
            foreach (var newLine in diff.NewText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                step.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, "+ " + newLine));
            }
        }
    }

    private static string BuildPermissionDescription(AcpPermissionRequest request, bool isPlan)
    {
        if (isPlan && !string.IsNullOrWhiteSpace(request.ActionDetail))
        {
            return request.ActionDetail;
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(request.WarningMessage))
        {
            parts.Add(request.WarningMessage);
        }

        if (!string.IsNullOrWhiteSpace(request.ActionDetail))
        {
            parts.Add(request.ActionDetail);
        }

        if (!string.IsNullOrWhiteSpace(request.ToolCall.Description))
        {
            parts.Add(request.ToolCall.Description);
        }

        return string.Join(" — ", parts);
    }

    private static string BuildToolArgumentsPreview(AcpToolCallUpdate toolCall)
    {
        if (!string.IsNullOrWhiteSpace(toolCall.Command))
        {
            return toolCall.Command;
        }

        if (toolCall.Locations.Count > 0)
        {
            return toolCall.Locations[0].Path;
        }

        return toolCall.RawInput?.GetRawText() ?? string.Empty;
    }

    private static void PopulatePlanSteps(AwApprovalCardState card, string? planMarkdown)
    {
        if (string.IsNullOrWhiteSpace(planMarkdown))
        {
            return;
        }

        var lines = planMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                trimmed = trimmed[2..].Trim();
            }
            else if (trimmed.Length > 2 && char.IsDigit(trimmed[0]))
            {
                var dot = trimmed.IndexOf('.');
                if (dot > 0 && dot < 4 && dot + 1 < trimmed.Length)
                {
                    trimmed = trimmed[(dot + 1)..].Trim();
                }
            }

            if (trimmed.Length > 0)
            {
                card.PlanSteps.Add(trimmed);
            }
        }
    }

    private static string SelectAllowOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        AcpPermissionCoordinator.SelectAllowOptionId(options)
        ?? options.FirstOrDefault()?.OptionId
        ?? "allow_once";

    private static string? SelectRejectOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        options.FirstOrDefault(static o => o.Kind == "reject_once")?.OptionId
        ?? options.FirstOrDefault(static o => o.Kind == "reject_always")?.OptionId;

    private static string NormalizePermissionMode(string? permissionId) =>
        permissionId switch
        {
            "bypassPermissions" => PermissionModes.Full,
            "acceptEdits" => PermissionModes.AcceptEdits,
            "dontAsk" => PermissionModes.DontAsk,
            "plan" => PermissionModes.Plan,
            "auto" => PermissionModes.Auto,
            _ => PermissionModes.Default,
        };

    private static Dictionary<string, IReadOnlyList<string>> BuildQuestionAnswerMap(AcpQuestionRequest request, string answer)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (request.Questions.Count == 0)
        {
            map["answer"] = [answer];
            return map;
        }

        foreach (var q in request.Questions)
        {
            var key = string.IsNullOrWhiteSpace(q.Id) ? "answer" : q.Id;
            map[key] = [answer];
        }

        return map;
    }
}
