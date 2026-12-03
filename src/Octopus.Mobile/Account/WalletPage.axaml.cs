using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Account;

/// <summary>Dedicated Mobile Wallet page reached from the "Me" tab for CoWork balance and Stripe top-up.</summary>
public partial class WalletPage : Page, IClosablePage
{
    private readonly WalletViewModel _viewModel;

    public WalletPage(WalletViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.ToastRequested += OnToastRequested;
    }

    private void OnToastRequested(string message) => WalletToast.Show(message);

    public void OnClosed()
    {
        _viewModel.ToastRequested -= OnToastRequested;
        _viewModel.Dispose();
    }
}
