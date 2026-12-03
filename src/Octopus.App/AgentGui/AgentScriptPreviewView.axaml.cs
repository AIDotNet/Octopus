using Avalonia.Controls;

namespace Octopus.App.AgentGui;

/// <summary>Shared read-only full-script viewer. It never executes the displayed script.</summary>
public partial class AgentScriptPreviewView : UserControl
{
    public AgentScriptPreviewView() => InitializeComponent();
}
