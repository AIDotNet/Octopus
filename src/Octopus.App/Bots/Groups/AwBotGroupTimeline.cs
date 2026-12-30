using System.Globalization;
using AwA.Arc;
using Octopus.App.Localization;
using Octopus.Core.Bots;

namespace Octopus.App.Bots.Groups;

internal static class AwBotGroupTimeline
{
    internal static IReadOnlyList<SelectOption> CollaborationOptions =>
    [
        new(nameof(BotGroupCollabMode.OrchestratorLed), AwBotUiHelpers.L(AppLangResourceKind.BotGroupCoordinate)),
        new(nameof(BotGroupCollabMode.ParallelByNeed), AwBotUiHelpers.L(AppLangResourceKind.BotGroupParallel)),
        new(nameof(BotGroupCollabMode.IndependentReview), AwBotUiHelpers.L(AppLangResourceKind.BotGroupIndependent)),
    ];

    internal static BotGroupCollabMode CollaborationMode(string key) => key switch
    {
        nameof(BotGroupCollabMode.ParallelByNeed) => BotGroupCollabMode.ParallelByNeed,
        nameof(BotGroupCollabMode.IndependentReview) => BotGroupCollabMode.IndependentReview,
        _ => BotGroupCollabMode.OrchestratorLed,
    };

    internal static string CollaborationHelp(string key) => AwBotUiHelpers.L(CollaborationMode(key) switch
    {
        BotGroupCollabMode.ParallelByNeed => AppLangResourceKind.BotGroupParallelHelp,
        BotGroupCollabMode.IndependentReview => AppLangResourceKind.BotGroupIndependentHelp,
        _ => AppLangResourceKind.BotGroupCoordinateHelp,
    });

    internal static IReadOnlyList<SelectOption> ReplyOptions(IEnumerable<BotDefinition> members) =>
    [
        new("mentions", AwBotUiHelpers.L(AppLangResourceKind.BotGroupReplyModeMentions)),
        new("all", AwBotUiHelpers.L(AppLangResourceKind.BotGroupReplyModeAll)),
        .. members.Select(m => new SelectOption("bot:" + m.Id, BotGroupMentionParser.FormatMention(m.Name))),
    ];

    internal static BotGroupReplyMode ReplyMode(string key) => key switch
    {
        "all" => new() { Kind = BotGroupReplyModeKind.All },
        _ when key.StartsWith("bot:", StringComparison.Ordinal) => new() { Kind = BotGroupReplyModeKind.Bot, BotId = key[4..] },
        _ => new(),
    };

    // Keep a handoff with its owner request. Older pages may no longer include the original message.
    internal static IEnumerable<BotGroupMessage> Order(IReadOnlyList<BotGroupMessage> messages)
    {
        var roots = messages.Where(m => m.IsOwner).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var children = messages.Where(m => m.IsMentionHandoff && roots.Contains(m.EffectiveRootRequestId))
            .ToLookup(m => m.EffectiveRootRequestId, StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.IsMentionHandoff && roots.Contains(message.EffectiveRootRequestId)) continue;
            yield return message;
            foreach (var child in children[message.Id]) yield return child;
        }
    }

    internal static string DisplayReply(BotGroupTurn turn, string reply, IReadOnlyList<BotDefinition> members)
    {
        if (turn.HandedOff is not { Count: > 0 } targets || !reply.Contains("/handoff ", StringComparison.Ordinal)) return reply;
        var names = members.Select(m => new BotGroupNamedMember(m.Id, m.Name)).ToArray();
        var assignments = BotGroupMentionParser.ExtractReplyMentions(reply, names, turn.BotId);
        // Only hide accepted commands. The original response remains available in the inspector.
        foreach (var assignment in assignments.Where(a => a.IsCommand).OrderByDescending(a => a.Start))
        {
            if (!targets.Contains(assignment.BotId)) continue;
            var start = reply.LastIndexOf('\n', assignment.Start) + 1;
            var end = reply.IndexOf('\n', assignment.Start);
            reply = reply.Remove(start, (end < 0 ? reply.Length : end + 1) - start);
        }

        return string.IsNullOrWhiteSpace(reply) ? AwBotUiHelpers.L(AppLangResourceKind.BotGroupDelegated) : reply.TrimEnd();
    }

    internal static string Summary(string text)
    {
        var line = text.AsSpan().Trim();
        var end = line.IndexOfAny('\r', '\n');
        if (end >= 0) line = line[..end];
        return line.Length <= 90 ? line.ToString() : string.Concat(line[..(char.IsHighSurrogate(line[89]) ? 89 : 90)], "…");
    }

    internal static string FormatVerificationState(BotGroupTurnVerificationState state) => state switch
    {
        BotGroupTurnVerificationState.Verified => AwBotUiHelpers.L(AppLangResourceKind.BotGroupTurnVerified),
        BotGroupTurnVerificationState.NeedsVerification => AwBotUiHelpers.L(AppLangResourceKind.BotGroupTurnNeedsVerification),
        BotGroupTurnVerificationState.Unconfirmed => AwBotUiHelpers.L(AppLangResourceKind.BotGroupTurnUnconfirmed),
        _ => string.Empty,
    };

    internal static string? FormatTurnTokens(BotGroupTurn turn)
    {
        if (turn.Usage is not { } u)
        {
            return null;
        }
        var total = Math.Max(0, u.InputTokens) + Math.Max(0, u.CacheReadTokens) + Math.Max(0, u.CacheCreationTokens) + Math.Max(0, u.OutputTokens);
        if (total <= 0)
        {
            return null;
        }
        var formatted = BotWorkItemMetrics.FormatTokens(total);
        return u.IsIncremental ? $"{formatted} tok" : $"~{formatted} tok";
    }

    internal static string? FormatTurnDuration(BotGroupTurn turn)
    {
        if (turn.CompletedAt is not { } completedAt)
        {
            return null;
        }

        var start = turn.StartedAt ?? turn.CreatedAt;
        var elapsed = completedAt - start;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        if (elapsed.TotalMinutes >= 1.0)
        {
            var minutes = (int)elapsed.TotalMinutes;
            var seconds = elapsed.Seconds;
            return string.Create(CultureInfo.InvariantCulture, $"{minutes}m {seconds}s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, (int)Math.Round(elapsed.TotalSeconds))}s");
    }

    internal static string Status(BotGroupTurnStatus status) => status switch
    {
        BotGroupTurnStatus.Queued => AwBotUiHelpers.L(AppLangResourceKind.BotGroupTurnQueued),
        BotGroupTurnStatus.Running => AwBotUiHelpers.L(AppLangResourceKind.BotGroupTurnRunning),
        BotGroupTurnStatus.Completed => AwBotUiHelpers.L(AppLangResourceKind.BotGroupTurnCompleted),
        BotGroupTurnStatus.Stopped => AwBotUiHelpers.L(AppLangResourceKind.BotGroupTurnStopped),
        BotGroupTurnStatus.Failed => AwBotUiHelpers.L(AppLangResourceKind.BotGroupTurnFailed),
        _ => status.ToString(),
    };
}
