using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Shell;

/// <summary>First-run / signed-out Welcome &amp; Pairing entry page.</summary>
public sealed class WelcomePage : Component
{
    public IAccountSession? Account { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged; MobileLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged; MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var account = Account ?? MobileHost.Account;

        var actions = new List<Node>
        {
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.SignInWithOfficial),
                Icon = ArcIcons.Globe,
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = ev => { _ = account.SignInAsync(); },
            },
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.ScanQrToConnect),
                Icon = ArcIcons.Camera,
                Variant = MobileButtonVariant.Tinted,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ => Navigator?.ShowAddHost(),
            },
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.UseLocal),
                Variant = MobileButtonVariant.Plain,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ => account.UseLocalOnly(),
            },
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
                Variant = MobileButtonVariant.Plain,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ => Navigator?.ShowCustomServer(),
            },
        };

        return new Page
        {
            Title = "Octopus",
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Style = "justify-content: center; padding-top: 40px;",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-card",
                            Style = "align-items: center; text-align: center;",
                            Children =
                            [
                                MobileAssets.BuildAgentBadge("agy", "Octopus", "#2563EB", 56),
                                new Text("Octopus") { Style = "font-size: 24px; font-weight: 700;" },
                                new Text(MobileLangResources.Get(MobileLangResourceKind.WelcomeTagline)) { Class = "mob-card-muted" },
                            ],
                        },
                        new Div { Class = "mob-card", Children = [.. actions] },
                    ],
                },
            ],
        };
    }
}
