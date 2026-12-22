using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

/// <summary>
/// Prompt table of contents (TOC) for long agent sessions: a mask-blocked overlay listing every
/// user prompt so the user can jump between them without scrolling. The overlay rebuilds its
/// index when it opens because the page behind it is frozen while it is visible.
/// </summary>
public sealed partial class AwAgentGuiTabState
{
    private const int PromptTocPreviewMaxChars = 80;

    private readonly List<PromptTocEntry> _allPromptEntries = [];

    /// <summary>1-based sequence of the highlighted entry; 0 when nothing has been navigated to yet.</summary>
    private int _promptTocCurrentSeq;

    /// <summary>True while the prompt TOC is open; a mask blocks the page behind it.</summary>
    [ObservableProperty]
    private bool _isPromptTocOpen;

    /// <summary>Case-insensitive substring filter applied to the prompt previews in the open TOC.</summary>
    [ObservableProperty]
    private string _promptTocFilter = string.Empty;

    /// <summary>The TOC entries that pass the current filter, in timeline order.</summary>
    public ObservableCollection<PromptTocEntry> FilteredPromptEntries { get; } = [];

    /// <summary>True while the TOC has no entries to show (empty session or a filter matching nothing).</summary>
    public bool PromptTocIsEmpty => FilteredPromptEntries.Count == 0;

    /// <summary>Raised when a prompt is picked in the TOC; carries the message id to scroll to.</summary>
    public event EventHandler<string>? PromptJumpRequested;

    partial void OnIsPromptTocOpenChanged(bool value)
    {
        // The page is masked while the TOC is open, so the timeline cannot change underneath an open TOC:
        // rebuilding on open is always fresh, and no collection subscription is needed.
        if (!value)
        {
            return;
        }

        RebuildPromptToc();
        // Keep the highlight when re-opening after navigating; otherwise start on the newest prompt.
        if (_promptTocCurrentSeq < 1 || _promptTocCurrentSeq > _allPromptEntries.Count)
        {
            _promptTocCurrentSeq = _allPromptEntries.Count;
        }

        UpdatePromptTocCurrent();
    }

    partial void OnPromptTocFilterChanged(string value) => ApplyPromptFilter();

    public void TogglePromptToc() => IsPromptTocOpen = !IsPromptTocOpen;

    public void ClosePromptToc() => IsPromptTocOpen = false;

    public void PreviousPrompt() => MovePromptSelection(-1);

    public void NextPrompt() => MovePromptSelection(1);

    /// <summary>Closes the TOC and drops its index; called when the session switches and the timeline is cleared.</summary>
    public void ResetPromptToc()
    {
        IsPromptTocOpen = false;
        PromptTocFilter = string.Empty;
        _allPromptEntries.Clear();
        FilteredPromptEntries.Clear();
        _promptTocCurrentSeq = 0;
        OnPropertyChanged(nameof(PromptTocIsEmpty));
    }

    private void JumpToPromptBySeq(int seq)
    {
        var message = FindPromptMessage(seq);
        if (message is null)
        {
            return;
        }

        _promptTocCurrentSeq = seq;
        UpdatePromptTocCurrent();
        PromptJumpRequested?.Invoke(this, message.Id);
    }

    private void RebuildPromptToc()
    {
        _allPromptEntries.Clear();
        var seq = 0;
        foreach (var item in Messages)
        {
            if (IsRegularPrompt(item))
            {
                seq++;
                var capturedSeq = seq;
                _allPromptEntries.Add(new PromptTocEntry(
                    seq,
                    AwAgentGuiTabState.BuildSingleLinePreview(item.Text, PromptTocPreviewMaxChars),
                    () => JumpToPromptBySeq(capturedSeq)));
            }
        }

        ApplyPromptFilter();
    }

    private void ApplyPromptFilter()
    {
        var filter = PromptTocFilter.Trim();
        FilteredPromptEntries.Clear();
        foreach (var entry in _allPromptEntries)
        {
            if (filter.Length == 0 || entry.Preview.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPromptEntries.Add(entry);
            }
        }

        OnPropertyChanged(nameof(PromptTocIsEmpty));
    }

    private void UpdatePromptTocCurrent()
    {
        foreach (var entry in _allPromptEntries)
        {
            entry.IsCurrent = entry.Seq == _promptTocCurrentSeq;
        }
    }

    private void MovePromptSelection(int delta)
    {
        if (!IsPromptTocOpen)
        {
            // The keyboard navigation also works with the TOC closed; sync the index first.
            RebuildPromptToc();
        }

        if (_allPromptEntries.Count == 0)
        {
            return;
        }

        // One past the newest entry, so the first press of either direction lands on the newest prompt.
        var current = _promptTocCurrentSeq == 0 ? _allPromptEntries.Count + 1 : _promptTocCurrentSeq;
        var target = Math.Clamp(current + delta, 1, _allPromptEntries.Count);
        if (target == _promptTocCurrentSeq)
        {
            return;
        }

        JumpToPromptBySeq(target);
    }

    private AwTimelineMessageItem? FindPromptMessage(int seq)
    {
        var seen = 0;
        foreach (var item in Messages)
        {
            if (IsRegularPrompt(item))
            {
                seen++;
                if (seen == seq)
                {
                    return item;
                }
            }
        }

        return null;
    }

    /// <summary>A user prompt worth listing: plain user turns only, not guest or collab-injected messages.</summary>
    private static bool IsRegularPrompt(AwTimelineMessageItem item) =>
        item.Kind == AwTimelineItemKind.User
        && !item.IsGuest
        && !item.IsCollabTaskMessage
        && !item.IsCollabSignal;
}

/// <summary>One prompt row in the TOC: a stable sequence number plus a preview snippet, no reference to the timeline item.</summary>
public sealed partial class PromptTocEntry : ObservableObject
{
    private readonly Action _jump;
    private bool _isCurrent;

    public PromptTocEntry(int seq, string preview, Action jump)
    {
        Seq = seq;
        Preview = preview;
        LabelText = string.Format(AppLangResources.Get(AppLangResourceKind.AgentGuiPromptTocEntryLabel), seq);
        _jump = jump;
    }

    /// <summary>1-based position among the user prompts of the session; the jump target is resolved by re-scanning the timeline.</summary>
    public int Seq { get; }

    /// <summary>Single-line preview of the prompt text shown in the TOC row.</summary>
    public string Preview { get; }

    /// <summary>Localized full label ("Prompt 3") used for tooltips and automation names.</summary>
    public string LabelText { get; }

    /// <summary>True for the entry the page is currently scrolled to; highlighted in the TOC.</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public void Jump() => _jump();
}
