using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.App.Activity;
using Octopus.Core.Agents;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>Normalized parameters for <c>agents.launch</c> and <c>agents.launchOnSurface</c>.</summary>
public sealed record AwPluginAgentLaunchRequest(
    string AgentId,
    AgentSurface? Surface,
    string? Model,
    string? Effort,
    string? Prompt,
    string? WorkingDirectory,
    string? ProjectId = null,
    string? BackendRef = null,
    string? AccountId = null,
    bool BackendPinned = false,
    bool ModelPinned = false);

/// <summary>One <c>@mention</c> suggestion returned by a plugin context provider (<c>contributes.contextProviders</c>).</summary>
public sealed record AwPluginContextSuggestion(
    string ProviderId,
    string Trigger,
    string ItemId,
    string Label,
    string? Detail,
    string? Badge,
    string PluginName);

/// <summary>
/// Bridges agent session lifecycle events, custom <c>@mention</c> context providers
/// (<c>contributes.contextProviders</c>), and tool approval guardrails (<c>contributes.approvalHooks</c>)
/// between the AwAUI workbench and enabled plugins.
/// </summary>
public sealed class AwPluginAgentHost
{
    private static readonly TimeSpan ContextQueryTimeout = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan ContextResolveTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ApprovalHookTimeout = TimeSpan.FromSeconds(3);
    private const int MaxTrackedRemoteSessions = 512;

    private sealed class RemoteSessionTracker
    {
        public string AgentId = string.Empty;
        public bool StartedNotified;
        public bool EndedNotified;
        public bool IsTurnActive;
        public DateTimeOffset? TurnStartedAt;
        public DateTimeOffset? LastCompletedAt;
        public string? LastState;
        public bool LastIsWaitingApproval;
        public string? LastModelId;
    }

    private readonly Func<PluginManager?> _managerAccessor;
    private readonly ISettingsStore _settings;
    private readonly AwPluginToolMiddlewareHost _toolMiddleware;
    private readonly IPluginProjectContext? _projects;
    private readonly TimeProvider _time;
    private readonly Lock _remoteGate = new();
    private readonly Dictionary<string, RemoteSessionTracker> _remoteSessions = new(StringComparer.Ordinal);

