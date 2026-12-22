using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Conversations;

/// <param name="Name">What the chip shows; for a picture also the <c>#</c> token in the text.</param>
/// <param name="RemotePath">Where the host keeps it.</param>
internal sealed record ConversationAttachment(string Name, string RemotePath, bool IsImage);

/// <summary>A message taken out of the composer, complete enough to put back when sending fails.</summary>
internal sealed record TakenMessage(
    string Text,
    string Draft,
    string? Quote,
    IReadOnlyList<ConversationAttachment> Attachments,
    IReadOnlyList<MentionToken> Tokens)
{
    /// <summary>Whom the text still addresses: a token that was edited away, even partly, no longer counts.</summary>
    public IReadOnlyList<ConversationMention> Mentions { get; } =
    [
        .. MentionText.DistinctInOrder(MentionText.Scan(Draft, Tokens))
            .Where(static t => CollabMentionKinds.IsCollab(t.Kind))
            .Select(static t => new ConversationMention(t.Kind, t.TargetId, t.Text, t.AgentId)),
    ];
}

/// <param name="Text">What it puts into the draft.</param>
/// <param name="Target">Whom it addresses; null for a slash command.</param>
internal sealed record ComposerSuggestion(string Text, ConversationMentionTarget? Target = null);

internal enum ComposerTray
{
    None,
    Queue,
    Tasks,
}

internal enum ComposerSheet
{
    None,
    Attach,
    Model,
    Mode,
    ClearQueue,
}

/// <summary>What the user is writing. Held apart from the page so that a keystroke repaints the composer, not the timeline.</summary>
internal sealed class ConversationComposerState
{
    private const int MaxSuggestions = 6;
    private static readonly string[] BuiltInSlashCommands = ["/plan", "/compact", "/review", "/test", "/diff"];

    private readonly List<MentionToken> _mentions = [];
    private readonly List<ConversationAttachment> _attachments = [];
    private IReadOnlyList<ConversationMentionTarget> _mentionTargets = [];

    // The queue gives back plain text, so editing a queued message looks up here whom its tokens meant.
    // By token text, the latest wins.
    private readonly Dictionary<string, MentionToken> _sentMentions = new(StringComparer.Ordinal);

    // The queue only carries paths, so editing a queued message looks up here what each one was called.
    private readonly Dictionary<string, ConversationAttachment> _sentAttachments = new(StringComparer.Ordinal);

    public event Action? Changed;

    public string Draft { get; private set; } = string.Empty;
    public string? StagedQuote { get; private set; }
    public bool IsVoiceMode { get; private set; }
    public bool IsCancelling { get; private set; }
    public bool IsSending { get; private set; }
    public bool IsExpanded { get; private set; }
    public bool ShowJumpToEnd { get; private set; }
    public string? UploadText { get; private set; }
    public string? Notice { get; private set; }
    public ComposerTray Tray { get; private set; }
    public ComposerSheet Sheet { get; private set; }
    public ConversationDetails Details { get; private set; } = ConversationDetails.Empty;
    public IReadOnlyList<ConversationAttachment> Attachments => _attachments;

    public bool HasInput => !string.IsNullOrWhiteSpace(Draft) || _attachments.Count > 0 || !string.IsNullOrEmpty(StagedQuote);
    public bool CanSend => HasInput && !IsSending && UploadText is null;

    public void NotifyChanged() => Changed?.Invoke();

    public void SetDraft(string? value)
    {
        Draft = value ?? string.Empty;
        NotifyChanged();
    }

    public void SetVoiceMode(bool value)
    {
        IsVoiceMode = value;
        NotifyChanged();
    }

    public void SetCancelling(bool value)
    {
        IsCancelling = value;
        NotifyChanged();
    }

    public void SetSending(bool value) => Set(IsSending, value, v => IsSending = v);
    public void SetExpanded(bool value) => Set(IsExpanded, value, v => IsExpanded = v);
    public void SetShowJumpToEnd(bool value) => Set(ShowJumpToEnd, value, v => ShowJumpToEnd = v);
    public void SetUploadText(string? value) => Set(UploadText, value, v => UploadText = v);
    public void SetNotice(string? value) => Set(Notice, value, v => Notice = v);
    public void SetSheet(ComposerSheet value) => Set(Sheet, value, v => Sheet = v);
    public void ToggleTray(ComposerTray tray) => Set(Tray, Tray == tray ? ComposerTray.None : tray, v => Tray = v);

