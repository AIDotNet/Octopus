using AwA.Arc.Mobile;
using AwA.Arc.QrCode;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>Device pairing verification page displaying the 6-digit code and native <see cref="QrCode"/>.</summary>
public sealed class PairingPage : Component
{
    public required string HostName { get; set; }
    public required PairingAttempt Attempt { get; set; }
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
        var qr = new QrCode
        {
            Value = Attempt.PairingUri,
            Size = 180f,
            Status = QrCodeStatus.Active,
            Variant = QrCodeVariant.Bordered,
            AccessibleLabel = MobileLangResources.Get(MobileLangResourceKind.PairingTitle),
        };

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.PairingTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.PairingTitle),
                Subtitle = HostName,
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
                            Style = "align-items: center;",
                            Children =
                            [
                                new Text(MobileLangResources.Get(MobileLangResourceKind.PairingHint)) { Class = "mob-card-muted" },
                                new Text(Attempt.Code) { Style = "font-size: 32px; font-weight: 700; font-family: var(--arc-font-mono); letter-spacing: 4px;" },
                                qr,
                                new Text(MobileLangResources.Get(MobileLangResourceKind.PairingWaiting)) { Class = "mob-card-muted" },
                                new MobileButton
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.Cancel),
                                    Variant = MobileButtonVariant.Tinted,
                                    FullWidth = true,
                                    Class = "mob-btn-stretch",
                                    OnClick = _ => Navigator?.Back(),
                                },
                            ],
                        },
                    ],
                },
            ],
        };
    }
}