    public AwPluginAgentHost(
        Func<PluginManager?> managerAccessor,
        ISettingsStore settings,
        AwPluginToolMiddlewareHost toolMiddleware,
        IPluginProjectContext? projects = null,
        TimeProvider? time = null)
    {
        _managerAccessor = managerAccessor ?? throw new ArgumentNullException(nameof(managerAccessor));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _toolMiddleware = toolMiddleware ?? throw new ArgumentNullException(nameof(toolMiddleware));
        _projects = projects;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised when an agent session connects or starts.</summary>
    public event EventHandler<JsonObject>? SessionStarted;

    /// <summary>Raised when an agent session closes or disposes.</summary>
    public event EventHandler<JsonObject>? SessionEnded;

    /// <summary>Raised when an agent session changes state, phase, or pending approval status.</summary>
    public event EventHandler<JsonObject>? SessionStateChanged;

    /// <summary>Raised when a prompt turn starts in an agent session.</summary>
    public event EventHandler<JsonObject>? TurnStarted;

    /// <summary>Raised when a prompt turn completes, fails, or is cancelled.</summary>
    public event EventHandler<JsonObject>? TurnFinished;

    /// <summary>Raised when a tool call is observed or updated in an agent session.</summary>
    public event EventHandler<JsonObject>? ToolCalled;

    public bool HasContextProviders => GetContextProviders().Count > 0;

    public bool HasApprovalHooks
    {
        get
        {
            if (_toolMiddleware.HasMiddlewares)
            {
                return true;
            }

            foreach (var host in ActiveHosts())
            {
                if (host.Grants.Has("agents.approval") && host.Manifest.Contributes.ApprovalHooks.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    // ── Session lifecycle notifications ───────────────────────────────────────

    public void NotifySessionStarted(string itemId, string agentId, string agentName, string? title, string? workingDirectory) =>
        SessionStarted?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["agentName"] = agentName,
            ["title"] = title,
            ["workingDirectory"] = workingDirectory,
            ["timestamp"] = _time.GetUtcNow().ToString("O"),
        });

    public void NotifySessionEnded(string itemId, string agentId, string? reason = null) =>
        SessionEnded?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["reason"] = reason,
            ["timestamp"] = _time.GetUtcNow().ToString("O"),
        });

    public void NotifySessionStateChanged(
        string itemId,
        string agentId,
        string state,
        string? phase = null,
        string? statusDetail = null,
        string? activeTool = null,
        bool isWaitingApproval = false) =>
        SessionStateChanged?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["state"] = state,
            ["phase"] = phase,
            ["statusDetail"] = statusDetail,
            ["activeTool"] = activeTool,
            ["isWaitingApproval"] = isWaitingApproval,
            ["timestamp"] = _time.GetUtcNow().ToString("O"),
        });

    public void NotifyTurnStarted(string itemId, string agentId, string? modelId) =>
        TurnStarted?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["modelId"] = modelId,
            ["timestamp"] = _time.GetUtcNow().ToString("O"),
        });

    public void NotifyTurnFinished(
        string itemId,
        string agentId,
        string? stopReason,
        bool cancelled,
        double durationSeconds,
        long totalTokens,
        string? error = null) =>
        TurnFinished?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["stopReason"] = stopReason,
            ["cancelled"] = cancelled,
            ["durationSeconds"] = Math.Round(Math.Max(0, durationSeconds), 2),
            ["totalTokens"] = totalTokens,
            ["error"] = error,
            ["timestamp"] = _time.GetUtcNow().ToString("O"),
        });

    public void NotifyToolCalled(string itemId, string agentId, string toolName, string? toolKind, string? status) =>
        ToolCalled?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["toolName"] = toolName,
            ["toolKind"] = toolKind,
            ["status"] = status,
            ["timestamp"] = _time.GetUtcNow().ToString("O"),
        });

    public void ReportRemoteItemState(
        string itemId,
        string agentId,
        string? title,
        string? workingDirectory,
        ItemActivity activity,
        SessionOutcome? lastOutcome,
        DateTimeOffset? lastCompletedAt,
        string? modelId = null,
        bool isLiveUpdate = true,
        bool isNewMirror = false)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(agentId))
        {
            return;
        }

        List<Action>? notifications = null;
        var now = _time.GetUtcNow();
        var nextState = MapRemoteActivityToState(activity);
        var nextIsTurnActive = activity is ItemActivity.Working or ItemActivity.Waiting;
        var nextIsWaiting = activity == ItemActivity.Waiting;

        lock (_remoteGate)
        {
            var isFirstObservation = !_remoteSessions.TryGetValue(itemId, out var tracker);
            if (isFirstObservation)
            {
                PruneEndedRemoteSessionsLocked();
                tracker = new RemoteSessionTracker();
                _remoteSessions[itemId] = tracker;
            }

            if (tracker!.EndedNotified)
            {
                tracker.EndedNotified = false;
            }

            tracker.AgentId = agentId;
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                tracker.LastModelId = modelId;
            }

            var wasTurnActive = tracker.IsTurnActive;

            if (isFirstObservation && !isLiveUpdate && !nextIsTurnActive)
            {
                tracker.LastState = nextState;
                tracker.LastIsWaitingApproval = nextIsWaiting;
                tracker.LastCompletedAt = lastCompletedAt;
                if (isNewMirror && !tracker.StartedNotified)
                {
                    tracker.StartedNotified = true;
                    var agentName = string.IsNullOrWhiteSpace(title) ? agentId : title;
                    (notifications ??= []).Add(() => NotifySessionStarted(itemId, agentId, agentName, title, workingDirectory));
                }
            }
            else
            {
                if (!tracker.StartedNotified)
                {
                    tracker.StartedNotified = true;
                    var agentName = string.IsNullOrWhiteSpace(title) ? agentId : title;
                    (notifications ??= []).Add(() => NotifySessionStarted(itemId, agentId, agentName, title, workingDirectory));
                }

                if (!string.Equals(tracker.LastState, nextState, StringComparison.Ordinal) || tracker.LastIsWaitingApproval != nextIsWaiting)
                {
                    tracker.LastState = nextState;
                    tracker.LastIsWaitingApproval = nextIsWaiting;
                    (notifications ??= []).Add(() => NotifySessionStateChanged(
                        itemId,
                        agentId,
                        nextState,
                        phase: null,
                        statusDetail: null,
                        activeTool: null,
                        isWaitingApproval: nextIsWaiting));
                }

                if (!wasTurnActive && nextIsTurnActive)
                {
                    tracker.IsTurnActive = true;
                    tracker.TurnStartedAt = now;
                    var activeModel = tracker.LastModelId;
                    (notifications ??= []).Add(() => NotifyTurnStarted(itemId, agentId, activeModel));
                }
                else if (wasTurnActive && !nextIsTurnActive)
                {
                    tracker.IsTurnActive = false;
                    var duration = tracker.TurnStartedAt is { } started ? Math.Max(0, (now - started).TotalSeconds) : 0;
                    tracker.TurnStartedAt = null;
                    if (lastCompletedAt is { } completedAt)
                    {
                        tracker.LastCompletedAt = completedAt;
                    }

                    var (stopReason, cancelled) = ResolveRemoteStopReason(lastOutcome, activity);
                    (notifications ??= []).Add(() => NotifyTurnFinished(itemId, agentId, stopReason, cancelled, duration, totalTokens: 0, error: null));
                }
                else if (!wasTurnActive
                    && !nextIsTurnActive
                    && lastCompletedAt is { } completedAt
                    && (tracker.LastCompletedAt is null || completedAt > tracker.LastCompletedAt.Value))
                {
                    tracker.LastCompletedAt = completedAt;
                    var (stopReason, cancelled) = ResolveRemoteStopReason(lastOutcome, activity);
                    (notifications ??= []).Add(() => NotifyTurnFinished(itemId, agentId, stopReason, cancelled, durationSeconds: 0, totalTokens: 0, error: null));
                }
            }
        }

        if (notifications is null)
        {
            return;
        }

        for (var i = 0; i < notifications.Count; i++)
        {
            notifications[i]();
        }
    }

    public void ReportRemoteSessionEnded(string itemId, string agentId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        string effectiveAgentId;
        lock (_remoteGate)
        {
            if (!_remoteSessions.TryGetValue(itemId, out var tracker))
            {
                PruneEndedRemoteSessionsLocked();
                tracker = new RemoteSessionTracker { AgentId = agentId };
                _remoteSessions[itemId] = tracker;
            }

            if (tracker.EndedNotified)
            {
                return;
            }

            tracker.EndedNotified = true;
            tracker.IsTurnActive = false;
            tracker.TurnStartedAt = null;
            if (!string.IsNullOrWhiteSpace(agentId))
            {
                tracker.AgentId = agentId;
            }

            effectiveAgentId = string.IsNullOrWhiteSpace(tracker.AgentId) ? agentId : tracker.AgentId;
        }

        NotifySessionEnded(itemId, effectiveAgentId, reason);
    }

    // ── @mention context providers (contributes.contextProviders) ─────────────

    public IReadOnlyList<(PluginHost Host, ContextProviderContribution Provider)> GetContextProviders()
    {
        var list = new List<(PluginHost, ContextProviderContribution)>();
        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("agents.context"))
            {
                continue;
            }

            foreach (var provider in host.Manifest.Contributes.ContextProviders)
            {
                list.Add((host, provider));
            }
        }

        return list;
    }

    public async Task<IReadOnlyList<AwPluginContextSuggestion>> QueryContextAsync(
        string query,
        string? projectPath,
        string? agentId,
        CancellationToken cancellationToken = default)
    {
        var manager = _managerAccessor();
        if (manager is null)
        {
            return [];
        }

        var results = new List<AwPluginContextSuggestion>();
        var trimmed = (query ?? string.Empty).Trim();
        var lang = AwPluginLiveHelpers.LanguageOf(_settings);

        foreach (var (host, provider) in GetContextProviders())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            string subQuery;
            if (string.IsNullOrEmpty(trimmed))
            {
                subQuery = string.Empty;
            }
            else if (trimmed.StartsWith(provider.Trigger + ":", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(provider.Trigger + " ", StringComparison.OrdinalIgnoreCase))
            {
                subQuery = trimmed[(provider.Trigger.Length + 1)..].Trim();
            }
            else if (provider.Trigger.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                subQuery = string.Empty;
            }
            else
            {
                continue;
            }

            var active = await manager.EnsureActiveAsync(host.Id, waitForActivation: true, cancellationToken).ConfigureAwait(false);
            if (active is null)
            {
                continue;
            }

            await AwPluginPanelsHost.WaitForProviderAsync(active, "contextProvider", provider.Id, cancellationToken).ConfigureAwait(false);
            if (!active.Providers.Contains(("contextProvider", provider.Id)))
            {
                continue;
            }

            try
            {
                var ctx = new JsonObject
                {
                    ["projectPath"] = projectPath ?? _projects?.Current?.Path,
                    ["agentId"] = agentId,
                };
                var json = await active.InvokeAsync(
                    $"agent.context.query:{provider.Id}",
                    AwPluginLiveHelpers.CreateArgs(JsonValue.Create(subQuery), ctx),
                    ContextQueryTimeout,
                    cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonArray arr)
                {
                    continue;
                }

                var pluginName = AwPluginLiveHelpers.PluginNameOf(active, lang);
                foreach (var node in arr)
                {
                    if (node is not JsonObject item)
                    {
                        continue;
                    }

                    var itemId = AwPluginLiveHelpers.Str(item, "id");
                    var label = AwPluginLiveHelpers.Str(item, "label");
                    if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(label))
                    {
                        continue;
                    }

                    results.Add(new AwPluginContextSuggestion(
                        provider.Id,
                        provider.Trigger,
                        itemId,
                        label,
                        AwPluginLiveHelpers.Str(item, "detail"),
                        AwPluginLiveHelpers.Str(item, "badge") ?? $"@{provider.Trigger}",
                        pluginName));
                    if (results.Count >= 12)
                    {
                        return results;
                    }
                }
            }
            catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
            {
                active.Write(PluginLogLevel.Warn, $"contextProvider.query {provider.Id}: {ex.Message}");
            }
        }

        return results;
    }

    public async Task<string?> ResolveContextAsync(
        string providerId,
        string itemId,
        string? projectPath,
        string? agentId,
        CancellationToken cancellationToken = default)
    {
        var manager = _managerAccessor();
        if (manager is null || string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        var match = GetContextProviders().FirstOrDefault(p => string.Equals(p.Provider.Id, providerId, StringComparison.Ordinal));
        if (match.Host is null)
        {
            return null;
        }

        var active = await manager.EnsureActiveAsync(match.Host.Id, waitForActivation: true, cancellationToken).ConfigureAwait(false);
        if (active is null)
        {
            return null;
        }

        await AwPluginPanelsHost.WaitForProviderAsync(active, "contextProvider", providerId, cancellationToken).ConfigureAwait(false);
        if (!active.Providers.Contains(("contextProvider", providerId)))
        {
            return null;
        }

        try
        {
            var ctx = new JsonObject
            {
                ["projectPath"] = projectPath,
                ["agentId"] = agentId,
            };
            var json = await active.InvokeAsync(
                $"agent.context.resolve:{providerId}",
                AwPluginLiveHelpers.CreateArgs(JsonValue.Create(itemId), ctx),
                ContextResolveTimeout,
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var node = JsonNode.Parse(json);
            if (node is JsonValue v && v.TryGetValue<string>(out var rawText) && !string.IsNullOrWhiteSpace(rawText))
            {
                return $"\n\n<plugin_context provider=\"{providerId}\" item=\"{itemId}\">\n{rawText}\n</plugin_context>";
            }

            if (node is JsonObject obj && AwPluginLiveHelpers.Str(obj, "content") is { Length: > 0 } content)
            {
                var title = AwPluginLiveHelpers.Str(obj, "title") ?? itemId;
                return $"\n\n<plugin_context provider=\"{providerId}\" title=\"{title}\">\n{content}\n</plugin_context>";
            }
        }
        catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
        {
            active.Write(PluginLogLevel.Warn, $"contextProvider.resolve {providerId}: {ex.Message}");
        }

        return null;
    }

    // ── Tool approval hooks (toolMiddleware + contributes.approvalHooks) ──────

    public async Task<AwPluginToolVerdict> EvaluateApprovalHooksAsync(
        string itemId,
        string agentId,
        string? projectPath,
        string? toolTitle,
        string? toolKind,
        string? rawInputJson,
        CancellationToken cancellationToken = default)
    {
        AwPluginToolVerdict? askVerdict = null;
        if (_toolMiddleware.HasMiddlewares)
        {
            var mwVerdict = await _toolMiddleware.EvaluateBeforeAsync(
                itemId,
                agentId,
                projectPath,
                toolTitle,
                toolKind,
                rawInputJson,
                cancellationToken).ConfigureAwait(false);
            if (mwVerdict.IsDeny)
            {
                return mwVerdict;
            }

            if (mwVerdict.IsAsk)
            {
                askVerdict = mwVerdict;
            }
        }

        var manager = _managerAccessor();
        if (manager is null)
        {
            return askVerdict ?? AwPluginToolVerdict.None;
        }

        var lang = AwPluginLiveHelpers.LanguageOf(_settings);
        var req = new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["projectPath"] = projectPath,
            ["title"] = toolTitle,
            ["kind"] = toolKind,
            ["input"] = rawInputJson,
        };

        foreach (var host in ActiveHosts())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (!host.Grants.Has("agents.approval") || host.Manifest.Contributes.ApprovalHooks.Count == 0)
            {
                continue;
            }

            var active = await manager.EnsureActiveAsync(host.Id, waitForActivation: true, cancellationToken).ConfigureAwait(false);
            if (active is null)
            {
                continue;
            }

            foreach (var hook in host.Manifest.Contributes.ApprovalHooks)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                await AwPluginPanelsHost.WaitForProviderAsync(active, "approvalHook", hook.Id, cancellationToken).ConfigureAwait(false);
                if (!active.Providers.Contains(("approvalHook", hook.Id)))
                {
                    continue;
                }

                try
                {
                    var json = await active.InvokeAsync(
                        $"agent.approval:{hook.Id}",
                        AwPluginLiveHelpers.CreateArgs(req.DeepClone()),
                        ApprovalHookTimeout,
                        cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject obj)
                    {
                        continue;
                    }

                    var decision = AwPluginLiveHelpers.Str(obj, "decision")?.Trim().ToLowerInvariant();
                    var reason = AwPluginLiveHelpers.Str(obj, "reason");
                    if (string.Equals(decision, "deny", StringComparison.Ordinal))
                    {
                        return new AwPluginToolVerdict("deny", reason, AwPluginLiveHelpers.PluginNameOf(active, lang));
                    }

                    if (string.Equals(decision, "ask", StringComparison.Ordinal) && askVerdict is null)
                    {
                        askVerdict = new AwPluginToolVerdict("ask", reason, AwPluginLiveHelpers.PluginNameOf(active, lang));
                    }
                }
                catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
                {
                    active.Write(PluginLogLevel.Warn, $"approvalHook {hook.Id}: {ex.Message}");
                }
            }
        }

        return askVerdict ?? AwPluginToolVerdict.None;
    }

    private IEnumerable<PluginHost> ActiveHosts()
    {
        var manager = _managerAccessor();
        if (manager is null)
        {
            return [];
        }

        return manager.Hosts.Where(static h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped));
    }

    private void PruneEndedRemoteSessionsLocked()
    {
        if (_remoteSessions.Count < MaxTrackedRemoteSessions)
        {
            return;
        }

        foreach (var staleId in _remoteSessions.Where(static kv => kv.Value.EndedNotified).Select(static kv => kv.Key).ToList())
        {
            _remoteSessions.Remove(staleId);
        }
    }

    private static string MapRemoteActivityToState(ItemActivity activity) => activity switch
    {
        ItemActivity.Working => "working",
        ItemActivity.Waiting => "waiting",
        ItemActivity.Error => "error",
        _ => "ready",
    };

    private static (string StopReason, bool Cancelled) ResolveRemoteStopReason(SessionOutcome? outcome, ItemActivity activity) => outcome switch
    {
        SessionOutcome.Cancelled => ("cancelled", true),
        SessionOutcome.Error => ("error", false),
        _ when activity == ItemActivity.Error => ("error", false),
        _ => ("end_turn", false),
    };
}
