using AwA.Arc;
using AwAUI.Svg;
using Octopus.Core.Bots;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Component = AwAUI.UI.Component;

namespace Octopus.Mobile.Conversations;

/// <summary>
/// One entry of the timeline. It is a component of its own so that a streamed answer rebuilds only itself, not the page
/// with all the entries above it.
/// </summary>
public partial class ConversationEntryView
{
    private static readonly AwAUI.Size ThumbnailSize = new((float)ConversationImageSegment.ThumbnailMaxWidth, (float)ConversationImageSegment.ThumbnailMaxHeight);
    private ConversationViewModel? _owner;

    /// <summary>The conversation the entry belongs to: it runs the commands of its cards.</summary>
    public ConversationViewModel Owner
    {
        get => _owner ?? throw new InvalidOperationException("The entry has no conversation.");
        set => _owner = value;
    }

    private static SvgDocument SystemTriggerIcon(BotSystemTriggerEnvelope trigger) =>
        trigger.HasEscalation
            ? ArcIcons.TriangleAlert
            : trigger.Kind switch
            {
                BotSystemTriggerKind.LookAround => ArcIcons.Eye,
                BotSystemTriggerKind.MemoryMaintenance => ArcIcons.Sparkles,
                BotSystemTriggerKind.AutoCompact => ArcIcons.Minimize2,
                _ => ArcIcons.Clock,
            };

    private static string SystemTriggerTitle(BotSystemTriggerEnvelope trigger) =>
        trigger.Kind switch
        {
            BotSystemTriggerKind.LookAround => MobileLangResources.Get(MobileLangResourceKind.ConversationSystemTriggerLookAround),
            BotSystemTriggerKind.MemoryMaintenance => MobileLangResources.Get(MobileLangResourceKind.ConversationSystemTriggerMemoryMaintenance),
            BotSystemTriggerKind.AutoCompact => MobileLangResources.Get(MobileLangResourceKind.ConversationSystemTriggerAutoCompact),
            _ => trigger.HasTitle
                ? MobileLangResources.Format(MobileLangResourceKind.ConversationSystemTriggerScheduledNamed, trigger.Title!)
                : MobileLangResources.Get(MobileLangResourceKind.ConversationSystemTriggerScheduled),
        };

    /// <summary>"Task delegated by Lead": what it is and who sent it. An old message names only an id; the session's title is better.</summary>
    private static string CollabTitle(ConversationUserEntry entry, RemoteSession? peer)
    {
        var kind = MobileLangResources.Get(entry.CollabKind switch
        {
            CollabEnvelopeKind.Task => MobileLangResourceKind.ConversationPeerTaskFrom,
            CollabEnvelopeKind.Reply => MobileLangResourceKind.ConversationPeerReplyFrom,
            CollabEnvelopeKind.Notice => MobileLangResourceKind.ConversationPeerNotice,
            _ => MobileLangResourceKind.ConversationPeerMessageFrom,
        });
        var sender = string.Equals(entry.CollabSender, entry.CollabSessionId, StringComparison.Ordinal) ? peer?.Title ?? entry.CollabSender : entry.CollabSender;
        return string.IsNullOrEmpty(sender) ? kind : $"{kind} {sender}";
    }

    private string Hold(ConversationAssistantEntry turn, ConversationAssistantSegment segment) =>
        ConversationCopyText.KeyOf(turn, turn.Segments.IndexOf(segment));

    private string HoldStep(ConversationAssistantEntry turn, ConversationWorkStep step) => ConversationCopyText.KeyOf(turn, step);

    /// <summary>An answer can be sent once something is chosen or written.</summary>
    private bool CanSubmit(ConversationQuestionEntry question)
    {
        foreach (var field in question.Fields)
        {
            Watch(field);
            foreach (var choice in field.Choices) Watch(choice);
        }
        return question.IsOpen && ConversationViewModel.HasQuestionAnswer(question);
    }

    protected override bool PropsEqual(Component other) =>
        base.PropsEqual(other) && other is ConversationEntryView view && ReferenceEquals(view._owner, _owner);

    protected override void AdoptProps(Component other)
    {
        base.AdoptProps(other);
        _owner = ((ConversationEntryView)other)._owner;
    }
}
