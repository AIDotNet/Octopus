using Avalonia;
using Octopus.Mobile.Shell;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Account;

/// <summary>Dedicated Liquid Glass Account &amp; Services page pushed from Bot Home's Left Drawer.</summary>
public partial class AccountPage : Page, IClosablePage
{
    private readonly AccountPageViewModel _viewModel;

    public AccountPage(AccountPageViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_viewModel.IsSignedIn) _ = _viewModel.RefreshWalletQuietlyAsync();
    }

    public void OnClosed() => _viewModel.Dispose();
}
