using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Agents.Subagents;
using Octopus.App.AgentGui;
using Octopus.App.Localization;

namespace Octopus.App.Explorer;

/// <summary>One selectable row in the compact single-line subagent switcher dropdown.</summary>
public sealed record AwSubagentSiblingRow(
    string Id,
    string AgentType,
    string Title,
    string Status,
    string MetaText,
    bool IsSelected)
{
    public bool IsRunning => Status == "running";

    public bool IsDone => Status == "done";

    public bool IsFailed => Status == "failed";

    public bool IsInterrupted => Status == "interrupted";
}

/// <summary>
/// Singleton right-panel subagent inspector state (1:1 Avalonia <c>SubagentPanelViewModel</c>):
/// renders either incremental JSONL transcript messages from <see cref="SubagentTimelineTranscript"/>
/// (Claude Code / Antigravity hook subagents) or live ACP GUI subagent trace lines.
/// </summary>
public sealed partial class AwSubagentPanelState : ObservableObject
{
    private readonly Dictionary<string, AwToolCallStep> _toolsByRawId = new(StringComparer.Ordinal);
    private readonly Queue<AwToolCallStep> _pendingTools = new();
    private long _transcriptOffset;
    private string? _activeTranscriptPath;
    private bool _hasTranscriptEvents;
    private int _syntheticMessageCounter;
    private int _syntheticToolCounter;
    private AwTimelineMessageItem? _activeAssistantTurn;

    public ObservableCollection<AwTimelineMessageItem> Messages { get; } = [];

    public ObservableCollection<AwSubagentSiblingRow> Siblings { get; } = [];

    [ObservableProperty]
    public partial bool HasTarget { get; private set; }

    [ObservableProperty]
    public partial string? ParentItemId { get; private set; }

    [ObservableProperty]
    public partial string? SubagentId { get; private set; }

