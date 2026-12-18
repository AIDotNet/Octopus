using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Account;

/// <summary>Mobile CoWork Wallet page displaying balance details (read-only on iOS per App Store 3.1.1).</summary>
public sealed class WalletPage : Component
{
    public IAccountSession? Account { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var account = Account ?? MobileHost.Account;
        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.WalletTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.WalletTitle),
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.WalletSubtitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-card",
                            Children =
                            [
                                new Text(MobileLangResources.Get(MobileLangResourceKind.WalletAvailableBalance)) { Class = "mob-card-muted" },
                                new Text(account.WalletBalanceText) { Style = "font-size: 32px; font-weight: 700;" },
                            ],
                        },
                    ],
                },
            ],
        };
    }
}
