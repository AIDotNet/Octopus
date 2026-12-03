using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Files;

/// <summary>Shows the unified diff of one uncommitted change (design/ui/移动端功能扩展方案.html, ⑤).</summary>
public partial class DiffPage : Page, IClosablePage
{
    private readonly DiffViewModel _viewModel;

    public DiffPage(DiffViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _ = viewModel.LoadAsync();
    }

    public void OnClosed() => _viewModel.Dispose();
}
