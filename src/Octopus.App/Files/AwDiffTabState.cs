using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Octopus.App.Files;

/// <summary>PR review comment displayed in <see cref="AwDiffTabView"/>'s annotation drawer.</summary>
public sealed record AwPrReviewComment(
    string Id,
    string Author,
    string Location,
    string Body,
    bool IsPending = false,
    int? LineNumber = null);

/// <summary>Verdict choices when submitting a pull request review from <see cref="AwDiffTabView"/>.</summary>
public enum AwPrReviewVerdict
{
    Approve,
    RequestChanges,
    Comment,
}

/// <summary>
/// Stateful view-model backing <see cref="AwDiffTabView"/>: side-by-side/inline diff, change navigation,
/// block revert, Inline AI diff review bar, and PR review annotation drawer.
/// </summary>
public sealed partial class AwDiffTabState : ObservableObject, IDisposable
{
    private bool _disposed;
    public AwDiffTabState(AwFileLocation location, string originalText, string modifiedText, string? languageId = null)
    {
        ArgumentNullException.ThrowIfNull(location);
        Location = location;
        OriginalText = originalText ?? string.Empty;
        ModifiedText = modifiedText ?? string.Empty;
        SavedModifiedText = ModifiedText;
        LanguageId = string.IsNullOrWhiteSpace(languageId) ? AwFileKinds.LanguageIdFor(location.DisplayPath) : languageId;
        RecomputeLineStats();
    }

    public AwFileLocation Location { get; }

    public string LanguageId { get; }

    [ObservableProperty]
    public partial string OriginalText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string ModifiedText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string SavedModifiedText { get; private set; }

    [ObservableProperty]
    public partial bool RenderSideBySide { get; set; } = true;

    [ObservableProperty]
    public partial bool HideUnchangedRegions { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial bool IsReadOnly { get; set; } = true;

    [ObservableProperty]
    public partial double FontSize { get; set; } = 13.5;

    [ObservableProperty]
    public partial int AddedLines { get; private set; }

    [ObservableProperty]
    public partial int RemovedLines { get; private set; }

    [ObservableProperty]
    public partial string? SaveError { get; set; }

    [ObservableProperty]
    public partial bool HasActivePrReview { get; set; }

    [ObservableProperty]
    public partial bool IsPrReviewOpen { get; set; }

    [ObservableProperty]
    public partial string PrReviewTitle { get; set; } = "PR Review";

    [ObservableProperty]
    public partial string NewCommentLineText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewCommentBody { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReviewSummaryBody { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? PrReviewFeedback { get; set; }

    [ObservableProperty]
    public partial bool ShowInlineAiReviewBar { get; set; }

    [ObservableProperty]
    public partial string InlineAiPromptSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsInlineAiStreaming { get; set; }

    public ObservableCollection<AwPrReviewComment> ReviewComments { get; } = [];

    public bool HasUnsavedChanges => !IsReadOnly && !string.Equals(ModifiedText, SavedModifiedText, StringComparison.Ordinal);

    public bool CanSave => !IsReadOnly && HasUnsavedChanges;

    public string AddedText => $"+{AddedLines}";

    public string RemovedText => $"-{RemovedLines}";

    public Func<string, CancellationToken, Task>? SaveHandler { get; set; }

    public Action<AwPrReviewVerdict, string, IReadOnlyList<AwPrReviewComment>>? OnSubmitPrReview { get; set; }

    public Action? OnAcceptInlineAi { get; set; }

    public Action? OnRetryInlineAi { get; set; }

    public Action? OnDiscardInlineAi { get; set; }

    public void UpdateModifiedText(string updated)
    {
        if (string.Equals(ModifiedText, updated, StringComparison.Ordinal))
        {
            return;
        }

        ModifiedText = updated;
        RecomputeLineStats();
    }

    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        if (IsReadOnly)
        {
            return false;
        }

        try
        {
            if (SaveHandler is not null)
            {
                await SaveHandler(ModifiedText, ct).ConfigureAwait(false);
            }

            SavedModifiedText = ModifiedText;
            SaveError = null;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(CanSave));
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or System.IO.IOException)
        {
            SaveError = e.Message;
            return false;
        }
    }

    public bool AddPendingReviewComment(string author = "You")
    {
        var body = NewCommentBody.Trim();
        if (body.Length == 0)
        {
            return false;
        }

        int? line = int.TryParse(NewCommentLineText.Trim(), out var parsed) && parsed > 0 ? parsed : null;
        var location = line is { } n ? $"L{n}" : "File";
        var id = $"pending-{Guid.NewGuid():N}";
        ReviewComments.Add(new AwPrReviewComment(id, author, location, body, IsPending: true, LineNumber: line));
        NewCommentBody = string.Empty;
        NewCommentLineText = string.Empty;
        PrReviewFeedback = null;
        OnPropertyChanged(nameof(ReviewComments));
        return true;
    }

    public bool RemovePendingReviewComment(string commentId)
    {
        for (var i = 0; i < ReviewComments.Count; i++)
        {
            if (ReviewComments[i].IsPending && string.Equals(ReviewComments[i].Id, commentId, StringComparison.Ordinal))
            {
                ReviewComments.RemoveAt(i);
                OnPropertyChanged(nameof(ReviewComments));
                return true;
            }
        }

        return false;
    }

    public void SubmitPrReview(AwPrReviewVerdict verdict)
    {
        var snapshot = new List<AwPrReviewComment>(ReviewComments);
        OnSubmitPrReview?.Invoke(verdict, ReviewSummaryBody.Trim(), snapshot);
        PrReviewFeedback = $"Submitted {verdict} ({snapshot.Count} comments).";
    }

    public void RecomputeLineStats()
    {
        var origLines = SplitLines(OriginalText);
        var modLines = SplitLines(ModifiedText);
        var origCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in origLines)
        {
            origCounts[line] = origCounts.GetValueOrDefault(line) + 1;
        }

        var added = 0;
        foreach (var line in modLines)
        {
            if (origCounts.TryGetValue(line, out var remaining) && remaining > 0)
            {
                origCounts[line] = remaining - 1;
            }
            else
            {
                added++;
            }
        }

        var removed = 0;
        foreach (var remaining in origCounts.Values)
        {
            removed += remaining;
        }

        AddedLines = added;
        RemovedLines = removed;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        OriginalText = string.Empty;
        ModifiedText = string.Empty;
        SavedModifiedText = string.Empty;
        ReviewComments.Clear();
        SaveHandler = null;
        OnSubmitPrReview = null;
    }

    private static string[] SplitLines(string text) =>
        string.IsNullOrEmpty(text)
            ? []
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
}
