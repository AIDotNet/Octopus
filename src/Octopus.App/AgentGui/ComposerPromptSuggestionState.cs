using Octopus.Acp.Protocol;

namespace Octopus.App.AgentGui;

/// <summary>Pure state machine for one inline composer prompt suggestion.</summary>
public sealed class ComposerPromptSuggestionState
{
    public string? Suggestion { get; private set; }

    public bool ApplyUpdate(IReadOnlyList<string> suggestions, bool isReplay, bool acceptNonEmpty = true)
    {
        if (isReplay) return false;
        var next = suggestions
            .Select(AcpProtocolParser.NormalizePromptSuggestionText)
            .FirstOrDefault(text => !string.IsNullOrEmpty(text));
        if (next is not null && !acceptNonEmpty) return false;
        if (string.Equals(Suggestion, next, StringComparison.Ordinal)) return false;
        Suggestion = next;
        return true;
    }

    public bool Clear()
    {
        if (Suggestion is null) return false;
        Suggestion = null;
        return true;
    }

    public bool IsVisible(string? draftText, bool isPickerOpen, bool isTurnActive, bool hasQueuedPrompts, bool hasLiveSession) =>
        !string.IsNullOrEmpty(Suggestion)
        && string.IsNullOrEmpty(draftText)
        && !isPickerOpen
        && !isTurnActive
        && !hasQueuedPrompts
        && hasLiveSession;

    public bool TryAccept(
        string? draftText,
        bool isPickerOpen,
        bool isTurnActive,
        bool hasQueuedPrompts,
        bool hasLiveSession,
        bool hasImePreedit,
        out string acceptedText)
    {
        if (!hasImePreedit
            && IsVisible(draftText, isPickerOpen, isTurnActive, hasQueuedPrompts, hasLiveSession)
            && Suggestion is { } accepted)
        {
            acceptedText = accepted;
            return true;
        }
        acceptedText = "";
        return false;
    }
}
