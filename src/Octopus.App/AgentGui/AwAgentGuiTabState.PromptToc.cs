using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

/// <summary>
/// Prompt table of contents (TOC) for long agent sessions: a mask-blocked overlay listing every
/// user prompt so the user can jump between them without scrolling. The index is built when the
/// overlay opens and follows the timeline while it stays open, because replies and queued prompts
/// keep arriving behind the mask.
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

    /// <summary>Set by the mounted timeline so navigation starts from what is on screen; null without one.</summary>
    internal IPromptTocViewport? PromptTocViewport { get; set; }

    partial void OnIsPromptTocOpenChanged(bool value)
    {
        if (!value)
        {
            return;
        }

        RebuildPromptToc();
        _promptTocCurrentSeq = Math.Clamp(LocatePrompt().Seq, Math.Min(1, _allPromptEntries.Count), _allPromptEntries.Count);
        UpdatePromptTocCurrent();
    }

    partial void OnPromptTocFilterChanged(string value) => ApplyPromptFilter();

    public void TogglePromptToc() => IsPromptTocOpen = !IsPromptTocOpen;

    public void ClosePromptToc() => IsPromptTocOpen = false;

    public void PreviousPrompt() => MovePromptSelection(-1);

    public void NextPrompt() => MovePromptSelection(1);

    /// <summary>Requests the mounted timeline to scroll to a specific message id (e.g. from a quote card).</summary>
    public void RequestJumpToMessage(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        PromptJumpRequested?.Invoke(this, messageId);
    }

    /// <summary>Closes the TOC and drops its index; called whenever the timeline is cleared.</summary>
    public void ResetPromptToc()
    {
        IsPromptTocOpen = false;
        PromptTocFilter = string.Empty;
        _allPromptEntries.Clear();
        FilteredPromptEntries.Clear();
        _promptTocCurrentSeq = 0;
        NotifyPromptEntriesChanged();
    }

    // Every path that empties the timeline (replay, hydration, remote snapshots) ends in a Reset, so handling it
    // here covers them all without each caller having to remember the TOC.
    private void SyncPromptToc(NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset && Messages.Count == 0)
        {
            ResetPromptToc();
            return;
        }

        var touchesPrompts = e.Action != NotifyCollectionChangedAction.Add
            || e.NewItems is null
            || e.NewItems.OfType<AwTimelineMessageItem>().Any(IsRegularPrompt);
        if (_messageBatchDepth == 0 && touchesPrompts)
        {
            RefreshOpenPromptToc();
        }
    }

    private void RefreshOpenPromptToc()
    {
        if (!IsPromptTocOpen)
        {
            return;
        }

        RebuildPromptToc();
        _promptTocCurrentSeq = Math.Min(_promptTocCurrentSeq, _allPromptEntries.Count);
        UpdatePromptTocCurrent();
    }

    private void NotifyPromptEntriesChanged()
    {
        OnPropertyChanged(nameof(PromptTocIsEmpty));
        OnPropertyChanged(nameof(FilteredPromptEntries));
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

        NotifyPromptEntriesChanged();
    }

    private void UpdatePromptTocCurrent()
    {
        foreach (var entry in _allPromptEntries)
        {
            entry.IsCurrent = entry.Seq == _promptTocCurrentSeq;
        }

        OnPropertyChanged(nameof(FilteredPromptEntries));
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

        var (seq, aligned) = LocatePrompt();
        if (delta > 0 && seq >= _allPromptEntries.Count)
        {
            // Nothing follows the newest prompt; jumping to its top would move the reader backwards.
            return;
        }

        // Reading below a prompt's top, "previous" first returns to that top, like a media player's back button.
        var target = delta < 0 && !aligned ? seq : seq + delta;
        JumpToPromptBySeq(Math.Clamp(target, 1, _allPromptEntries.Count));
    }

    /// <summary>
    /// The prompt being read and whether the page rests on its top. The last jump target counts until the user scrolls
    /// away from it; short prompts near the end cannot reach the top, so the viewport alone would not tell them apart.
    /// </summary>
    private (int Seq, bool Aligned) LocatePrompt()
    {
        if (PromptTocViewport is not { } viewport)
        {
            return _promptTocCurrentSeq == 0 ? (_allPromptEntries.Count, false) : (_promptTocCurrentSeq, true);
        }

        if (_promptTocCurrentSeq > 0
            && FindPromptMessage(_promptTocCurrentSeq) is { } last
            && viewport.IsRestingOn(last.Id))
        {
            return (_promptTocCurrentSeq, true);
        }

        var topIndex = viewport.TopMessageIndex;
        var seq = 0;
        for (var i = 0; i <= topIndex && i < Messages.Count; i++)
        {
            if (IsRegularPrompt(Messages[i]))
            {
                seq++;
            }
        }

        var aligned = topIndex >= 0 && topIndex < Messages.Count
            && IsRegularPrompt(Messages[topIndex])
            && viewport.IsRestingOn(Messages[topIndex].Id);
        return (seq, aligned);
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

    /// <summary>A user prompt worth listing: plain user turns only, not guest, collab-injected, or system-triggered runs.</summary>
    private static bool IsRegularPrompt(AwTimelineMessageItem item) =>
        item.Kind == AwTimelineItemKind.User
        && !item.IsGuest
        && !item.IsCollabMessage
        && !item.IsSystemTrigger;
}

/// <summary>What the timeline currently shows, as far as prompt navigation needs to know.</summary>
internal interface IPromptTocViewport
{
    /// <summary>Index in <see cref="AwAgentGuiTabState.Messages"/> of the message at the prompt jump line; -1 above the first.</summary>
    int TopMessageIndex { get; }

    /// <summary>True when the page is where a jump to this message leaves it.</summary>
    bool IsRestingOn(string messageId);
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
        LabelText = AppLangResources.Format(AppLangResourceKind.AgentGuiPromptTocEntryLabel, seq);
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