    [ObservableProperty]
    public partial string WorkingDirectory { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string DisplayTitle { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string AgentType { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string? Model { get; private set; }

    [ObservableProperty]
    public partial string? WorktreeIsolation { get; private set; }

    [ObservableProperty]
    public partial string Status { get; private set; } = "running";

    [ObservableProperty]
    public partial string ElapsedText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ToolsText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSwitcherOpen { get; set; }

    [ObservableProperty]
    public partial string? CopyableConclusion { get; private set; }

    [ObservableProperty]
    public partial string? TranscriptPath { get; private set; }

    public bool IsRunning => Status == "running";

    public bool IsDone => Status == "done";

    public bool IsFailed => Status == "failed";

    public bool IsInterrupted => Status == "interrupted";

    public bool HasMultipleSiblings => Siblings.Count > 1;

    public bool HasModel => !string.IsNullOrWhiteSpace(Model);

    public bool HasToolsText => !string.IsNullOrWhiteSpace(ToolsText);

    public bool HasWorktree => !string.IsNullOrWhiteSpace(WorktreeIsolation);

    public bool HasCopyableConclusion => !string.IsNullOrWhiteSpace(CopyableConclusion);

    public string TabTooltip => HasTarget && !string.IsNullOrWhiteSpace(DisplayTitle)
        ? $"{AppLangResources.Get(AppLangResourceKind.ExplorerTabSubagent)} · {DisplayTitle}"
        : AppLangResources.Get(AppLangResourceKind.ExplorerTabSubagent);

    public Action<string, string>? OnSelectSibling { get; set; }

    public Action<string>? OnCopyConclusion { get; set; }

    public Action? OnClosed { get; set; }

    /// <summary>Opens or refreshes the active subagent target and its sibling list.</summary>
    public void SetTarget(
        string parentItemId,
        string subagentId,
        string workingDirectory,
        string displayTitle,
        string agentType,
        string status,
        string elapsedText,
        string? toolsText,
        IReadOnlyList<AwSubagentSiblingRow> siblings,
        string? transcriptPath = null,
        string? model = null,
        string? worktreeIsolation = null,
        IReadOnlyList<string>? fallbackTraceLines = null,
        string? fallbackSummary = null)
    {
        var changedTarget = !string.Equals(ParentItemId, parentItemId, StringComparison.Ordinal)
            || !string.Equals(SubagentId, subagentId, StringComparison.Ordinal);

        if (changedTarget)
        {
            ResetTimeline();
            IsSwitcherOpen = false;
        }

        ParentItemId = parentItemId;
        SubagentId = subagentId;
        WorkingDirectory = workingDirectory;
        DisplayTitle = string.IsNullOrWhiteSpace(displayTitle) ? agentType : displayTitle;
        AgentType = agentType;
        Status = status;
        ElapsedText = elapsedText;
        ToolsText = toolsText ?? string.Empty;
        Model = model;
        WorktreeIsolation = worktreeIsolation;
        TranscriptPath = transcriptPath;
        HasTarget = true;

        Siblings.Clear();
        foreach (var sibling in siblings)
        {
            Siblings.Add(sibling);
        }

        if (!string.IsNullOrWhiteSpace(transcriptPath))
        {
            PollTranscript();
        }

        if (!_hasTranscriptEvents && (fallbackTraceLines is { Count: > 0 } || !string.IsNullOrWhiteSpace(fallbackSummary)))
        {
            SyncFallbackMessages(fallbackTraceLines, fallbackSummary);
        }

        NotifyDerived();
    }

    /// <summary>Incrementally reads newly appended JSONL lines from <see cref="TranscriptPath"/>.</summary>
    public bool PollTranscript()
    {
        if (!HasTarget || string.IsNullOrWhiteSpace(TranscriptPath))
        {
            return false;
        }

        if (!string.Equals(_activeTranscriptPath, TranscriptPath, StringComparison.Ordinal))
        {
            _activeTranscriptPath = TranscriptPath;
            _transcriptOffset = 0;
            if (_hasTranscriptEvents)
            {
                ResetTimeline();
            }
        }

        var delta = SubagentTimelineTranscript.ReadDelta(TranscriptPath, _transcriptOffset);
        return ApplyDelta(delta);
    }

    /// <summary>Applies a parsed transcript delta to <see cref="Messages"/>.</summary>
    internal bool ApplyDelta(SubagentTimelineDelta delta)
    {
        if (delta.Reset)
        {
            ResetTimeline();
        }

        _transcriptOffset = delta.ToOffset;
        if (delta.Events.Count == 0)
        {
            return delta.Reset;
        }

        if (!_hasTranscriptEvents && Messages.Count > 0)
        {
            // Replace fallback snapshot items once real transcript events arrive.
            Messages.Clear();
            _activeAssistantTurn = null;
        }

        _hasTranscriptEvents = true;

        foreach (var ev in delta.Events)
        {
            switch (ev.Kind)
            {
                case SubagentTranscriptEventKind.UserPrompt:
                {
                    if (string.IsNullOrWhiteSpace(ev.Text))
                    {
                        break;
                    }

                    _activeAssistantTurn = null;
                    Messages.Add(new AwTimelineMessageItem
                    {
                        Id = $"sa-u-{++_syntheticMessageCounter}",
                        Kind = AwTimelineItemKind.User,
                        Text = ev.Text,
                    });
                    break;
                }

                case SubagentTranscriptEventKind.Thought:
                {
                    if (string.IsNullOrWhiteSpace(ev.Text))
                    {
                        break;
                    }

                    var turn = EnsureAssistantTurn();
                    turn.ThinkingText = string.IsNullOrEmpty(turn.ThinkingText)
                        ? ev.Text
                        : $"{turn.ThinkingText}\n\n{ev.Text}";
                    break;
                }

                case SubagentTranscriptEventKind.ToolCall:
                {
                    var turn = EnsureAssistantTurn();
                    var rawId = string.IsNullOrWhiteSpace(ev.ToolCallId) ? $"sa-tool-{++_syntheticToolCounter}" : ev.ToolCallId;
                    var step = new AwToolCallStep
                    {
                        Id = rawId,
                        Kind = string.IsNullOrWhiteSpace(ev.ToolKind) ? "other" : ev.ToolKind,
                        Title = string.IsNullOrWhiteSpace(ev.ToolName) ? "Tool" : ev.ToolName,
                        Target = ev.ToolTarget ?? ev.InputSummary ?? string.Empty,
                        CommandPreview = ev.Command ?? string.Empty,
                        PrimaryPath = ev.FilePath ?? string.Empty,
                        DiffFilePath = ev.FilePath,
                        DiffOriginal = ev.DiffOld,
                        DiffModified = ev.DiffNew,
                        Status = "running",
                    };
                    turn.ToolCalls.Add(step);
                    _toolsByRawId[rawId] = step;
                    _pendingTools.Enqueue(step);
                    break;
                }

                case SubagentTranscriptEventKind.ToolResult:
                {
                    AwToolCallStep? target = null;
                    if (!string.IsNullOrWhiteSpace(ev.ToolCallId))
                    {
                        _toolsByRawId.TryGetValue(ev.ToolCallId, out target);
                    }

                    target ??= _pendingTools.Count > 0 ? _pendingTools.Dequeue() : null;
                    if (target is not null)
                    {
                        target.Status = ev.IsError ? "failed" : "completed";
                        if (!string.IsNullOrWhiteSpace(ev.Output))
                        {
                            target.TerminalOutput = ev.Output;
                        }
                    }

                    break;
                }

                case SubagentTranscriptEventKind.AssistantText:
                {
                    if (string.IsNullOrWhiteSpace(ev.Text))
                    {
                        break;
                    }

                    var turn = EnsureAssistantTurn();
                    turn.MarkdownText = string.IsNullOrEmpty(turn.MarkdownText)
                        ? ev.Text
                        : $"{turn.MarkdownText}\n\n{ev.Text}";
                    CopyableConclusion = ev.Text;
                    break;
                }
            }
        }

        OnPropertyChanged(nameof(HasCopyableConclusion));
        return true;
    }

    public void SelectSibling(string subagentId)
    {
        IsSwitcherOpen = false;
        if (!string.IsNullOrWhiteSpace(ParentItemId) && !string.IsNullOrWhiteSpace(subagentId))
        {
            OnSelectSibling?.Invoke(ParentItemId, subagentId);
        }
    }

    public void CopyConclusion()
    {
        if (!string.IsNullOrWhiteSpace(CopyableConclusion))
        {
            OnCopyConclusion?.Invoke(CopyableConclusion);
        }
    }

    public void Close()
    {
        Clear();
        OnClosed?.Invoke();
    }

    public void Clear()
    {
        HasTarget = false;
        ParentItemId = null;
        SubagentId = null;
        WorkingDirectory = string.Empty;
        DisplayTitle = string.Empty;
        AgentType = string.Empty;
        Model = null;
        WorktreeIsolation = null;
        Status = "running";
        ElapsedText = string.Empty;
        ToolsText = string.Empty;
        IsSwitcherOpen = false;
        CopyableConclusion = null;
        TranscriptPath = null;
        _activeTranscriptPath = null;
        Siblings.Clear();
        ResetTimeline();
        NotifyDerived();
    }

    private void SyncFallbackMessages(IReadOnlyList<string>? traceLines, string? summary)
    {
        var combined = traceLines is { Count: > 0 }
            ? string.Join('\n', traceLines.Select(static l => $"- {l}"))
            : summary ?? string.Empty;
        if (string.IsNullOrWhiteSpace(combined))
        {
            return;
        }

        if (Messages.Count == 1 && Messages[0].Id == "sa-fallback")
        {
            Messages[0].MarkdownText = combined;
        }
        else
        {
            Messages.Clear();
            Messages.Add(new AwTimelineMessageItem
            {
                Id = "sa-fallback",
                Kind = AwTimelineItemKind.Assistant,
                AuthorName = AgentType,
                MarkdownText = combined,
            });
        }

        CopyableConclusion = !string.IsNullOrWhiteSpace(summary) ? summary : traceLines?[^1];
    }

    private AwTimelineMessageItem EnsureAssistantTurn()
    {
        if (_activeAssistantTurn is not null)
        {
            return _activeAssistantTurn;
        }

        _activeAssistantTurn = new AwTimelineMessageItem
        {
            Id = $"sa-a-{++_syntheticMessageCounter}",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = AgentType,
        };
        Messages.Add(_activeAssistantTurn);
        return _activeAssistantTurn;
    }

    private void ResetTimeline()
    {
        Messages.Clear();
        _toolsByRawId.Clear();
        _pendingTools.Clear();
        _activeAssistantTurn = null;
        _transcriptOffset = 0;
        _hasTranscriptEvents = false;
        CopyableConclusion = null;
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsInterrupted));
        OnPropertyChanged(nameof(HasMultipleSiblings));
        OnPropertyChanged(nameof(HasModel));
        OnPropertyChanged(nameof(HasToolsText));
        OnPropertyChanged(nameof(HasWorktree));
        OnPropertyChanged(nameof(HasCopyableConclusion));
        OnPropertyChanged(nameof(TabTooltip));
    }
}
