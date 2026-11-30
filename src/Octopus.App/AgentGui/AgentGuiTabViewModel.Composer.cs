using System.Windows.Input;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel : IAgentConversationContext
{
    bool IAgentComposerContext.IsInputEnabled => true;
    ICommand IAgentComposerContext.ToggleCommandPopupCommand => ToggleCommandPopupCommand;
    ICommand IAgentComposerContext.ToggleFilePopupCommand => ToggleFilePopupCommand;
    ICommand IAgentComposerContext.ToggleRouteModeCommand => ToggleRouteModeCommand;
    ICommand IAgentComposerContext.PickImageCommand => PickImageCommand;
    ICommand IAgentComposerContext.ComposerActionCommand => ComposerActionCommand;
    ICommand IAgentConversationContext.UseQuickPromptCommand => UseQuickPromptCommand;
}
