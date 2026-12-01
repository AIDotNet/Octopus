using Avalonia;
using Avalonia.Controls;

namespace Octopus.App.AgentGui;

public partial class AgentConversationHeaderView : UserControl
{
    public static readonly StyledProperty<Control?> ActionsProperty =
        AvaloniaProperty.Register<AgentConversationHeaderView, Control?>(nameof(Actions));

    public Control? Actions
    {
        get => GetValue(ActionsProperty);
        set => SetValue(ActionsProperty, value);
    }

    public AgentConversationHeaderView() => InitializeComponent();
}
