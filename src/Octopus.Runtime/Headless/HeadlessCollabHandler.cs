using System.Globalization;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Usage;
using Octopus.Storage;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Pure-.NET, zero-UI <see cref="ICollabToolHandler"/> backing <see cref="CollabMcpServer"/> on headless hosts
/// (<c>Octopus.Host</c> and CLI daemon) as well as desktop runtime collaboration. Supports multi-agent peer discovery,
/// session inspection, messaging, task delegation, cancellation, thread replies, and event polling/waiting.
/// </summary>
public sealed class HeadlessCollabHandler : ICollabToolHandler
{
    private const double MaxAwaitTimeoutSeconds = 300d;
    private const int MaxRetainedEvents = 1000;

    private readonly IProjectService _projects;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly Func<IRuntimeSessionHost?> _sessions;
    private readonly TimeProvider _timeProvider;
    private readonly IUsageBudgetGuard? _budgetGuard;
    private readonly object _gate = new();
    private readonly Dictionary<string, TrackedTask> _tasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackedThread> _threads = new(StringComparer.Ordinal);
    private readonly List<CollabEvent> _events = [];
    private readonly List<EventWaiter> _waiters = [];
    private long _nextSeq;

    private sealed record TrackedTask(string TaskId, string ThreadId, string TargetItemId, string CallerItemId);

    private sealed class TrackedThread
    {
        public required string InitiatorItemId { get; init; }
        public string? TaskId { get; set; }
        public HashSet<string> Participants { get; } = new(StringComparer.Ordinal);
        public string Status { get; set; } = CollabResults.Continue;
    }

    private sealed record CollabEvent(
        long Seq,
        string Kind,
        string ThreadId,
        string? TaskId,
        string FromItemId,
        string? TargetItemId,
        string? Outcome,
        string? Summary,
        DateTimeOffset Timestamp,
        HashSet<string> VisibleToItemIds);

    private sealed class EventWaiter
    {
        public required string CallerItemId { get; init; }
        public required long AfterSeq { get; init; }
        public string? ThreadId { get; init; }
        public string? TaskId { get; init; }
        public HashSet<string>? FilterIds { get; init; }
        public TaskCompletionSource<bool> Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public HeadlessCollabHandler(
        IProjectService projects,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        Func<IRuntimeSessionHost?> sessions,
        TimeProvider? timeProvider = null,
        IUsageBudgetGuard? budgetGuard = null)
    {
        _projects = projects;
        _budgetGuard = budgetGuard;
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _sessions = sessions;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Number of <c>await_events</c> calls currently blocked waiting for an update.</summary>
    internal int PendingAwaitCount
    {
        get
        {
            lock (_gate)
            {
                return _waiters.Count;
            }
        }
    }

    public JsonArray? ListTools() => BuildToolSchemas();

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return Error("Multi-agent collaboration is disabled in settings.");
        }

        return toolName switch
        {
            "list_peers" => HandleListPeers(callerItemId),
            "read_session" => HandleReadSession(arguments),
            "send_message" => await HandleSendMessageAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "delegate_task" => await HandleDelegateTaskAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "cancel_task" => await HandleCancelTaskAsync(callerItemId, arguments).ConfigureAwait(false),
            "reply_thread" => HandleReplyThread(callerItemId, arguments),
            "await_events" => await HandleAwaitEventsAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "orchestrator_capabilities" => HandleCapabilities(),
            _ => Error($"Unknown collaboration tool '{toolName}'."),
        };
    }

    private JsonObject HandleListPeers(string callerItemId)
    {
        var project = _projects.FindProjectOf(callerItemId);
        var sessions = new JsonArray();
        if (project is not null)
        {
            foreach (var item in project.Items)
            {
                if (item.Kind != ProjectItemKind.Agent || item.Id == callerItemId || item.TabClosed) continue;
                var target = _sessions()?.FindConversationTarget(item.Id);
                sessions.Add((JsonNode)new JsonObject
                {
                    ["item_id"] = item.Id,
                    ["agent_id"] = item.AgentId,
                    ["title"] = item.DisplayTitle,
                    ["busy"] = target?.IsBusy ?? false,
                    ["connected"] = target?.IsConnected ?? false,
                });
            }
        }

        var agents = new JsonArray();
        foreach (var def in _catalog.Definitions)
        {
            if (!_settings.Current.Agents.ProfileOf(def.Id).Enabled) continue;
            if (_scanner.Find(def.Id) is null) continue;
            agents.Add((JsonNode)new JsonObject
            {
                ["id"] = def.Id,
                ["name"] = def.Name,
                ["supports_acp"] = def.SupportsAcp,
            });
        }

        return Ok(new JsonObject
        {
            ["sessions"] = sessions,
            ["available_agents"] = agents,
        });
    }