    public void SetDetails(ConversationDetails value)
    {
        if (ReferenceEquals(Details, value)) return;
        Details = value;
        NotifyChanged();
    }

    // The timeline reports in on every frame it moves; only a real change may repaint the composer.
    private void Set<T>(T current, T value, Action<T> apply)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        apply(value);
        NotifyChanged();
    }

    /// <summary>Adds an uploaded file. A picture is also named in the text, so a sentence can say which one it means.</summary>
    public void AddAttachment(string name, string remotePath, bool isImage)
    {
        if (isImage)
        {
            var label = MobileLangResources.Format(MobileLangResourceKind.UploadImageLabel, MentionText.NextImageNumber(_mentions));
            var token = MentionText.BuildImageToken(label);
            _mentions.Add(token);
            Draft = MentionText.InsertToken(Draft, Draft.Length, Draft.Length, token.Text).Text;
            name = label;
        }

        _attachments.Add(new ConversationAttachment(name, remotePath, isImage));
        NotifyChanged();
    }

    public void RemoveAttachment(ConversationAttachment attachment)
    {
        _attachments.Remove(attachment);
        if (_mentions.FirstOrDefault(m => m.Kind == MentionText.ImageKind && m.TargetId == attachment.Name) is { } token)
        {
            var spans = MentionText.Scan(Draft, _mentions).Where(s => s.Token == token).ToList();
            _mentions.Remove(token);
            for (var i = spans.Count - 1; i >= 0; i--)
            {
                var end = spans[i].End < Draft.Length && Draft[spans[i].End] == ' ' ? spans[i].End + 1 : spans[i].End;
                Draft = Draft.Remove(spans[i].Start, end - spans[i].Start);
            }
        }

        NotifyChanged();
    }

    /// <summary>Puts a queued message back for editing, after anything already being written.</summary>
    public void RestoreQueued(ConversationQueuedPrompt prompt)
    {
        if (!string.IsNullOrWhiteSpace(prompt.Text))
        {
            Draft = string.IsNullOrWhiteSpace(Draft) ? prompt.Text : $"{Draft.TrimEnd()}\n{prompt.Text}";
        }

        foreach (var span in MentionText.Scan(prompt.Text, _sentMentions.Values))
        {
            if (!_mentions.Contains(span.Token)) _mentions.Add(span.Token);
        }

        foreach (var path in prompt.Attachments)
        {
            var name = Path.GetFileName(path) is { Length: > 0 } file ? file : path;
            var attachment = _sentAttachments.GetValueOrDefault(path)
                ?? new ConversationAttachment(name, path, ConversationAttachments.IsImageName(name));
            if (_attachments.Any(a => a.RemotePath == attachment.RemotePath)) continue;
            _attachments.Add(attachment);

            // The token is still in the restored text; knowing it again keeps removal and numbering right.
            var token = MentionText.BuildImageToken(attachment.Name);
            if (attachment.IsImage && !_mentions.Contains(token)) _mentions.Add(token);
        }

        Tray = ComposerTray.None;
        NotifyChanged();
    }

    /// <summary>Gives a message back that could not be sent, unless something new was written meanwhile.</summary>
    public void Restore(TakenMessage message)
    {
        if (!HasInput)
        {
            Draft = message.Draft;
            StagedQuote = message.Quote;
            _attachments.AddRange(message.Attachments);
            _mentions.Clear();
            _mentions.AddRange(message.Tokens);
        }

        NotifyChanged();
    }

    public void StageQuote(string? selection)
    {
        var normalized = selection is null ? string.Empty : QuoteText.Normalize(selection);
        StagedQuote = normalized.Length > 0 ? normalized : null;
        NotifyChanged();
    }

    /// <summary>Returns the message to send and clears the composer, or null when there is nothing to send.</summary>
    public TakenMessage? TakeMessage()
    {
        if (!CanSend) return null;
        var body = Draft.Trim();

        var composed = string.IsNullOrEmpty(StagedQuote)
            ? body
            : $"> {StagedQuote.Replace("\n", "\n> ", StringComparison.Ordinal)}\n\n{body}";

        var taken = new TakenMessage(composed.Trim(), Draft, StagedQuote, [.. _attachments], [.. _mentions]);
        foreach (var span in MentionText.Scan(Draft, _mentions)) _sentMentions[span.Token.Text] = span.Token;
        foreach (var attachment in _attachments) _sentAttachments[attachment.RemotePath] = attachment;

        Draft = string.Empty;
        StagedQuote = null;
        IsExpanded = false;
        Notice = null;
        _attachments.Clear();
        _mentions.Clear();
        NotifyChanged();
        return taken;
    }

    /// <summary>An <c>@</c> is being typed, so the page should have the targets at hand.</summary>
    public bool IsMentioning => FindMention() is not null;

    public void SetMentionTargets(IReadOnlyList<ConversationMentionTarget> targets)
    {
        _mentionTargets = targets;
        NotifyChanged();
    }

    private MentionQuery? FindMention() => MentionText.FindQuery(Draft, Draft.Length, MentionText.Scan(Draft, _mentions));

    /// <summary>The token for a target, for example <c>@Codex（重构登录）</c>; unique among those already in the draft.</summary>
    private string TokenOf(ConversationMentionTarget target) => MentionText.BuildLabel(
        target.Name.TrimStart('@'),
        target.Kind == CollabMentionKinds.Session ? target.Detail : null,
        target.Kind,
        target.TargetId,
        _mentions);

    public void ApplySuggestion(ComposerSuggestion suggestion)
    {
        var spans = MentionText.Scan(Draft, _mentions);
        if (suggestion.Target is { } target)
        {
            var token = new MentionToken(target.Kind, target.TargetId, suggestion.Text, target.AgentId);
            if (!_mentions.Any(m => m.Kind == token.Kind && m.TargetId == token.TargetId)) _mentions.Add(token);
            var start = MentionText.FindQuery(Draft, Draft.Length, spans)?.Start ?? Draft.Length;
            Draft = MentionText.InsertToken(Draft, start, Draft.Length, token.Text).Text;
        }
        else if (SlashCommandText.FindQuery(Draft, Draft.Length, spans) is { } slash)
        {
            Draft = SlashCommandText.ApplyInsertion(Draft, Draft.Length, slash, suggestion.Text).Text;
        }

        NotifyChanged();
    }

    public IReadOnlyList<ComposerSuggestion> ComputeSuggestions()
    {
        if (string.IsNullOrEmpty(Draft)) return [];
        var spans = MentionText.Scan(Draft, _mentions);

        if (SlashCommandText.FindQuery(Draft, Draft.Length, spans) is { } slash)
        {
            var commands = Details.Choices.Commands.Count > 0
                ? Details.Choices.Commands.Where(static c => c.StartsWith('/')).ToArray()
                : BuiltInSlashCommands;
            return
            [
                .. commands
                    .Where(c => c[1..].StartsWith(slash.Query, StringComparison.OrdinalIgnoreCase))
                    .Take(MaxSuggestions)
                    .Select(static c => new ComposerSuggestion(c)),
            ];
        }

        if (MentionText.FindQuery(Draft, Draft.Length, spans) is { } mention)
        {
            return
            [
                .. _mentionTargets
                    .Select(t => (Target: t, Rank: RankOf(t, mention.Query)))
                    .Where(static t => t.Rank >= 0)
                    .OrderBy(static t => t.Rank)
                    .Take(MaxSuggestions)
                    .Select(t => new ComposerSuggestion(TokenOf(t.Target), t.Target)),
            ];
        }

        return [];
    }

    /// <summary>0 when a name starts with the query, 1 when one contains it, -1 when none does.</summary>
    private static int RankOf(ConversationMentionTarget target, string query)
    {
        string?[] names = [target.Name, target.Detail, target.AgentId, .. target.Aliases ?? []];
        if (names.Any(n => n?.StartsWith(query, StringComparison.OrdinalIgnoreCase) == true)) return 0;
        return names.Any(n => n?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ? 1 : -1;
    }
}
