using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Account;

/// <summary>
/// Mandatory mobile sign-in page offering only email verification code and server-enabled third-party providers
/// (plus native Sign in with Apple on iOS).
/// </summary>
public partial class WelcomePage : Page, IClosablePage
{
    private readonly WelcomeViewModel _viewModel;

    public WelcomePage(WelcomeViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        if (viewModel.IsOnTop)
        {
            Header = new Navbar
            {
                ShowBack = true,
                BackText = MobileLangResources.Get(MobileLangResourceKind.Back),
                BackCommand = viewModel.BackCommand,
            };
        }
    }

    public void OnClosed() => _viewModel.Dispose();
}