    private JsonObject HandleReadSession(JsonObject? args)
    {
        var itemId = Str(args, "item_id") ?? Str(args, "target_item_id");
        if (string.IsNullOrWhiteSpace(itemId)) return Error("item_id is required.");
        var maxTurns = args?["max_turns"]?.GetValue<int>() ?? 5;
        var target = _sessions()?.FindConversationTarget(itemId);
        if (target is null) return Error($"No live session found for '{itemId}'.");
        return Ok(new JsonObject
        {
            ["item_id"] = itemId,
            ["busy"] = target.IsBusy,
            ["connected"] = target.IsConnected,
            ["summary"] = target.ReadRecentSummary(maxTurns),
        });
    }

    private async Task<JsonObject> HandleSendMessageAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var targetId = Str(args, "item_id") ?? Str(args, "target_item_id") ?? Str(args, "target_session_id");
        var message = Str(args, "message") ?? Str(args, "prompt");
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(message))
        {
            return Error("item_id and message are required.");
        }

        var project = _projects.FindProjectOf(targetId);
        var item = _projects.FindItem(targetId);
        if (project is null || item is null) return Error($"Target session '{targetId}' was not found.");

        var bridge = _sessions()?.GetOrCreateCollabBridge(project, item);
        if (bridge is null) return Error($"Target session '{targetId}' cannot receive collaboration messages.");

        var threadId = Str(args, "thread_id") ?? $"thr_{Guid.NewGuid():N}"[..16];
        var envelope = $"[Message from peer session {callerItemId} | thread={threadId}]\n{message}";
        var delivered = await bridge.DeliverCollabPromptAsync(envelope, threadId: threadId, cancellationToken: ct).ConfigureAwait(false);
        if (!delivered)
        {
            return Error("Target session rejected the message.");
        }

        var seq = RecordEvent(
            kind: "send_message",
            threadId: threadId,
            taskId: null,
            fromItemId: callerItemId,
            targetItemId: targetId,
            outcome: null,
            summary: message,
            includeSenderAsRecipient: false);

        return Ok(new JsonObject
        {
            ["delivered"] = true,
            ["thread_id"] = threadId,
            ["item_id"] = targetId,
            ["seq"] = seq,
        });
    }

    private async Task<JsonObject> HandleDelegateTaskAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var prompt = Str(args, "prompt") ?? Str(args, "task") ?? Str(args, "goal");
        if (string.IsNullOrWhiteSpace(prompt)) return Error("prompt is required.");

        var project = _projects.FindProjectOf(callerItemId) ?? _projects.Current;
        if (project is null) return Error("No active project for delegation.");

        var agentId = Str(args, "agent_id") ?? _settings.Current.Agents.DefaultAgentId ?? "claude";
        var def = _catalog.Find(agentId);
        if (def is null || !def.SupportsAcp) return Error($"Agent '{agentId}' is not available for ACP delegation.");

        // Checked before the session is added, so a blocked delegation leaves no empty session behind.
        if (_budgetGuard?.CheckLaunch(def.Id, project.Path, isBackground: true) is { Allowed: false } blocked)
        {
            return Error($"Usage budget limit reached: {blocked.BlockedReason}");
        }

        var title = Str(args, "title") ?? $"[Collab] {def.Name}";
        var taskId = $"task_{Guid.NewGuid():N}"[..16];
        var threadId = Str(args, "thread_id") ?? $"thr_{Guid.NewGuid():N}"[..16];

        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = def.Id,
            Title = title,
            Surface = AgentSurface.Gui,
            ParentItemId = callerItemId,
            Launch = new AgentLaunchOptions
            {
                Model = Str(args, "model"),
                Effort = Str(args, "effort"),
            },
        };
        _projects.AddItem(project, item);

        var bridge = _sessions()?.GetOrCreateCollabBridge(project, item);
        if (bridge is null) return Error($"Could not start agent session for '{def.Id}'.");

        var envelope = $"[Delegated task {taskId} from session {callerItemId} | thread={threadId}]\n{prompt}";
        var accepted = await bridge.DeliverCollabPromptAsync(envelope, threadId: threadId, taskId: taskId, cancellationToken: ct).ConfigureAwait(false);
        if (!accepted) return Error("Delegated agent session did not accept the task.");

        long seq;
        lock (_gate)
        {
            _tasks[taskId] = new TrackedTask(taskId, threadId, item.Id, callerItemId);
            seq = RecordEventLocked(
                kind: "delegate_task",
                threadId: threadId,
                taskId: taskId,
                fromItemId: callerItemId,
                targetItemId: item.Id,
                outcome: null,
                summary: prompt,
                includeSenderAsRecipient: false);
        }

        return Ok(new JsonObject
        {
            ["task_id"] = taskId,
            ["thread_id"] = threadId,
            ["item_id"] = item.Id,
            ["agent_id"] = def.Id,
            ["status"] = "queued",
            ["seq"] = seq,
        });
    }

    private async Task<JsonObject> HandleCancelTaskAsync(string callerItemId, JsonObject? args)
    {
        var taskId = Str(args, "task_id");
        if (string.IsNullOrWhiteSpace(taskId)) return Error("task_id is required.");

        TrackedTask? tracked = null;
        lock (_gate)
        {
            if (_tasks.Remove(taskId, out var removed))
            {
                tracked = removed;
            }
        }

        if (tracked is null)
        {
            return Error($"Unknown task_id '{taskId}'.");
        }

        var target = _sessions()?.FindCollabBridge(tracked.TargetItemId);
        if (target is not null)
        {
            var turnRef = new CollabTurnRef(tracked.ThreadId, tracked.TaskId);
            target.CancelQueuedCollabPrompts(turnRef);
            await target.CancelActiveTurnAsync(turnRef).ConfigureAwait(false);
        }

        var seq = RecordEvent(
            kind: "cancel_task",
            threadId: tracked.ThreadId,
            taskId: tracked.TaskId,
            fromItemId: callerItemId,
            targetItemId: tracked.TargetItemId,
            outcome: "cancelled",
            summary: $"Task '{tracked.TaskId}' was cancelled.",
            includeSenderAsRecipient: true,
            additionalVisibleItemId: tracked.CallerItemId);

        return Ok(new JsonObject
        {
            ["task_id"] = taskId,
            ["thread_id"] = tracked.ThreadId,
            ["cancelled"] = true,
            ["seq"] = seq,
        });
    }

    private JsonObject HandleReplyThread(string callerItemId, JsonObject? args)
    {
        var threadId = Str(args, "thread_id");
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return Error("thread_id is required.");
        }

        var outcome = CollabResults.NormalizeOutcome(Str(args, "outcome") ?? Str(args, "status")) ?? CollabResults.Agreed;
        var summary = Str(args, "summary") ?? Str(args, "message") ?? "";
        var explicitTaskId = Str(args, "task_id");

        long seq;
        string? resolvedTaskId;
        string threadStatus;
        lock (_gate)
        {
            string? targetItemId = null;
            if (_threads.TryGetValue(threadId, out var existing))
            {
                if (!string.Equals(existing.InitiatorItemId, callerItemId, StringComparison.Ordinal))
                {
                    targetItemId = existing.InitiatorItemId;
                }
                else
                {
                    foreach (var participant in existing.Participants)
                    {
                        if (!string.Equals(participant, callerItemId, StringComparison.Ordinal))
                        {
                            targetItemId = participant;
                            break;
                        }
                    }
                }

                resolvedTaskId = explicitTaskId ?? existing.TaskId;
            }
            else
            {
                resolvedTaskId = explicitTaskId;
            }

            seq = RecordEventLocked(
                kind: "reply_thread",
                threadId: threadId,
                taskId: resolvedTaskId,
                fromItemId: callerItemId,
                targetItemId: targetItemId,
                outcome: outcome,
                summary: summary,
                includeSenderAsRecipient: false);
            threadStatus = _threads[threadId].Status;
        }

        var payload = new JsonObject
        {
            ["recorded"] = true,
            ["caller_item_id"] = callerItemId,
            ["thread_id"] = threadId,
            ["outcome"] = outcome,
            ["status"] = threadStatus,
            ["summary"] = summary,
            ["seq"] = seq,
        };
        if (!string.IsNullOrWhiteSpace(resolvedTaskId))
        {
            payload["task_id"] = resolvedTaskId;
        }

        return Ok(payload);
    }

    private async Task<JsonObject> HandleAwaitEventsAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var timeoutSeconds = Math.Clamp(Num(args, "timeout_seconds") ?? 0d, 0d, MaxAwaitTimeoutSeconds);
        var afterSeq = Math.Max(0L, Long(args, "after_seq") ?? Long(args, "cursor") ?? 0L);
        var threadId = Str(args, "thread_id");
        var taskId = Str(args, "task_id");
        var filterIds = StrList(args, "ids");

        if (timeoutSeconds <= 0d)
        {
            List<CollabEvent> immediate;
            lock (_gate)
            {
                immediate = CollectMatchingEventsLocked(callerItemId, afterSeq, threadId, taskId, filterIds);
            }

            return Ok(BuildAwaitResponse(immediate, afterSeq, timedOut: false));
        }

        var deadline = _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(timeoutSeconds);
        while (true)
        {
            EventWaiter? waiter = null;
            List<CollabEvent> matched;
            var remaining = TimeSpan.Zero;
            lock (_gate)
            {
                matched = CollectMatchingEventsLocked(callerItemId, afterSeq, threadId, taskId, filterIds);
                if (matched.Count == 0)
                {
                    remaining = deadline - _timeProvider.GetUtcNow();
                    if (remaining > TimeSpan.Zero)
                    {
                        waiter = new EventWaiter
                        {
                            CallerItemId = callerItemId,
                            AfterSeq = afterSeq,
                            ThreadId = threadId,
                            TaskId = taskId,
                            FilterIds = filterIds,
                        };
                        _waiters.Add(waiter);
                    }
                }
            }

            if (matched.Count > 0)
            {
                return Ok(BuildAwaitResponse(matched, afterSeq, timedOut: false));
            }

            if (waiter is null)
            {
                return Ok(BuildAwaitResponse(matched, afterSeq, timedOut: true));
            }

            try
            {
                await waiter.Signal.Task.WaitAsync(remaining, _timeProvider, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Fall through so the next loop iteration takes a final snapshot past the deadline.
            }
            finally
            {
                lock (_gate)
                {
                    _waiters.Remove(waiter);
                }
            }
        }
    }

    private long RecordEvent(
        string kind,
        string threadId,
        string? taskId,
        string fromItemId,
        string? targetItemId,
        string? outcome,
        string? summary,
        bool includeSenderAsRecipient,
        string? additionalVisibleItemId = null)
    {
        lock (_gate)
        {
            return RecordEventLocked(
                kind,
                threadId,
                taskId,
                fromItemId,
                targetItemId,
                outcome,
                summary,
                includeSenderAsRecipient,
                additionalVisibleItemId);
        }
    }

    private long RecordEventLocked(
        string kind,
        string threadId,
        string? taskId,
        string fromItemId,
        string? targetItemId,
        string? outcome,
        string? summary,
        bool includeSenderAsRecipient,
        string? additionalVisibleItemId = null)
    {
        var now = _timeProvider.GetUtcNow();
        var seq = ++_nextSeq;

        if (!_threads.TryGetValue(threadId, out var thread))
        {
            thread = new TrackedThread
            {
                InitiatorItemId = fromItemId,
                TaskId = taskId,
            };
            _threads[threadId] = thread;
        }

        if (!string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(thread.TaskId))
        {
            thread.TaskId = taskId;
        }

        thread.Participants.Add(fromItemId);
        if (!string.IsNullOrWhiteSpace(targetItemId))
        {
            thread.Participants.Add(targetItemId);
        }

        if (!string.IsNullOrWhiteSpace(additionalVisibleItemId))
        {
            thread.Participants.Add(additionalVisibleItemId);
        }

        if (string.Equals(kind, "reply_thread", StringComparison.Ordinal))
        {
            thread.Status = CollabResults.StatusFromOutcome(outcome);
        }
        else if (string.Equals(kind, "cancel_task", StringComparison.Ordinal))
        {
            thread.Status = "cancelled";
        }

        var visibleTo = new HashSet<string>(thread.Participants, StringComparer.Ordinal);
        if (!includeSenderAsRecipient)
        {
            visibleTo.Remove(fromItemId);
        }

        var evt = new CollabEvent(
            Seq: seq,
            Kind: kind,
            ThreadId: threadId,
            TaskId: taskId ?? thread.TaskId,
            FromItemId: fromItemId,
            TargetItemId: targetItemId,
            Outcome: outcome,
            Summary: summary,
            Timestamp: now,
            VisibleToItemIds: visibleTo);

        _events.Add(evt);
        if (_events.Count > MaxRetainedEvents)
        {
            _events.RemoveRange(0, _events.Count - MaxRetainedEvents);
        }

        SignalWaitersLocked(evt);
        return seq;
    }

    private List<CollabEvent> CollectMatchingEventsLocked(
        string callerItemId,
        long afterSeq,
        string? threadId,
        string? taskId,
        HashSet<string>? filterIds)
    {
        var results = new List<CollabEvent>();
        for (var i = 0; i < _events.Count; i++)
        {
            var evt = _events[i];
            if (MatchesEvent(evt, callerItemId, afterSeq, threadId, taskId, filterIds))
            {
                results.Add(evt);
            }
        }

        return results;
    }

    private void SignalWaitersLocked(CollabEvent evt)
    {
        for (var i = 0; i < _waiters.Count; i++)
        {
            var waiter = _waiters[i];
            if (MatchesEvent(evt, waiter.CallerItemId, waiter.AfterSeq, waiter.ThreadId, waiter.TaskId, waiter.FilterIds))
            {
                waiter.Signal.TrySetResult(true);
            }
        }
    }

    private static bool MatchesEvent(
        CollabEvent evt,
        string callerItemId,
        long afterSeq,
        string? threadId,
        string? taskId,
        HashSet<string>? filterIds)
    {
        if (evt.Seq <= afterSeq) return false;
        if (!evt.VisibleToItemIds.Contains(callerItemId)) return false;
        if (!string.IsNullOrWhiteSpace(threadId) && !string.Equals(evt.ThreadId, threadId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(taskId) && !string.Equals(evt.TaskId, taskId, StringComparison.Ordinal))
        {
            return false;
        }

        if (filterIds is { Count: > 0 })
        {
            var matchesThread = filterIds.Contains(evt.ThreadId);
            var matchesTask = !string.IsNullOrWhiteSpace(evt.TaskId) && filterIds.Contains(evt.TaskId);
            if (!matchesThread && !matchesTask) return false;
        }

        return true;
    }

    private static JsonObject BuildAwaitResponse(List<CollabEvent> events, long afterSeq, bool timedOut)
    {
        var eventsArray = new JsonArray();
        var cursor = afterSeq;
        for (var i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            var item = new JsonObject
            {
                ["seq"] = evt.Seq,
                ["kind"] = evt.Kind,
                ["thread_id"] = evt.ThreadId,
                ["from_item_id"] = evt.FromItemId,
                ["caller_item_id"] = evt.FromItemId,
                ["timestamp"] = evt.Timestamp.ToString("O", CultureInfo.InvariantCulture),
            };
            if (!string.IsNullOrWhiteSpace(evt.TaskId))
            {
                item["task_id"] = evt.TaskId;
            }

            if (!string.IsNullOrWhiteSpace(evt.TargetItemId))
            {
                item["target_item_id"] = evt.TargetItemId;
            }

            if (!string.IsNullOrWhiteSpace(evt.Outcome))
            {
                item["outcome"] = evt.Outcome;
            }

            if (evt.Summary is not null)
            {
                item["summary"] = evt.Summary;
            }

            eventsArray.Add((JsonNode)item);
            if (evt.Seq > cursor)
            {
                cursor = evt.Seq;
            }
        }

        return new JsonObject
        {
            ["events"] = eventsArray,
            ["next_seq"] = cursor,
            ["cursor"] = cursor,
            ["timed_out"] = timedOut,
        };
    }

    private static JsonObject HandleCapabilities() => Ok(new JsonObject
    {
        ["mode"] = "headless",
        ["supports_delegation"] = true,
        ["supports_cancel"] = true,
        ["supports_await_events"] = true,
        ["supports_remote_hosts"] = true,
    });

    private static string? Str(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static double? Num(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
        if (v.TryGetValue<float>(out var f) && float.IsFinite(f)) return f;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            return parsed;
        }

        return null;
    }

    private static long? Long(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)d;
        if (v.TryGetValue<string>(out var s)
            && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static HashSet<string>? StrList(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonArray arr || arr.Count == 0) return null;
        HashSet<string>? set = null;
        foreach (var node in arr)
        {
            if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add(s.Trim());
            }
        }

        return set;
    }

    private static JsonObject Ok(JsonObject payload)
    {
        var content = new JsonArray();
        content.Add((JsonNode)new JsonObject
        {
            ["type"] = "text",
            ["text"] = payload.ToJsonString(),
        });
        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = false,
        };
    }

    private static JsonObject Error(string message)
    {
        var content = new JsonArray();
        content.Add((JsonNode)new JsonObject
        {
            ["type"] = "text",
            ["text"] = message,
        });
        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = true,
        };
    }

    private static JsonArray BuildToolSchemas()
    {
        static JsonObject Tool(string name, string desc, JsonObject props, params string[] required)
        {
            var req = new JsonArray();
            for (var i = 0; i < required.Length; i++) req.Add((JsonNode)required[i]);
            return new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = req,
                },
            };
        }

        static JsonObject StrProp(string desc) => new() { ["type"] = "string", ["description"] = desc };
        static JsonObject NumProp(string desc) => new() { ["type"] = "number", ["description"] = desc };
        static JsonObject IntProp(string desc) => new() { ["type"] = "integer", ["description"] = desc };
        static JsonObject StrArrayProp(string desc) => new()
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = desc,
        };

        var array = new JsonArray();
        array.Add((JsonNode)Tool(
            "list_peers",
            "List peer agent sessions in this project and installed agents available for delegation.",
            new JsonObject()));
        array.Add((JsonNode)Tool(
            "read_session",
            "Read a concise summary of recent turns from a peer session.",
            new JsonObject { ["item_id"] = StrProp("Peer session item id.") },
            "item_id"));
        array.Add((JsonNode)Tool(
            "send_message",
            "Send a collaboration message to an existing peer session.",
            new JsonObject
            {
                ["item_id"] = StrProp("Peer session item id."),
                ["message"] = StrProp("Message text."),
                ["thread_id"] = StrProp("Optional thread id."),
            },
            "item_id",
            "message"));
        array.Add((JsonNode)Tool(
            "delegate_task",
            "Spawn a new ACP agent session in the project and delegate a task to it.",
            new JsonObject
            {
                ["prompt"] = StrProp("Task instructions."),
                ["agent_id"] = StrProp("Target agent id."),
                ["title"] = StrProp("Optional session title."),
                ["model"] = StrProp("Optional model override."),
            },
            "prompt"));
        array.Add((JsonNode)Tool(
            "cancel_task",
            "Cancel a delegated collaboration task.",
            new JsonObject { ["task_id"] = StrProp("Task id returned by delegate_task.") },
            "task_id"));
        array.Add((JsonNode)Tool(
            "reply_thread",
            "Report a structured collaboration outcome for a thread.",
            new JsonObject
            {
                ["thread_id"] = StrProp("Thread id."),
                ["outcome"] = StrProp("agreed | continue | blocked | needs_input"),
                ["summary"] = StrProp("Concise result summary."),
                ["message"] = StrProp("Optional alias for summary."),
            },
            "thread_id"));
        array.Add((JsonNode)Tool(
            "await_events",
            "Poll (timeout_seconds=0) or wait for collaboration updates (thread replies, task updates, cancellations) visible to this session.",
            new JsonObject
            {
                ["timeout_seconds"] = NumProp("Seconds to wait for new matching events (0-300, default 0 for immediate poll)."),
                ["after_seq"] = IntProp("Optional sequence cursor; returns only events with seq greater than this value."),
                ["cursor"] = IntProp("Alias for after_seq."),
                ["thread_id"] = StrProp("Optional thread_id filter."),
                ["task_id"] = StrProp("Optional task_id filter."),
                ["ids"] = StrArrayProp("Optional list of thread_id and/or task_id values to filter."),
            }));
        array.Add((JsonNode)Tool(
            "orchestrator_capabilities",
            "Inspect the collaboration capabilities supported by this Octopus host.",
            new JsonObject()));
        return array;
    }
}
