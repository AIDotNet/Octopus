using System.Runtime.CompilerServices;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Headless;

/// <summary>Regenerating a reply: the conversation goes back to before the prompt that led to it and sends that prompt again.</summary>
public sealed partial class HeadlessAcpConversation
{
    // Entries only carry shortened text and attachment names, so what was really sent is kept beside them.
    private readonly ConditionalWeakTable<AcpEntryMessage, QueuedPromptItem> _sentPrompts = [];

    /// <summary>
    /// Removes the prompt at or above <paramref name="entryId"/> and everything after it, and sends it again to a new
    /// session that is told what was said before. Does nothing while a turn runs.
    /// </summary>
    public async Task RetryTurnAsync(string entryId)
    {
        DetachedSession detached;
        List<string> removedIds;
        List<QueuedPromptItem> droppedPrompts;
        AcpUpdateMessage update;
        string? selectedModel;

        lock (_gate)
        {
            if (_disposed)
            {
                throw new RemoteException(RemoteMethods.NotFound, $"Conversation closed: {_item.Id}");
            }

            if (_isTurnActive)
            {
                return;
            }

            var index = _entries.FindIndex(e => string.Equals(e.Id, entryId, StringComparison.Ordinal));
            var promptIndex = index < 0 ? -1 : _entries.FindLastIndex(index, static e => e.Kind == AcpEntryKinds.User);
            if (promptIndex < 0)
            {
                throw new RemoteException(RemoteMethods.NotFound, "The message to regenerate is no longer part of the conversation.");
            }

            var entry = _entries[promptIndex];
            if (!_sentPrompts.TryGetValue(entry, out var sent))
            {
                // Replayed or forked history: the text is all there is, which is not enough for a prompt that had files.
                if (entry.Attachments is { Count: > 0 } || string.IsNullOrWhiteSpace(entry.Text))
                {
                    throw new RemoteException(
                        RemoteMethods.NotFound,
                        "The files sent with that message are no longer available, so it cannot be sent again.");
                }

                sent = new QueuedPromptItem(Id: "", Text: entry.Text, Attachments: null);
            }

            removedIds = [.. _entries.Skip(promptIndex).Select(static e => e.Id)];
            _entries.RemoveRange(promptIndex, _entries.Count - promptIndex);
            _activeAssistant = null;

            droppedPrompts = [.. _queuedPrompts];
            _queuedPrompts.Clear();
            // Sent by a person now, whatever sent it the first time.
            _queuedPrompts.Add(new QueuedPromptItem(
                Id: $"q{Interlocked.Increment(ref _queueSeq)}",
                Text: sent.Text,
                Attachments: sent.Attachments,
                AgentText: sent.AgentText,
                KeepOnFailure: true));

            detached = DetachSessionLocked();
            _resumeSessionId = null;
            _item.AcpSessionId = null;
            _item.Launch?.SessionId = null;
            _pendingHandoff = Blank(BuildHandoff(_entries, _definition.Name, _project.Path));
            _handoffTried = false;

            _contextUsed = 0;
            _contextSize = 0;
            _lastTelemetryStreamTickMs = 0;
            _tasks = null;
            _promptSuggestion = null;
            _errorText = null;
            _state = AcpStates.Connecting;
            _statusDetail = $"Starting {_definition.Name}...";
            _composer = BuildComposerLocked();
            selectedModel = _selectedModelId ?? _composer.Model;

            update = new AcpUpdateMessage
            {
                ItemId = _item.Id,
                Removed = removedIds,
                State = _state,
                StatusDetail = _statusDetail,
                ErrorText = "",
                Composer = CloneComposer(_composer),
                QueuedCount = _queuedPrompts.Count,
                QueuedPrompts = BuildQueuedPromptsLocked(),
                Tasks = [],
            };
        }

        _telemetry?.Remove(_item.Id);
        _telemetry?.RegisterSession(_item.Id, _definition.Id, _definition.Name, selectedModel);
        lock (_gate)
        {
            update.Telemetry = BuildTelemetryLocked();
        }
        _bots?.SetChatSessionId(_item.Id, null, isAcp: true);
        ForgetSubagents();
        foreach (var dropped in droppedPrompts)
        {
            if (dropped.OperationId is { Length: > 0 } operationId)
            {
                TurnFinished?.Invoke(_item.Id, operationId, null, true, null);
            }
        }

        await DisposeDetachedSessionAsync(detached).ConfigureAwait(false);
        Broadcast(update);
        ActivityChanged?.Invoke();
        EnsureConnectStarted();
    }

    /// <summary>A regenerated prompt already left the timeline, so a failed start has to show it again with the reason.</summary>
    private List<AcpEntryMessage> RestoreRetriedPromptLocked(QueuedPromptItem prompt, string error)
    {
        var attachments = BuildPromptAttachments(prompt.Attachments);
        var userEntry = new AcpEntryMessage
        {
            Id = NextEntryIdLocked(),
            Kind = AcpEntryKinds.User,
            AfterId = _entries.Count > 0 ? _entries[^1].Id : null,
            Text = TruncateText(prompt.Text, AcpLimits.TextChars),
            Attachments = attachments.Count > 0 ? [.. attachments.Select(static a => a.DisplayName)] : null,
        };
        AppendEntryLocked(userEntry);
        _sentPrompts.AddOrUpdate(userEntry, prompt);

        var errorEntry = new AcpEntryMessage
        {
            Id = NextEntryIdLocked(),
            Kind = AcpEntryKinds.Assistant,
            AfterId = userEntry.Id,
            AgentId = _definition.Id,
            AgentName = _definition.Name,
            ErrorText = error,
            StopKind = AcpStopKinds.Error,
        };
        AppendEntryLocked(errorEntry);
        return [CloneEntry(userEntry), CloneEntry(errorEntry)];
    }

    /// <summary>Takes the session away from the conversation; whatever it still reports is ignored.</summary>
    private DetachedSession DetachSessionLocked()
    {
        Interlocked.Increment(ref _connectEpoch);
        var detached = new DetachedSession(_session, _sessionEventHandler, _connectCts);
        _session = null;
        _sessionEventHandler = null;
        _connectCts = null;
        _connectTask = null;
        return detached;
    }

    private async Task DisposeDetachedSessionAsync(DetachedSession detached)
    {
        try { detached.ConnectCts?.Cancel(); } catch { }
        try { detached.ConnectCts?.Dispose(); } catch { }

        if (detached.Session is { } session)
        {
            if (detached.Handler is not null) session.EventReceived -= detached.Handler;
            try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        DisposeSessionMcpLeases();
    }

    private sealed record DetachedSession(IAcpSession? Session, Action<AcpRuntimeEvent>? Handler, CancellationTokenSource? ConnectCts);
}
