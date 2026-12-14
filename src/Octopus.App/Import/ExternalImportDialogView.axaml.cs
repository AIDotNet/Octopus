using Avalonia.Controls;

namespace Octopus.App.Import;

public sealed partial class ExternalImportDialogView : UserControl
{
    public ExternalImportDialogView()
    {
        InitializeComponent();
    }

    public ExternalImportDialogView(ExternalImportDialogViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }
}
