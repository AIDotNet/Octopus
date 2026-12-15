using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>Adapts host snapshots to the desktop's presentation-only timeline models; never owns an agent.</summary>
internal sealed class RemoteBotTurnPresentation(Action<string> reuse, Action<ToolCallItemViewModel> openScript) : IDisposable
{
    private AcpEntryMessage? _previous;
    public AgentTimelineItem? Item { get; private set; }

    internal void RecordAppliedMessage(AcpEntryMessage message) => _previous = message;

    public void Update(AcpEntryMessage message)
    {
        if (ReferenceEquals(message, _previous)) return;
        var previous = _previous;
        _previous = message;
        if (message.Kind == AcpEntryKinds.User)
        {
            if (Item is UserTurnItem user && previous is not null
                && StringListsEqual(message.Attachments, previous.Attachments)
                && (message.Text ?? "").StartsWith(user.Text, StringComparison.Ordinal))
            {
                user.Append((message.Text ?? "")[user.Text.Length..]);
                return;
            }
            Replace(new UserTurnItem(message.Text ?? "", message.Attachments?.Select(name =>
                new AcpPromptAttachment { Path = name, DisplayName = name }).ToList(), reuse));
            return;
        }
        if (message.Kind != AcpEntryKinds.Assistant)
        {
            Replace(null);
            return;
        }

        var hasBlocks = message.Blocks is { Count: > 0 };
        var hadBlocks = previous?.Blocks is { Count: > 0 };
        var textRevised = !hasBlocks
            && Item is AssistantTurnItem
            && previous is not null
            && !string.IsNullOrEmpty(previous.Text)
            && !(message.Text ?? "").StartsWith(previous.Text, StringComparison.Ordinal);

        if (Item is not AssistantTurnItem turn || hasBlocks != hadBlocks || textRevised)
        {
            turn = new AssistantTurnItem("remote", "Bot", openScript: openScript, isReplay: true);
            Replace(turn);
        }

        // Preserve manual work expansion across v1 streaming->completed transition, matching prior UX.
        var wasExpanded = !hasBlocks && turn.IsWorkExpanded;
        turn.SyncFromRemote(message);
        if (wasExpanded && !turn.IsWorkExpanded)
        {
            turn.IsWorkExpanded = true;
        }
    }

    private static bool StringListsEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        for (var i = 0; i < countA; i++)
        {
            if (!string.Equals(a![i], b![i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private void Replace(AgentTimelineItem? item)
    {
        (Item as IDisposable)?.Dispose();
        Item = item;
    }

    public void Dispose() => Replace(null);
}
