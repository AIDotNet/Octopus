using AwAUI;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.Core.Bots;

namespace Octopus.App.Bots.Groups;

internal static class AwBotGroupMentions
{
    internal const string Everyone = "everyone";

    // A trigger is part of the draft only at a word boundary, never inside an email address.
    internal static int QueryStart(string text, int caret)
    {
        for (var i = caret - 1; i >= 0; i--)
        {
            var c = text[i];
            if (c == '@') return i == 0 || !NeedsSpace(text[i - 1]) ? i : -1;
            // Punctuation can end a mention without a following space, especially in Chinese.
            if (char.IsWhiteSpace(c) || (char.IsPunctuation(c) && c is not ('_' or '-' or '.'))) break;
            if (c == '.' && i == caret - 1) break;
        }

        return -1;
    }

    internal static (string Text, int Caret) Insert(string text, int start, int end, string name)
    {
        var query = start == end ? QueryStart(text, start) : -1;
        if (query >= 0) start = query;
        if (end < text.Length && text[end] == ' ') end++;
        var space = start > 0 && NeedsSpace(text[start - 1]) ? " " : "";
        var mention = $"{space}@{name.Trim()} ";
        return (string.Concat(text.AsSpan(0, start), mention, text.AsSpan(end)), start + mention.Length);
    }

    internal static (IReadOnlyList<InputHighlightSpan>? Highlights, string? Hint) Preview(
        string text, IReadOnlyList<BotDefinition> members, BotGroupReplyMode? replyMode)
    {
        if (string.IsNullOrWhiteSpace(text) || members.Count == 0) return default;
        var named = members.Select(static b => new BotGroupNamedMember(b.Id, b.Name)).ToArray();
        var audience = BotGroupMentionParser.ResolveDraftAudience(text, replyMode ?? new(), named, out var matches);
        var background = new Color(0.31f, 0.55f, 0.97f, 0.18f);
        InputHighlightSpan[]? highlights = matches.Count == 0 ? null : [.. matches
            .Where(static m => m.Match is BotGroupMentionMatch.Member or BotGroupMentionMatch.Everyone)
            .Select(m => new InputHighlightSpan(m.Start, m.End, Background: background))];
        return (highlights, replyMode is null ? null : DescribeAudience(audience, named));
    }

    internal static string? ErrorMessage(BotGroupAudienceError error) => error switch
    {
        BotGroupAudienceError.AmbiguousMention => AwBotUiHelpers.L(AppLangResourceKind.BotGroupComposerErrorAmbiguous),
        BotGroupAudienceError.UnknownLeadingMention => AwBotUiHelpers.L(AppLangResourceKind.BotGroupComposerErrorUnknown),
        BotGroupAudienceError.DefaultReplierNotMember => AwBotUiHelpers.L(AppLangResourceKind.BotGroupComposerErrorDefaultMissing),
        _ => null,
    };

    private static string DescribeAudience(BotGroupAudienceResult audience, IReadOnlyList<BotGroupNamedMember> members)
    {
        if (ErrorMessage(audience.Error) is { } error) return error;
        if (audience.BotIds.Count == 0) return AwBotUiHelpers.L(AppLangResourceKind.BotGroupComposerRepliesNone);
        if (audience.BotIds.Count == members.Count && members.Count > 1)
        {
            return AwBotUiHelpers.Format(AppLangResourceKind.BotGroupComposerRepliesAll, members.Count);
        }

        var names = members.Where(b => audience.BotIds.Contains(b.Id)).Select(static b => b.Name);
        return AwBotUiHelpers.Format(AppLangResourceKind.BotGroupComposerRepliesMentions, string.Join(AwBotUiHelpers.IsZh ? "、" : ", ", names));
    }

    private static bool NeedsSpace(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '@';
}
