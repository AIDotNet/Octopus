using Octopus.Core.Bots;

namespace Octopus.App.Bots.Groups;

// The workspace owns its resizable inspector. Only its mounted room handles the panel's commands.
public sealed class AwBotGroupPanelActions
{
    internal event Action<BotDefinition>? MentionRequested;
    internal event Action<BotDefinition>? InspectRequested;

    internal void Mention(BotDefinition member) => MentionRequested?.Invoke(member);

    internal void Inspect(BotDefinition member) => InspectRequested?.Invoke(member);
}
