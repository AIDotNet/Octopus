using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;

namespace Octopus.App.Remote;

/// <summary>
/// Live bridge exposing open desktop <see cref="AwAcpSessionController"/> tabs directly to
/// <see cref="Octopus.Runtime.Headless.HeadlessHostWorkspace"/>. Remote devices receive an immediate timeline
/// snapshot and coalesced streaming updates while the computer runs (or waits for approval), and can send/queue
/// prompts, approve permissions, answer questions, change options, or stop turns against the shared desktop session
/// without killing or conflicting with the desktop ACP process.
/// </summary>
public sealed class AwDesktopConversationHost(
    Func<AwWorkbenchRuntime?> runtimeProvider,
    IProjectService? projects = null,
    AwUiDispatcher? dispatcher = null) : IDesktopConversationHost, IDisposable
{
    internal static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(100);

    private readonly Func<AwWorkbenchRuntime?> _runtimeProvider = runtimeProvider ?? throw new ArgumentNullException(nameof(runtimeProvider));
    private readonly IProjectService? _projects = projects;
    private readonly AwUiDispatcher? _dispatcher = dispatcher;
    private readonly ConcurrentDictionary<string, DesktopConversationMirror> _mirrors = new(StringComparer.Ordinal);
    private bool _disposed;

    public bool HasActiveAgentTurns
    {
        get
        {
            if (_disposed)
            {
                return false;
            }

            var runtime = _runtimeProvider();
            if (runtime is null)
            {
                return false;
            }

            foreach (var controller in runtime.GetOpenAgentSessions())
            {
                if (!controller.IsDisposed && !controller.IsIdleSuspended && controller.IsBusy)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public async Task<IAcpAttachment?> TryAttachAsync(
        string itemId,
        Action<AcpUpdateMessage> updated,
        bool reconnect = false,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        var controller = FindLiveController(itemId);
        if (controller is null)
        {
            return null;
        }

        var mirror = GetOrCreateMirror(itemId, controller);
        var attachment = await mirror.AttachAsync(updated, cancellationToken).ConfigureAwait(false);
        if (attachment is null)
        {
            return null;
        }

        if (reconnect && !controller.IsDisposed && !controller.IsConnected && !controller.IsBusy && !controller.State.IsConnecting)
        {
            _ = ReconnectQuietlyAsync(controller);
        }

        return attachment;
    }

    public async Task<AcpHistoryMessage?> TryReadHistoryAsync(
        AcpHistoryRequestMessage request,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(request.ItemId))
        {
            return null;
        }

        if (request.Limit is < 1 or > AcpLimits.SnapshotEntries)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "History page size is outside the supported range.");
        }

        var controller = FindLiveController(request.ItemId);
        if (controller is null)
        {
            return null;
        }

        return await RunOnUiAsync(
            () => BuildHistoryPageOnUi(controller, request.ItemId, request.BeforeId, request.Limit),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryPromptAsync(
        AcpPromptMessage prompt,
        string? promptWithMentionContext = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(prompt.ItemId))
        {
            return false;
        }

        var controller = FindLiveController(prompt.ItemId);
        if (controller is null)
        {
            return false;
        }

        var rawText = prompt.Text ?? string.Empty;
        var effectiveText = string.IsNullOrWhiteSpace(promptWithMentionContext) ? rawText : promptWithMentionContext;
        var payload = await RunOnUiAsync(
            () => BuildSendPayloadOnUi(controller, effectiveText, rawText, prompt.Attachments),
            cancellationToken).ConfigureAwait(false);

        if (prompt.Immediate && controller.IsBusy)
        {
            var queued = controller.EnqueuePrompt(payload);
            _ = SendQueuedQuietlyAsync(controller, queued.Id);
            return true;
        }

        if (controller.IsBusy)
        {
            controller.EnqueuePrompt(payload);
            return true;
        }

        // Dispatch asynchronously so the acp/prompt RPC returns immediately instead of blocking for the whole turn.
        var queuedImmediate = controller.EnqueuePrompt(payload);
        if (controller.State.QueuedPrompts.IsQueuePaused)
        {
            _ = SendQueuedQuietlyAsync(controller, queuedImmediate.Id);
        }

        return true;
    }

    public async Task<bool> TryCancelTurnAsync(AcpCancelMessage request, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(request.ItemId))
        {
            return false;
        }

        var controller = FindLiveController(request.ItemId);
        if (controller is null)
        {
            return false;
        }

        await controller.CancelTurnAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> TryRespondAsync(AcpRespondMessage answer, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(answer.ItemId))
        {
            return false;
        }

        var controller = FindLiveController(answer.ItemId);
        if (controller is null)
        {
            return false;
        }

        await RunOnUiAsync(() => ApplyResponseOnUi(controller, answer), cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> TrySetOptionAsync(AcpSetOptionMessage option, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(option.ItemId))
        {
            return false;
        }

        var controller = FindLiveController(option.ItemId);
        if (controller is null)
        {
            return false;
        }

        switch (option.Kind)
        {
            case AcpOptionKinds.Model:
                await controller.SelectModelAsync(option.Value, cancellationToken).ConfigureAwait(false);
                return true;

            case AcpOptionKinds.Mode:
                await controller.SelectModeAsync(option.Value, cancellationToken).ConfigureAwait(false);
                return true;

            case AcpOptionKinds.Permission:
                await controller.SelectPermissionAsync(option.Value, cancellationToken).ConfigureAwait(false);
                return true;

            case AcpOptionKinds.Effort:
                await RunOnUiAsync(() => ApplyEffortOptionOnUi(controller, option.Value), cancellationToken).ConfigureAwait(false);
                return true;

            case AcpOptionKinds.Fast:
                if (bool.TryParse(option.Value, out var fast))
                {
                    await RunOnUiAsync(() => controller.State.Composer.FastMode = fast, cancellationToken).ConfigureAwait(false);
                }

                return true;

            case AcpOptionKinds.Thinking:
                if (bool.TryParse(option.Value, out var thinking))
                {
                    await RunOnUiAsync(() => controller.State.Composer.ThinkingEnabled = thinking, cancellationToken).ConfigureAwait(false);
                }

                return true;

            case AcpOptionKinds.Custom:
                await RunOnUiAsync(() => ApplyCustomOptionOnUi(controller, option.ConfigId, option.Value), cancellationToken).ConfigureAwait(false);
                return true;

            default:
                return true;
        }
    }

    public async Task<bool> TryManageQueueAsync(AcpQueueActionMessage action, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(action.ItemId))
        {
            return false;
        }

        var controller = FindLiveController(action.ItemId);
        if (controller is null)
        {
            return false;
        }

        switch (action.Action)
        {
            case AcpQueueActions.SendNow when !string.IsNullOrWhiteSpace(action.PromptId):
                _ = SendQueuedQuietlyAsync(controller, action.PromptId);
                return true;

            case AcpQueueActions.MoveUp when !string.IsNullOrWhiteSpace(action.PromptId):
                await RunOnUiAsync(() => controller.State.QueuedPrompts.MoveUp(action.PromptId), cancellationToken).ConfigureAwait(false);
                return true;

            case AcpQueueActions.MoveDown when !string.IsNullOrWhiteSpace(action.PromptId):
                await RunOnUiAsync(() => controller.State.QueuedPrompts.MoveDown(action.PromptId), cancellationToken).ConfigureAwait(false);
                return true;

            case AcpQueueActions.Remove when !string.IsNullOrWhiteSpace(action.PromptId):
                controller.RemoveQueuedPrompt(action.PromptId);
                return true;

            case AcpQueueActions.Clear:
                controller.ClearQueue();
                return true;

            default:
                return true;
        }
    }

    public async Task<bool> TryRetryTurnAsync(AcpRetryTurnMessage request, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(request.ItemId) || string.IsNullOrWhiteSpace(request.EntryId))
        {
            return false;
        }

        var controller = FindLiveController(request.ItemId);
        if (controller is null)
        {
            return false;
        }

        var targetMessage = await RunOnUiAsync(
            () => controller.State.Messages.FirstOrDefault(m => string.Equals(m.Id, request.EntryId, StringComparison.Ordinal)),
            cancellationToken).ConfigureAwait(false);
        if (targetMessage is not null)
        {
            _ = RetryTurnQuietlyAsync(controller, targetMessage);
        }

        return true;
    }

    public async Task<bool> TrySwitchAgentAsync(AcpSwitchAgentMessage request, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(request.ItemId) || string.IsNullOrWhiteSpace(request.TargetAgentId))
        {
            return false;
        }

        var runtime = _runtimeProvider();
        if (runtime is null || FindLiveController(request.ItemId) is null)
        {
            return false;
        }

        await runtime.SwitchAgentOnTabAsync(
            request.ItemId,
            request.TargetAgentId.Trim(),
            string.IsNullOrWhiteSpace(request.TargetModelId) ? null : request.TargetModelId.Trim(),
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    public IReadOnlyList<PendingApprovalMessage> ListPendingApprovals()
    {
        if (_disposed)
        {
            return [];
        }

        var runtime = _runtimeProvider();
        if (runtime is null)
        {
            return [];
        }

        var results = new List<PendingApprovalMessage>();
        foreach (var controller in runtime.GetOpenAgentSessions())
        {
            if (controller.IsDisposed || controller.IsIdleSuspended || !controller.Bridge.HasPendingApprovals)
            {
                continue;
            }

            var project = _projects?.FindProjectOf(controller.ItemId);
            var item = _projects?.FindItem(controller.ItemId);
            var projectId = project?.Id ?? controller.ProjectId ?? string.Empty;
            var projectName = project?.Name ?? string.Empty;
            var sessionTitle = item?.DisplayTitle ?? controller.DisplayTitle;
            var agentId = item?.AgentId ?? controller.AgentId;

            foreach (var card in controller.Bridge.PendingApprovals)
            {
                if (card.IsResolved || card.Kind is not (AwApprovalKind.ToolPermission or AwApprovalKind.Plan))
                {
                    continue;
                }

                var entryId = ResolveApprovalEntryId(controller, card.Id);
                results.Add(new PendingApprovalMessage
                {
                    ItemId = controller.ItemId,
                    ProjectId = projectId,
                    ProjectName = projectName,
                    SessionTitle = sessionTitle,
                    AgentId = agentId,
                    EntryId = entryId,
                    Kind = card.Kind == AwApprovalKind.Plan ? "plan" : "permission",
                    Title = card.Title,
                    Detail = BuildApprovalDetail(card),
                    Warning = NullIfWhiteSpace(card.WarningMessage),
                    Options = BuildApprovalOptions(card),
                });
            }
        }

        return results;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var key in _mirrors.Keys.ToList())
        {
            if (_mirrors.TryRemove(key, out var mirror))
            {
                mirror.Dispose();
            }
        }
    }

    private AwAcpSessionController? FindLiveController(string itemId)
    {
        var controller = _runtimeProvider()?.FindAgentSession(itemId);
        return controller is not null && !controller.IsDisposed && !controller.IsIdleSuspended
            ? controller
            : null;
    }

    private DesktopConversationMirror GetOrCreateMirror(string itemId, AwAcpSessionController controller)
    {
        while (true)
        {
            if (_mirrors.TryGetValue(itemId, out var existing))
            {
                if (ReferenceEquals(existing.Controller, controller) && !existing.IsDisposed)
                {
                    return existing;
                }

                if (_mirrors.TryRemove(new KeyValuePair<string, DesktopConversationMirror>(itemId, existing)))
                {
                    existing.Dispose();
                }
            }

            var created = new DesktopConversationMirror(this, itemId, controller);
            if (_mirrors.TryAdd(itemId, created))
            {
                return created;
            }

            created.Dispose();
        }
    }

    private void RemoveMirror(string itemId, DesktopConversationMirror mirror) =>
        _mirrors.TryRemove(new KeyValuePair<string, DesktopConversationMirror>(itemId, mirror));

    private Task<T> RunOnUiAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess() || dispatcher.IsShutDown)
        {
            return Task.FromResult(func());
        }

        return dispatcher.InvokeAsync(() => Task.FromResult(func()), cancellationToken);
    }

    private Task RunOnUiAsync(Action action, CancellationToken cancellationToken = default)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess() || dispatcher.IsShutDown)
        {
            action();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(action, cancellationToken);
    }

    private void PostOnUi(Action action)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess() || dispatcher.IsShutDown)
        {
            action();
            return;
        }

        dispatcher.Post(action);
    }

    private static async Task ReconnectQuietlyAsync(AwAcpSessionController controller)
    {
        try
        {
            await controller.EnsureStartedAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Errors are surfaced through controller.State.ErrorBanner and pushed to attached devices.
        }
    }

    private static async Task SendQueuedQuietlyAsync(AwAcpSessionController controller, string queuedId)
    {
        try
        {
            await controller.SendQueuedNowAsync(queuedId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Errors are surfaced through the session timeline and pushed to attached devices.
        }
    }

    private static async Task RetryTurnQuietlyAsync(AwAcpSessionController controller, AwTimelineMessageItem target)
    {
        try
        {
            await controller.RetryTurnAsync(target, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Errors are surfaced through the session timeline and pushed to attached devices.
        }
    }

    private static AwComposerSendPayload BuildSendPayloadOnUi(
        AwAcpSessionController controller,
        string effectiveText,
        string rawText,
        List<string>? attachmentPaths)
    {
        var composer = controller.State.Composer;
        var attachments = new List<AwAttachmentChip>(attachmentPaths?.Count ?? 0);
        if (attachmentPaths is { Count: > 0 })
        {
            foreach (var path in attachmentPaths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var fileName = Path.GetFileName(path);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = path;
                }

                attachments.Add(new AwAttachmentChip(
                    Id: "remote-att-" + Guid.NewGuid().ToString("N")[..8],
                    Label: fileName,
                    FullPath: path,
                    IsImage: IsImagePath(path)));
            }
        }

        return new AwComposerSendPayload(
            Text: effectiveText,
            Attachments: attachments,
            ModeId: composer.SelectedModeId,
            CustomAgentId: composer.SelectedCustomAgentId,
            ModelId: composer.SelectedModelId,
            PermissionId: composer.SelectedPermissionId,
            EffortIndex: composer.SelectedEffortIndex,
            FastMode: composer.FastMode,
            ThinkingEnabled: composer.ThinkingEnabled,
            RawText: rawText,
            KeepsDraft: true);
    }

    private static void ApplyResponseOnUi(AwAcpSessionController controller, AcpRespondMessage answer)
    {
        AwApprovalCardState? card = null;
        foreach (var msg in controller.State.Messages)
        {
            if (msg.Kind != AwTimelineItemKind.Approval || msg.Approval is null)
            {
                continue;
            }

            if (string.Equals(msg.Id, answer.EntryId, StringComparison.Ordinal)
                || string.Equals(msg.Approval.Id, answer.EntryId, StringComparison.Ordinal))
            {
                card = msg.Approval;
                break;
            }
        }

        card ??= controller.Bridge.PendingApprovals.FirstOrDefault(c =>
            string.Equals(c.Id, answer.EntryId, StringComparison.Ordinal));

        if (card is null || card.IsResolved)
        {
            return;
        }

        if (card.Kind == AwApprovalKind.UserInput)
        {
            if (answer.Answers is null && answer.FreeText is null)
            {
                card.OnReject?.Invoke(card);
                return;
            }

            var merged = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (answer.Answers is not null)
            {
                foreach (var (fieldId, chosen) in answer.Answers)
                {
                    var list = new List<string>(chosen.Count + 1);
                    foreach (var item in chosen)
                    {
                        if (!string.IsNullOrWhiteSpace(item))
                        {
                            list.Add(item);
                        }
                    }

                    merged[fieldId] = list;
                }
            }

            if (answer.FreeText is not null)
            {
                foreach (var (fieldId, text) in answer.FreeText)
                {
                    var trimmed = text?.Trim() ?? string.Empty;
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    if (merged.TryGetValue(fieldId, out var existing))
                    {
                        var updatedList = existing.ToList();
                        if (!updatedList.Contains(trimmed, StringComparer.Ordinal))
                        {
                            updatedList.Add(trimmed);
                        }

                        merged[fieldId] = updatedList;
                    }
                    else
                    {
                        merged[fieldId] = [trimmed];
                    }
                }
            }

            if (card.OnSubmitAnswers is not null)
            {
                card.OnSubmitAnswers(card, merged);
            }
            else if (card.OnSubmitAnswer is not null)
            {
                var first = merged.Values.SelectMany(static v => v).FirstOrDefault() ?? string.Empty;
                card.OnSubmitAnswer(card, first);
            }
            else
            {
                card.OnApprove?.Invoke(card);
            }

            return;
        }

        var optionId = answer.OptionId?.Trim();
        if (string.IsNullOrEmpty(optionId))
        {
            card.OnReject?.Invoke(card);
            return;
        }

        if (card.OnSelectActionOption is not null
            && card.ActionOptions.Any(o => string.Equals(o.Id, optionId, StringComparison.Ordinal)))
        {
            card.OnSelectActionOption(card, optionId);
            return;
        }

        switch (optionId)
        {
            case "allow_once" or "approve":
                card.OnApprove?.Invoke(card);
                break;

            case "allow_always":
                if (card.OnApproveAlways is not null)
                {
                    card.OnApproveAlways(card);
                }
                else
                {
                    card.OnApprove?.Invoke(card);
                }

                break;

            case "reject_once" or "reject_always" or "reject" or "cancel":
                if (card.OnReject is not null)
                {
                    card.OnReject(card);
                }
                else
                {
                    card.OnDecline?.Invoke(card);
                }

                break;

            default:
                if (card.OnSelectActionOption is not null)
                {
                    card.OnSelectActionOption(card, optionId);
                }
                else
                {
                    card.OnApprove?.Invoke(card);
                }

                break;
        }
    }

    private static void ApplyEffortOptionOnUi(AwAcpSessionController controller, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var values = controller.Bridge.EffortOptionValues;
        for (var i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i], value, StringComparison.OrdinalIgnoreCase))
            {
                controller.State.Composer.SelectedEffortIndex = i;
                return;
            }
        }

        var labels = controller.State.Composer.EffortLabels;
        for (var i = 0; i < labels.Count; i++)
        {
            if (string.Equals(labels[i], value, StringComparison.OrdinalIgnoreCase))
            {
                controller.State.Composer.SelectedEffortIndex = i;
                return;
            }
        }
    }

    private static void ApplyCustomOptionOnUi(AwAcpSessionController controller, string? configId, string value)
    {
        if (string.IsNullOrWhiteSpace(configId))
        {
            return;
        }

        var target = controller.State.Composer.CustomConfigOptions.FirstOrDefault(o =>
            string.Equals(o.Id, configId, StringComparison.Ordinal));
        if (target is null)
        {
            return;
        }

        if (target.IsBoolean)
        {
            if (bool.TryParse(value, out var flag))
            {
                target.BoolValue = flag;
            }
        }
        else
        {
            target.SelectedChoiceId = value;
        }
    }

    private static string ResolveApprovalEntryId(AwAcpSessionController controller, string cardId)
    {
        try
        {
            foreach (var msg in controller.State.Messages)
            {
                if (msg.Kind == AwTimelineItemKind.Approval
                    && msg.Approval is { } approval
                    && string.Equals(approval.Id, cardId, StringComparison.Ordinal))
                {
                    return msg.Id;
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Fallback to the approval card id if Messages is being mutated concurrently off-UI.
        }

        return cardId;
    }

    private static AcpHistoryMessage BuildHistoryPageOnUi(
        AwAcpSessionController controller,
        string itemId,
        string? beforeId,
        int limit)
    {
        var all = BuildAllEntriesOnUi(controller);
        var end = all.Count;
        if (!string.IsNullOrWhiteSpace(beforeId))
        {
            end = all.FindIndex(e => string.Equals(e.Id, beforeId, StringComparison.Ordinal));
            if (end < 0)
            {
                return new AcpHistoryMessage { ItemId = itemId, Entries = [], HasEarlier = false };
            }
        }

        var start = Math.Max(0, end - limit);
        return new AcpHistoryMessage
        {
            ItemId = itemId,
            Entries = all.GetRange(start, end - start),
            HasEarlier = start > 0,
        };
    }

    private static List<AcpEntryMessage> BuildAllEntriesOnUi(AwAcpSessionController controller)
    {
        var messages = controller.State.Messages;
        var entries = new List<AcpEntryMessage>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            if (ConvertEntryOnUi(controller, messages[i]) is { } entry)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private static AcpEntryMessage? ConvertEntryOnUi(AwAcpSessionController controller, AwTimelineMessageItem msg)
    {
        switch (msg.Kind)
        {
            case AwTimelineItemKind.User:
                return new AcpEntryMessage
                {
                    Id = msg.Id,
                    Kind = AcpEntryKinds.User,
                    Text = Head(msg.VisibleUserText, AcpLimits.TextChars),
                    Attachments = msg.Attachments.Count > 0
                        ? [.. msg.Attachments.Select(static a => a.Label)]
                        : null,
                };

            case AwTimelineItemKind.Assistant:
                return ConvertAssistantEntryOnUi(controller, msg);

            case AwTimelineItemKind.Approval when msg.Approval is { } card:
                return ConvertApprovalEntryOnUi(msg.Id, card);

            case AwTimelineItemKind.Error:
                return new AcpEntryMessage
                {
                    Id = msg.Id,
                    Kind = AcpEntryKinds.Assistant,
                    ErrorText = Head(msg.Text, AcpLimits.TextChars),
                    StopReason = "error",
                    StopKind = AcpStopKinds.Error,
                };

            case AwTimelineItemKind.Interrupted:
                return new AcpEntryMessage
                {
                    Id = msg.Id,
                    Kind = AcpEntryKinds.Assistant,
                    Text = Head(msg.Text, AcpLimits.TextChars),
                    StopReason = "cancelled",
                    StopKind = AcpStopKinds.ManualStop,
                };

            default:
                return null;
        }
    }

    private static AcpEntryMessage ConvertAssistantEntryOnUi(AwAcpSessionController controller, AwTimelineMessageItem msg)
    {
        var liveMarkdown = controller.Bridge.GetLiveMarkdownTextOnUi(msg);
        var liveThinking = controller.Bridge.GetLiveThinkingTextOnUi(msg);

        List<AcpToolMessage>? tools = null;
        if (msg.ToolCalls.Count > 0)
        {
            tools = new List<AcpToolMessage>(msg.ToolCalls.Count);
            foreach (var tool in msg.ToolCalls)
            {
                tools.Add(ConvertToolOnUi(controller, tool));
            }
        }

        var blocks = new List<AcpBlockMessage>();
        var segments = msg.GetRenderSegments();
        for (var i = 0; i < segments.Count; i++)
        {
            switch (segments[i])
            {
                case AwWorkClusterSegment cluster:
                    foreach (var step in cluster.Steps)
                    {
                        if (step.IsThought)
                        {
                            var thought = step.ThoughtText;
                            if (!string.IsNullOrEmpty(thought))
                            {
                                blocks.Add(new AcpBlockMessage
                                {
                                    Id = step.Key,
                                    Kind = AcpBlockKinds.Thought,
                                    Text = Head(thought, AcpLimits.TextChars),
                                    IsStreaming = step.IsRunning && msg.IsStreaming,
                                });
                            }
                        }
                        else if (step.IsTool && step.Tool is { } toolStep)
                        {
                            blocks.Add(new AcpBlockMessage
                            {
                                Id = "tool-" + toolStep.Id,
                                Kind = AcpBlockKinds.Tool,
                                ToolId = toolStep.Id,
                                IsStreaming = toolStep.IsRunning,
                            });
                        }
                    }

                    break;

                case AwNoticeSegment notice:
                    blocks.Add(new AcpBlockMessage
                    {
                        Id = notice.Id,
                        Kind = AcpBlockKinds.Notice,
                        Text = Head(notice.Text, AcpLimits.TextChars),
                    });
                    break;

                case AwMarkdownSegment md:
                    var segText = controller.Bridge.GetLiveSegmentMarkdownOnUi(msg, md);
                    if (!string.IsNullOrEmpty(segText))
                    {
                        blocks.Add(new AcpBlockMessage
                        {
                            Id = md.Id,
                            Kind = AcpBlockKinds.Markdown,
                            Text = Head(segText, AcpLimits.TextChars),
                            IsStreaming = !md.IsSealed && msg.IsStreaming,
                        });
                    }

                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(msg.CompactionNotice))
        {
            blocks.Add(new AcpBlockMessage
            {
                Id = msg.Id + "-compaction",
                Kind = AcpBlockKinds.Notice,
                NoticeKind = AcpNoticeKinds.Compaction,
                Text = msg.CompactionNotice,
            });
        }

        if (!string.IsNullOrWhiteSpace(msg.SessionNotice))
        {
            blocks.Add(new AcpBlockMessage
            {
                Id = msg.Id + "-notice",
                Kind = AcpBlockKinds.Notice,
                NoticeKind = AcpNoticeKinds.StopReason,
                Text = msg.SessionNotice,
            });
        }

        return new AcpEntryMessage
        {
            Id = msg.Id,
            Kind = AcpEntryKinds.Assistant,
            Text = string.IsNullOrEmpty(liveMarkdown) ? null : Head(liveMarkdown, AcpLimits.TextChars),
            Thought = string.IsNullOrEmpty(liveThinking) ? null : Head(liveThinking, AcpLimits.TextChars),
            IsStreaming = msg.IsStreaming,
            Duration = NullIfWhiteSpace(msg.WorkGroupDurationText),
            Tools = tools,
            Blocks = blocks.Count > 0 ? blocks : null,
            AgentId = NullIfWhiteSpace(msg.AgentId) ?? NullIfWhiteSpace(controller.State.AgentId),
            AgentName = NullIfWhiteSpace(msg.AuthorName) ?? NullIfWhiteSpace(controller.State.AgentName),
        };
    }

    private static AcpToolMessage ConvertToolOnUi(AwAcpSessionController controller, AwToolCallStep tool)
    {
        var liveOutput = controller.Bridge.GetLiveToolOutputOnUi(tool);
        List<string>? diff = null;
        var added = 0;
        var removed = 0;
        if (tool.DiffLines.Count > 0)
        {
            var limit = Math.Min(tool.DiffLines.Count, AcpLimits.DiffLines);
            diff = new List<string>(limit);
            for (var i = 0; i < tool.DiffLines.Count; i++)
            {
                var line = tool.DiffLines[i];
                if (line.Kind == AwDiffLineKind.Add) added++;
                else if (line.Kind == AwDiffLineKind.Remove) removed++;
                if (i < limit)
                {
                    var prefix = line.Kind switch
                    {
                        AwDiffLineKind.Add => "+",
                        AwDiffLineKind.Remove => "-",
                        _ => " ",
                    };
                    diff.Add(prefix + line.Text);
                }
            }
        }

        return new AcpToolMessage
        {
            Id = tool.Id,
            Title = tool.DisplayTitle,
            Kind = string.IsNullOrWhiteSpace(tool.Kind) ? "other" : tool.Kind,
            Status = MapToolStatus(tool.Status),
            Command = NullIfWhiteSpace(tool.CommandPreview),
            Path = NullIfWhiteSpace(tool.DiffFilePath) ?? NullIfWhiteSpace(tool.PrimaryPath),
            Added = added,
            Removed = removed,
            ExitCode = tool.ExitCode,
            Output = string.IsNullOrEmpty(liveOutput) ? null : Tail(liveOutput, AcpLimits.ToolOutputChars),
            Diff = diff,
        };
    }

    private static AcpEntryMessage ConvertApprovalEntryOnUi(string entryId, AwApprovalCardState card)
    {
        if (card.Kind == AwApprovalKind.UserInput)
        {
            var fields = new List<AcpQuestionFieldMessage>();
            if (card.Questions.Count > 0)
            {
                foreach (var q in card.Questions)
                {
                    fields.Add(new AcpQuestionFieldMessage
                    {
                        Id = q.Id,
                        Prompt = q.Prompt,
                        MultiSelect = q.MultiSelect,
                        AllowFreeText = q.AllowFreeText,
                        Choices =
                        [
                            .. q.Options.Select(static o => new AcpOptionMessage
                            {
                                Id = o.Id,
                                Label = o.Label,
                                Detail = NullIfWhiteSpace(o.Description),
                            }),
                        ],
                    });
                }
            }
            else
            {
                fields.Add(new AcpQuestionFieldMessage
                {
                    Id = "q1",
                    Prompt = string.IsNullOrWhiteSpace(card.QuestionPrompt) ? card.Title : card.QuestionPrompt,
                    MultiSelect = false,
                    AllowFreeText = true,
                    Choices =
                    [
                        .. card.QuestionOptions.Select(static opt => new AcpOptionMessage { Id = opt, Label = opt }),
                    ],
                });
            }

            return new AcpEntryMessage
            {
                Id = entryId,
                Kind = AcpEntryKinds.Question,
                Question = new AcpQuestionMessage
                {
                    Title = card.Title,
                    Fields = fields,
                    IsResolved = card.IsResolved,
                    ResolvedSummary = NullIfWhiteSpace(card.ResolutionText),
                },
            };
        }

        return new AcpEntryMessage
        {
            Id = entryId,
            Kind = AcpEntryKinds.Permission,
            Permission = new AcpPermissionMessage
            {
                Title = card.Title,
                Detail = BuildApprovalDetail(card),
                Warning = NullIfWhiteSpace(card.WarningMessage),
                Options = BuildApprovalOptions(card),
                IsResolved = card.IsResolved,
                ResolvedSummary = NullIfWhiteSpace(card.ResolutionText),
            },
        };
    }

    private static string? BuildApprovalDetail(AwApprovalCardState card)
    {
        if (card.Kind == AwApprovalKind.Plan)
        {
            if (!string.IsNullOrWhiteSpace(card.PlanMarkdown))
            {
                return Head(card.PlanMarkdown, AcpLimits.TextChars);
            }

            if (card.PlanSteps.Count > 0)
            {
                return Head(string.Join('\n', card.PlanSteps), AcpLimits.TextChars);
            }
        }

        if (!string.IsNullOrWhiteSpace(card.ToolArguments))
        {
            return Head(card.ToolArguments, AcpLimits.ToolOutputChars);
        }

        if (!string.IsNullOrWhiteSpace(card.Description))
        {
            return Head(card.Description, AcpLimits.ToolOutputChars);
        }

        return NullIfWhiteSpace(card.Url);
    }

    private static List<AcpOptionMessage> BuildApprovalOptions(AwApprovalCardState card)
    {
        if (card.ActionOptions.Count > 0)
        {
            var mapped = new List<AcpOptionMessage>(card.ActionOptions.Count);
            foreach (var opt in card.ActionOptions)
            {
                var detail = opt.Variant switch
                {
                    "primary" => "allow_once",
                    "ghost" => "reject_once",
                    _ => opt.Id.Contains("always", StringComparison.OrdinalIgnoreCase)
                        || opt.Label.Contains("always", StringComparison.OrdinalIgnoreCase)
                        || opt.Label.Contains("始终", StringComparison.Ordinal)
                        ? "allow_always"
                        : "allow_once",
                };
                mapped.Add(new AcpOptionMessage { Id = opt.Id, Label = opt.Label, Detail = detail });
            }

            return mapped;
        }

        var zh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var options = new List<AcpOptionMessage>(3)
        {
            new() { Id = "allow_once", Label = zh ? "允许" : "Allow", Detail = "allow_once" },
        };
        if (card.SupportsApproveAlways && card.Kind == AwApprovalKind.ToolPermission)
        {
            options.Add(new AcpOptionMessage { Id = "allow_always", Label = zh ? "始终允许" : "Always allow", Detail = "allow_always" });
        }

        options.Add(new AcpOptionMessage { Id = "reject_once", Label = zh ? "拒绝" : "Reject", Detail = "reject_once" });
        return options;
    }

    private static AcpComposerMessage BuildComposerOnUi(AwAcpSessionController controller, List<AcpSlashCommandMessage>? commands)
    {
        var composer = controller.State.Composer;
        var currentEngineId = controller.State.AgentId;

        var models = new List<AcpOptionMessage>();
        foreach (var model in composer.EnginePicker.Models)
        {
            if (!string.IsNullOrWhiteSpace(currentEngineId)
                && !string.Equals(model.EngineId, currentEngineId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            models.Add(new AcpOptionMessage
            {
                Id = model.Id,
                Label = model.Label,
                Detail = NullIfWhiteSpace(model.Description),
                Meta = NullIfWhiteSpace(model.Meta),
            });
        }

        if (models.Count == 0 && !string.IsNullOrWhiteSpace(composer.SelectedModelId))
        {
            models.Add(new AcpOptionMessage
            {
                Id = composer.SelectedModelId,
                Label = string.IsNullOrWhiteSpace(composer.SelectedModelLabel) ? composer.SelectedModelId : composer.SelectedModelLabel,
            });
        }

        var modes = composer.ModeChoices.Select(static m => new AcpOptionMessage
        {
            Id = m.Id,
            Label = m.Label,
            Detail = NullIfWhiteSpace(m.Description),
        }).ToList();

        var efforts = new List<AcpOptionMessage>();
        string? currentEffort = null;
        if (composer.ShowEffortSelector && composer.EffortLabels.Count > 0)
        {
            var wireValues = controller.Bridge.EffortOptionValues;
            for (var i = 0; i < composer.EffortLabels.Count; i++)
            {
                var id = i < wireValues.Count && !string.IsNullOrWhiteSpace(wireValues[i])
                    ? wireValues[i]
                    : composer.EffortLabels[i].ToLowerInvariant();
                efforts.Add(new AcpOptionMessage { Id = id, Label = composer.EffortLabels[i] });
                if (i == composer.SelectedEffortIndex)
                {
                    currentEffort = id;
                }
            }
        }

        List<AcpOptionMessage>? permissions = null;
        string? currentPermission = null;
        if (composer.ShowPermissionSelector && composer.PermissionStops.Count > 0)
        {
            permissions =
            [
                .. composer.PermissionStops.Select(static p => new AcpOptionMessage
                {
                    Id = p.Id == "bypassPermissions" ? PermissionModes.Full : p.Id,
                    Label = p.Label,
                    Detail = NullIfWhiteSpace(p.Description),
                }),
            ];
            currentPermission = AwAcpSessionController.NormalizePermissionMode(composer.SelectedPermissionId);
        }

        List<AcpCustomOptionMessage>? customOptions = null;
        if (composer.CustomConfigOptions.Count > 0)
        {
            customOptions =
            [
                .. composer.CustomConfigOptions.Select(static c => new AcpCustomOptionMessage
                {
                    Id = c.Id,
                    Name = c.Name,
                    Description = NullIfWhiteSpace(c.Description),
                    IsBoolean = c.IsBoolean,
                    BoolValue = c.BoolValue,
                    SelectedValue = c.IsBoolean ? null : NullIfWhiteSpace(c.SelectedChoiceId),
                    Choices = c.IsBoolean || c.Choices.Count == 0
                        ? null
                        : [.. c.Choices.Select(static ch => new AcpOptionMessage { Id = ch.Id, Label = ch.Label, Detail = NullIfWhiteSpace(ch.Description) })],
                }),
            ];
        }

        return new AcpComposerMessage
        {
            Models = models,
            Model = NullIfWhiteSpace(composer.SelectedModelId),
            Modes = modes,
            Mode = NullIfWhiteSpace(composer.SelectedModeId),
            Efforts = efforts,
            Effort = currentEffort,
            Permissions = permissions,
            Permission = currentPermission,
            ShowFastToggle = composer.ShowFastToggle ? true : null,
            FastMode = composer.ShowFastToggle ? composer.FastMode : null,
            ShowThinkingToggle = composer.ShowThinkingToggle ? true : null,
            ThinkingEnabled = composer.ShowThinkingToggle ? composer.ThinkingEnabled : null,
            CustomOptions = customOptions,
            PromptSuggestion = NullIfWhiteSpace(composer.PromptSuggestion),
            Commands = commands,
        };
    }

    private static List<AcpSwitchableAgentMessage> BuildSwitchableAgentsOnUi(AwAcpSessionController controller)
    {
        var picker = controller.State.Composer.EnginePicker;
        if (picker.Engines.Count == 0)
        {
            return [];
        }

        var currentAgentId = controller.State.AgentId;
        var result = new List<AcpSwitchableAgentMessage>(picker.Engines.Count);
        foreach (var engine in picker.Engines)
        {
            var agentId = !string.IsNullOrWhiteSpace(engine.AgentId) ? engine.AgentId : engine.Id;
            if (string.IsNullOrWhiteSpace(agentId))
            {
                continue;
            }

            var models = new List<AcpSwitchableModelMessage>();
            foreach (var model in picker.Models)
            {
                if (!string.Equals(model.EngineId, agentId, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(model.EngineId, engine.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                models.Add(new AcpSwitchableModelMessage
                {
                    Id = model.Id,
                    Label = model.Label,
                    Note = NullIfWhiteSpace(model.Description),
                    ProviderName = NullIfWhiteSpace(model.Meta),
                });
            }

            result.Add(new AcpSwitchableAgentMessage
            {
                Id = agentId,
                Name = string.IsNullOrWhiteSpace(engine.Name) ? agentId : engine.Name,
                IsCurrent = string.Equals(agentId, currentAgentId, StringComparison.OrdinalIgnoreCase),
                Models = models,
            });
        }

        return result;
    }

    internal const string CompactCommandDescription = "Compress the context into a summary to free up space";

    /// <summary>Builds the wire slash-command list; the unified /compact row is materialized from the picker flag.</summary>
    internal static List<AcpSlashCommandMessage>? BuildComposerCommands(AwMentionPickerState picker)
    {
        var commands = new List<AcpSlashCommandMessage>(Math.Min(picker.AllItems.Count + 1, AcpLimits.ComposerCommands));
        // /compact keeps the first slot even past the count cap, preferring the agent's own row when it offers one.
        if (FindCompactRow(picker) is { } nativeCompact)
        {
            commands.Add(new AcpSlashCommandMessage
            {
                Name = "compact",
                Description = TruncateText(nativeCompact.Subtitle ?? string.Empty, AcpLimits.ComposerCommandDescriptionChars),
                Prefix = "/",
            });
        }
        else if (picker.OffersCompactCommand)
        {
            commands.Add(new AcpSlashCommandMessage
            {
                Name = "compact",
                Description = CompactCommandDescription,
                Prefix = "/",
            });
        }

        foreach (var row in picker.AllItems)
        {
            if (commands.Count >= AcpLimits.ComposerCommands) break;
            if (row.Category != AwMentionCategory.Commands) continue;
            var name = NormalizeCommandName(row.Title);
            if (string.IsNullOrWhiteSpace(name) || IsCompactName(name)) continue;
            commands.Add(new AcpSlashCommandMessage
            {
                Name = TruncateText(name, AcpLimits.ComposerCommandNameChars),
                Description = TruncateText(row.Subtitle ?? string.Empty, AcpLimits.ComposerCommandDescriptionChars),
                Prefix = "/",
            });
        }

        return AcpComposerCommandBudget.Trim(commands);
    }

    private static AwMentionRow? FindCompactRow(AwMentionPickerState picker)
    {
        foreach (var row in picker.AllItems)
        {
            if (row.Category == AwMentionCategory.Commands && IsCompactName(NormalizeCommandName(row.Title)))
            {
                return row;
            }
        }

        return null;
    }

    private static string NormalizeCommandName(string title) =>
        title.Trim().TrimStart('/').Trim();

    private static bool IsCompactName(string name) =>
        string.Equals(name.Trim(), "compact", StringComparison.OrdinalIgnoreCase);

    private static string TruncateText(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars];

    private static List<AcpWorkflowTaskMessage> BuildTasksOnUi(AwAcpSessionController controller) =>
        [
            .. controller.State.ActivityTray.WorkflowTasks.Select(static t => new AcpWorkflowTaskMessage
            {
                Id = t.Id,
                Title = t.DisplayTitle,
                Status = string.IsNullOrWhiteSpace(t.Status) ? "pending" : t.Status,
                ActiveForm = NullIfWhiteSpace(t.ActiveForm),
                Owner = NullIfWhiteSpace(t.Owner),
            }),
        ];

    private static List<AcpSubagentMessage> BuildSubagentsOnUi(AwAcpSessionController controller) =>
        [
            .. controller.State.ActivityTray.Subagents.Select(static s => new AcpSubagentMessage
            {
                Id = s.Id,
                AgentType = s.AgentType,
                Description = NullIfWhiteSpace(s.Description),
                Prompt = NullIfWhiteSpace(s.Prompt),
                Model = NullIfWhiteSpace(s.Model),
                WorktreeIsolation = NullIfWhiteSpace(s.WorktreeIsolation),
                IsBackground = s.IsBackground,
                Status = s.State switch
                {
                    Octopus.Agents.Subagents.SubagentState.Running => "running",
                    Octopus.Agents.Subagents.SubagentState.Done => "done",
                    Octopus.Agents.Subagents.SubagentState.Failed => "failed",
                    _ => "interrupted",
                },
                StartedAt = s.StartedAt,
                EndedAt = s.EndedAt,
                LastAction = NullIfWhiteSpace(s.LastAction),
                Summary = NullIfWhiteSpace(s.Summary),
                Steps = s.Steps.Count > 0
                    ?
                    [
                        .. s.Steps.Select(static st => new AcpSubagentStepMessage
                        {
                            Id = st.Id,
                            ToolName = st.ToolName,
                            Kind = st.Kind,
                            Target = NullIfWhiteSpace(st.Target),
                            Status = st.Status,
                        }),
                    ]
                    : null,
            }),
        ];

    private static List<AcpQueuedPromptMessage> BuildQueuedPromptsOnUi(AwAcpSessionController controller) =>
        [
            .. controller.State.QueuedPrompts.QueuedPrompts.Select(static q => new AcpQueuedPromptMessage
            {
                Id = q.Id,
                Text = string.IsNullOrWhiteSpace(q.FullTooltip) ? q.PreviewText : q.FullTooltip,
                Attachments = q.Payload is { Attachments.Count: > 0 }
                    ? [.. q.Payload.Attachments.Select(static a => a.Label)]
                    : null,
            }),
        ];

    private static string ResolveStateOnUi(AwAcpSessionController controller)
    {
        var state = controller.State;
        if (controller.Bridge.HasPendingApprovals)
        {
            return AcpStates.Waiting;
        }

        if (controller.IsBusy)
        {
            return AcpStates.Working;
        }

        if (state.IsConnecting || state.IsLoadingHistory)
        {
            return AcpStates.Connecting;
        }

        if (!controller.IsConnected && !string.IsNullOrWhiteSpace(state.ErrorBanner))
        {
            return AcpStates.Error;
        }

        if (!controller.IsConnected && state.IsAuthRequired)
        {
            return AcpStates.Waiting;
        }

        return controller.IsConnected ? AcpStates.Ready : AcpStates.Connecting;
    }

    private static string MapToolStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "completed" or "done" => "completed",
        "failed" or "error" => "failed",
        "pending" => "pending",
        _ => "in_progress",
    };

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static string Head(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars];

    private static string Tail(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[^maxChars..];

    private static bool IsImagePath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DesktopConversationMirror : IDisposable
    {
        private readonly AwDesktopConversationHost _owner;
        private readonly string _itemId;
        private readonly AwAcpSessionController _controller;
        private readonly Lock _subscribersGate = new();
        private readonly List<Action<AcpUpdateMessage>> _subscribers = [];
        private readonly HashSet<AwTimelineMessageItem> _watchedMessages = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<AwToolCallStep> _watchedTools = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<AwApprovalCardState> _watchedApprovals = new(ReferenceEqualityComparer.Instance);
        private Timer? _coalesceTimer;
        private int _flushScheduled;
        private bool _subscribedToController;
        private bool _disposed;

        // UI-thread-only diff baseline.
        private readonly Dictionary<string, string> _lastEntryJson = new(StringComparer.Ordinal);
        private readonly List<string> _lastEntryOrder = [];
        private string? _lastState;
        private string? _lastStatusDetail;
        private string? _lastErrorText;
        private string? _lastAgentId;
        private string? _lastAgentName;
        private string? _lastComposerJson;
        private string? _lastTasksJson;
        private string? _lastSubagentsJson;
        private string? _lastQueuedJson;
        private string? _lastSwitchableHash;

        // UI-thread-only cache of the wire command list, keyed by the picker's command revision.
        private int _cachedCommandsRevision = -1;
        private bool _cachedOffersCompact;
        private List<AcpSlashCommandMessage>? _cachedCommands;

        public DesktopConversationMirror(AwDesktopConversationHost owner, string itemId, AwAcpSessionController controller)
        {
            _owner = owner;
            _itemId = itemId;
            _controller = controller;
        }

        public AwAcpSessionController Controller => _controller;

        private List<AcpSlashCommandMessage>? GetCommandsOnUi()
        {
            var picker = _controller.State.Composer.MentionPicker;
            if (_cachedCommandsRevision == picker.CommandsRevision && _cachedOffersCompact == picker.OffersCompactCommand)
            {
                return _cachedCommands;
            }

            _cachedCommands = BuildComposerCommands(picker);
            _cachedCommandsRevision = picker.CommandsRevision;
            _cachedOffersCompact = picker.OffersCompactCommand;
            return _cachedCommands;
        }

        public bool IsDisposed => Volatile.Read(ref _disposed);

        public async Task<IAcpAttachment?> AttachAsync(Action<AcpUpdateMessage> updated, CancellationToken cancellationToken)
        {
            if (IsDisposed || _controller.IsDisposed || _controller.IsIdleSuspended)
            {
                return null;
            }

            AcpSnapshotMessage? snapshot = null;
            await _owner.RunOnUiAsync(() =>
            {
                if (_disposed || _controller.IsDisposed || _controller.IsIdleSuspended)
                {
                    return;
                }

                EnsureSubscribedOnUi();
                snapshot = CaptureSnapshotAndResetBaselineOnUi();
                lock (_subscribersGate)
                {
                    if (!_disposed)
                    {
                        _subscribers.Add(updated);
                    }
                }
            }, cancellationToken).ConfigureAwait(false);

            return snapshot is null ? null : new Attachment(this, updated, snapshot);
        }

        private void Detach(Action<AcpUpdateMessage> updated)
        {
            var empty = false;
            lock (_subscribersGate)
            {
                _subscribers.Remove(updated);
                empty = _subscribers.Count == 0;
            }

            if (empty)
            {
                _owner.RemoveMirror(_itemId, this);
                Dispose();
            }
        }

        private void EnsureSubscribedOnUi()
        {
            if (_subscribedToController)
            {
                return;
            }

            _subscribedToController = true;
            var state = _controller.State;
            state.PropertyChanged += OnAnyChanged;
            state.Messages.CollectionChanged += OnMessagesChanged;
            state.MessagesBatchCommitted += OnAnyEvent;
            state.StreamingChunkReceived += OnAnyEvent;
            state.Composer.PropertyChanged += OnAnyChanged;
            state.Composer.ModeChoices.CollectionChanged += OnAnyCollectionChanged;
            state.Composer.EffortLabels.CollectionChanged += OnAnyCollectionChanged;
            state.Composer.CustomConfigOptions.CollectionChanged += OnAnyCollectionChanged;
            state.Composer.EnginePicker.Models.CollectionChanged += OnAnyCollectionChanged;
            state.Composer.MentionPicker.AllItems.CollectionChanged += OnMentionItemsChanged;
            state.Composer.MentionPicker.SlashCommandsChanged += OnSlashCommandsChanged;
            state.QueuedPrompts.PropertyChanged += OnAnyChanged;
            state.QueuedPrompts.QueuedPrompts.CollectionChanged += OnAnyCollectionChanged;
            state.ActivityTray.PropertyChanged += OnAnyChanged;
            state.ActivityTray.WorkflowTasks.CollectionChanged += OnAnyCollectionChanged;
            state.ActivityTray.Subagents.CollectionChanged += OnAnyCollectionChanged;
            _controller.Bridge.RemoteMirrorChanged += OnBridgeMirrorChanged;
            _controller.RemoteMirrorDetached += OnControllerDetached;

            foreach (var msg in state.Messages)
            {
                WatchMessageOnUi(msg);
            }
        }

        private void UnsubscribeOnUi()
        {
            if (!_subscribedToController)
            {
                return;
            }

            _subscribedToController = false;
            var state = _controller.State;
            state.PropertyChanged -= OnAnyChanged;
            state.Messages.CollectionChanged -= OnMessagesChanged;
            state.MessagesBatchCommitted -= OnAnyEvent;
            state.StreamingChunkReceived -= OnAnyEvent;
            state.Composer.PropertyChanged -= OnAnyChanged;
            state.Composer.ModeChoices.CollectionChanged -= OnAnyCollectionChanged;
            state.Composer.EffortLabels.CollectionChanged -= OnAnyCollectionChanged;
            state.Composer.CustomConfigOptions.CollectionChanged -= OnAnyCollectionChanged;
            state.Composer.EnginePicker.Models.CollectionChanged -= OnAnyCollectionChanged;
            state.Composer.MentionPicker.AllItems.CollectionChanged -= OnMentionItemsChanged;
            state.Composer.MentionPicker.SlashCommandsChanged -= OnSlashCommandsChanged;
            state.QueuedPrompts.PropertyChanged -= OnAnyChanged;
            state.QueuedPrompts.QueuedPrompts.CollectionChanged -= OnAnyCollectionChanged;
            state.ActivityTray.PropertyChanged -= OnAnyChanged;
            state.ActivityTray.WorkflowTasks.CollectionChanged -= OnAnyCollectionChanged;
            state.ActivityTray.Subagents.CollectionChanged -= OnAnyCollectionChanged;
            _controller.Bridge.RemoteMirrorChanged -= OnBridgeMirrorChanged;
            _controller.RemoteMirrorDetached -= OnControllerDetached;

            foreach (var msg in _watchedMessages)
            {
                msg.PropertyChanged -= OnAnyChanged;
                msg.ToolCalls.CollectionChanged -= OnToolCallsChanged;
            }

            foreach (var tool in _watchedTools)
            {
                tool.PropertyChanged -= OnAnyChanged;
                tool.DiffLines.CollectionChanged -= OnAnyCollectionChanged;
            }

            foreach (var approval in _watchedApprovals)
            {
                approval.PropertyChanged -= OnAnyChanged;
                approval.ActionOptions.CollectionChanged -= OnAnyCollectionChanged;
            }

            _watchedMessages.Clear();
            _watchedTools.Clear();
            _watchedApprovals.Clear();
        }

        private void WatchMessageOnUi(AwTimelineMessageItem msg)
        {
            if (!_watchedMessages.Add(msg))
            {
                return;
            }

            msg.PropertyChanged += OnAnyChanged;
            msg.ToolCalls.CollectionChanged += OnToolCallsChanged;
            foreach (var tool in msg.ToolCalls)
            {
                WatchToolOnUi(tool);
            }

            if (msg.Approval is { } card && _watchedApprovals.Add(card))
            {
                card.PropertyChanged += OnAnyChanged;
                card.ActionOptions.CollectionChanged += OnAnyCollectionChanged;
            }
        }

        private void UnwatchMessageOnUi(AwTimelineMessageItem msg)
        {
            if (!_watchedMessages.Remove(msg))
            {
                return;
            }

            msg.PropertyChanged -= OnAnyChanged;
            msg.ToolCalls.CollectionChanged -= OnToolCallsChanged;
            foreach (var tool in msg.ToolCalls)
            {
                if (_watchedTools.Remove(tool))
                {
                    tool.PropertyChanged -= OnAnyChanged;
                    tool.DiffLines.CollectionChanged -= OnAnyCollectionChanged;
                }
            }

            if (msg.Approval is { } card && _watchedApprovals.Remove(card))
            {
                card.PropertyChanged -= OnAnyChanged;
                card.ActionOptions.CollectionChanged -= OnAnyCollectionChanged;
            }
        }

        private void WatchToolOnUi(AwToolCallStep tool)
        {
            if (!_watchedTools.Add(tool))
            {
                return;
            }

            tool.PropertyChanged += OnAnyChanged;
            tool.DiffLines.CollectionChanged += OnAnyCollectionChanged;
        }

        private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            if (e.OldItems is not null)
            {
                foreach (var oldItem in e.OldItems)
                {
                    if (oldItem is AwTimelineMessageItem msg)
                    {
                        UnwatchMessageOnUi(msg);
                    }
                }
            }

            if (e.NewItems is not null)
            {
                foreach (var newItem in e.NewItems)
                {
                    if (newItem is AwTimelineMessageItem msg)
                    {
                        WatchMessageOnUi(msg);
                    }
                }
            }

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                foreach (var msg in _watchedMessages.ToList())
                {
                    UnwatchMessageOnUi(msg);
                }

                foreach (var msg in _controller.State.Messages)
                {
                    WatchMessageOnUi(msg);
                }
            }

            ScheduleFlush();
        }

        private void OnToolCallsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            if (e.NewItems is not null)
            {
                foreach (var item in e.NewItems)
                {
                    if (item is AwToolCallStep tool)
                    {
                        WatchToolOnUi(tool);
                    }
                }
            }

            ScheduleFlush();
        }

        private void OnAnyChanged(object? sender, PropertyChangedEventArgs e) => ScheduleFlush();

        private void OnAnyCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleFlush();

        private void OnMentionItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_disposed || !AffectsCommands(e))
            {
                return;
            }

            _cachedCommandsRevision = -1;
            ScheduleFlush();
        }

        private void OnSlashCommandsChanged()
        {
            if (_disposed)
            {
                return;
            }

            _cachedCommandsRevision = -1;
            ScheduleFlush();
        }

        private static bool AffectsCommands(NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                return true;
            }

            if (e.NewItems is not null)
            {
                foreach (var item in e.NewItems)
                {
                    if (item is AwMentionRow { Category: AwMentionCategory.Commands })
                    {
                        return true;
                    }
                }
            }

            if (e.OldItems is not null)
            {
                foreach (var item in e.OldItems)
                {
                    if (item is AwMentionRow { Category: AwMentionCategory.Commands })
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private void OnAnyEvent(object? sender, EventArgs e) => ScheduleFlush();

        private void OnBridgeMirrorChanged() => ScheduleFlush();

        private void OnControllerDetached(object? sender, EventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            Broadcast(new AcpUpdateMessage { ItemId = _itemId, Resync = true });
            _owner.RemoveMirror(_itemId, this);
            Dispose();
        }

        private void ScheduleFlush()
        {
            if (_disposed)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0)
            {
                return;
            }

            lock (_subscribersGate)
            {
                if (_disposed)
                {
                    Volatile.Write(ref _flushScheduled, 0);
                    return;
                }

                _coalesceTimer ??= new Timer(static state => ((DesktopConversationMirror)state!).OnCoalesceTimerElapsed(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _coalesceTimer.Change(CoalesceDelay, Timeout.InfiniteTimeSpan);
            }
        }

        private void OnCoalesceTimerElapsed()
        {
            Volatile.Write(ref _flushScheduled, 0);
            if (_disposed)
            {
                return;
            }

            _owner.PostOnUi(FlushOnUi);
        }

        private AcpSnapshotMessage CaptureSnapshotAndResetBaselineOnUi()
        {
            var allEntries = BuildAllEntriesOnUi(_controller);
            var windowEntries = SliceSnapshotWindow(allEntries, out var hasEarlier);
            var state = ResolveStateOnUi(_controller);
            var statusDetail = NullIfWhiteSpace(_controller.State.StatusText);
            var errorText = NullIfWhiteSpace(_controller.State.ErrorBanner);
            var agentId = NullIfWhiteSpace(_controller.State.AgentId);
            var agentName = _controller.State.AgentName;
            var composer = BuildComposerOnUi(_controller, GetCommandsOnUi());
            var tasks = BuildTasksOnUi(_controller);
            var subagents = BuildSubagentsOnUi(_controller);
            var queued = BuildQueuedPromptsOnUi(_controller);
            var switchable = BuildSwitchableAgentsOnUi(_controller);

            _lastEntryJson.Clear();
            _lastEntryOrder.Clear();
            foreach (var entry in windowEntries)
            {
                _lastEntryOrder.Add(entry.Id);
                _lastEntryJson[entry.Id] = Serialize(entry, RemoteJsonContext.Default.AcpEntryMessage);
            }

            _lastState = state;
            _lastStatusDetail = statusDetail;
            _lastErrorText = errorText;
            _lastAgentId = agentId;
            _lastAgentName = agentName;
            _lastComposerJson = Serialize(composer, RemoteJsonContext.Default.AcpComposerMessage);
            _lastTasksJson = Serialize(tasks, RemoteJsonContext.Default.ListAcpWorkflowTaskMessage);
            _lastSubagentsJson = Serialize(subagents, RemoteJsonContext.Default.ListAcpSubagentMessage);
            _lastQueuedJson = Serialize(queued, RemoteJsonContext.Default.ListAcpQueuedPromptMessage);
            _lastSwitchableHash = SyncDigest.ComputeSwitchableAgents(switchable.Count > 0 ? switchable : null);

            return new AcpSnapshotMessage
            {
                ItemId = _itemId,
                ProtocolVersion = AcpProtocolVersions.V2,
                State = state,
                StatusDetail = statusDetail,
                ErrorText = errorText,
                AgentId = agentId,
                AgentName = agentName,
                Entries = windowEntries,
                HasEarlier = hasEarlier,
                QueuedCount = queued.Count,
                QueuedPrompts = queued,
                Composer = composer,
                Tasks = tasks.Count > 0 ? tasks : null,
                SwitchableAgents = switchable.Count > 0 ? switchable : null,
                Subagents = subagents.Count > 0 ? subagents : null,
            };
        }

        private void FlushOnUi()
        {
            if (_disposed || _controller.IsDisposed || _controller.IsIdleSuspended)
            {
                return;
            }

            var allEntries = BuildAllEntriesOnUi(_controller);
            var allIds = new HashSet<string>(allEntries.Count, StringComparer.Ordinal);
            foreach (var entry in allEntries)
            {
                allIds.Add(entry.Id);
            }

            var windowEntries = SliceSnapshotWindow(allEntries, out _);
            var upserts = new List<AcpEntryMessage>();
            var removed = new List<string>();

            foreach (var oldId in _lastEntryOrder)
            {
                if (!allIds.Contains(oldId))
                {
                    removed.Add(oldId);
                }
            }

            var nextJson = new Dictionary<string, string>(windowEntries.Count, StringComparer.Ordinal);
            var nextOrder = new List<string>(windowEntries.Count);
            for (var i = 0; i < windowEntries.Count; i++)
            {
                var entry = windowEntries[i];
                var json = Serialize(entry, RemoteJsonContext.Default.AcpEntryMessage);
                nextOrder.Add(entry.Id);
                nextJson[entry.Id] = json;

                if (!_lastEntryJson.TryGetValue(entry.Id, out var prevJson))
                {
                    entry.AfterId = i > 0 ? windowEntries[i - 1].Id : null;
                    upserts.Add(entry);
                }
                else if (!string.Equals(prevJson, json, StringComparison.Ordinal))
                {
                    upserts.Add(entry);
                }
            }

            _lastEntryJson.Clear();
            foreach (var (id, json) in nextJson)
            {
                _lastEntryJson[id] = json;
            }

            _lastEntryOrder.Clear();
            _lastEntryOrder.AddRange(nextOrder);

            var state = ResolveStateOnUi(_controller);
            var statusDetail = NullIfWhiteSpace(_controller.State.StatusText);
            var errorText = NullIfWhiteSpace(_controller.State.ErrorBanner);
            var agentId = NullIfWhiteSpace(_controller.State.AgentId);
            var agentName = _controller.State.AgentName;
            var composer = BuildComposerOnUi(_controller, GetCommandsOnUi());
            var tasks = BuildTasksOnUi(_controller);
            var subagents = BuildSubagentsOnUi(_controller);
            var queued = BuildQueuedPromptsOnUi(_controller);
            var switchable = BuildSwitchableAgentsOnUi(_controller);

            var composerJson = Serialize(composer, RemoteJsonContext.Default.AcpComposerMessage);
            var tasksJson = Serialize(tasks, RemoteJsonContext.Default.ListAcpWorkflowTaskMessage);
            var subagentsJson = Serialize(subagents, RemoteJsonContext.Default.ListAcpSubagentMessage);
            var queuedJson = Serialize(queued, RemoteJsonContext.Default.ListAcpQueuedPromptMessage);
            var switchableHash = SyncDigest.ComputeSwitchableAgents(switchable.Count > 0 ? switchable : null);

            var update = new AcpUpdateMessage
            {
                ItemId = _itemId,
                Upserts = upserts,
                Removed = removed,
            };

            var changed = upserts.Count > 0 || removed.Count > 0;
            if (!string.Equals(_lastState, state, StringComparison.Ordinal))
            {
                _lastState = state;
                update.State = state;
                changed = true;
            }

            if (!string.Equals(_lastStatusDetail, statusDetail, StringComparison.Ordinal))
            {
                _lastStatusDetail = statusDetail;
                update.StatusDetail = statusDetail ?? string.Empty;
                changed = true;
            }

            if (!string.Equals(_lastErrorText, errorText, StringComparison.Ordinal))
            {
                _lastErrorText = errorText;
                update.ErrorText = errorText ?? string.Empty;
                changed = true;
            }

            if (!string.Equals(_lastAgentId, agentId, StringComparison.Ordinal))
            {
                _lastAgentId = agentId;
                update.AgentId = agentId;
                changed = true;
            }

            if (!string.Equals(_lastAgentName, agentName, StringComparison.Ordinal))
            {
                _lastAgentName = agentName;
                update.AgentName = agentName;
                changed = true;
            }

            if (!string.Equals(_lastComposerJson, composerJson, StringComparison.Ordinal))
            {
                _lastComposerJson = composerJson;
                update.Composer = composer;
                changed = true;
            }

            if (!string.Equals(_lastTasksJson, tasksJson, StringComparison.Ordinal))
            {
                _lastTasksJson = tasksJson;
                update.Tasks = tasks;
                changed = true;
            }

            if (!string.Equals(_lastSubagentsJson, subagentsJson, StringComparison.Ordinal))
            {
                _lastSubagentsJson = subagentsJson;
                update.Subagents = subagents;
                changed = true;
            }

            if (!string.Equals(_lastSwitchableHash, switchableHash, StringComparison.Ordinal))
            {
                _lastSwitchableHash = switchableHash;
                update.SwitchableAgents = switchable;
                changed = true;
            }

            if (!string.Equals(_lastQueuedJson, queuedJson, StringComparison.Ordinal))
            {
                _lastQueuedJson = queuedJson;
                update.QueuedCount = queued.Count;
                update.QueuedPrompts = queued;
                changed = true;
            }

            if (changed)
            {
                Broadcast(update);
            }
        }

        private static List<AcpEntryMessage> SliceSnapshotWindow(List<AcpEntryMessage> all, out bool hasEarlier)
        {
            var start = Math.Max(0, all.Count - AcpLimits.SnapshotEntries);
            var streaming = all.FindIndex(static e => e.IsStreaming);
            if (streaming >= 0 && streaming < start)
            {
                start = streaming;
            }

            hasEarlier = start > 0;
            return all.GetRange(start, all.Count - start);
        }

        private static string Serialize<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
            JsonSerializer.Serialize(value, typeInfo);

        private void Broadcast(AcpUpdateMessage update)
        {
            Action<AcpUpdateMessage>[] targets;
            lock (_subscribersGate)
            {
                if (_subscribers.Count == 0)
                {
                    return;
                }

                targets = [.. _subscribers];
            }

            foreach (var target in targets)
            {
                try
                {
                    target(update);
                }
                catch (Exception)
                {
                    // One failing remote subscriber must never break desktop or sibling subscribers.
                }
            }
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            lock (_subscribersGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _subscribers.Clear();
                _coalesceTimer?.Dispose();
                _coalesceTimer = null;
            }

            _owner.PostOnUi(UnsubscribeOnUi);
        }

        private sealed class Attachment(DesktopConversationMirror mirror, Action<AcpUpdateMessage> callback, AcpSnapshotMessage snapshot)
            : IAcpAttachment
        {
            private int _disposed;

            public AcpSnapshotMessage Snapshot => snapshot;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    mirror.Detach(callback);
                }
            }
        }
    }
}
