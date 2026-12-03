using Avalonia.Controls;

namespace Octopus.App.Bots;

public partial class BotWorkItemDialogView : UserControl
{
    public BotWorkItemDialogView()
    {
        InitializeComponent();
    }

    public BotWorkItemDialogView(BotWorkItemDialogViewModel model) : this()
    {
        DataContext = model;
    }
}
