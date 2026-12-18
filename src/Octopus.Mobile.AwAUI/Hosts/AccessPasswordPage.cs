using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>Access-password unlock page for pairing with an account computer without scanning a QR code.</summary>
public sealed class AccessPasswordPage : Component
{
    private string _password = string.Empty;
    private string? _error;

    public required RemoteHost Host { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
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

    protected override Node Build() =>
        new Page
        {
            Title = Host.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Host.Name,
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordAction),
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
                                new Text(MobileLangResources.Get(MobileLangResourceKind.AccessPasswordIntro)) { Class = "mob-card-muted" },
                                new TextField
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordLabel),
                                    Placeholder = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordHint),
                                    Value = _password,
                                    ValueChanged = v =>
                                    {
                                        _password = v;
                                        _error = null;
                                        if (IsMounted) Invalidate();
                                    },
                                    ErrorText = _error,
                                    OnSubmit = _ => Submit(),
                                },
                                new MobileButton
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordSubmit),
                                    Variant = MobileButtonVariant.Filled,
                                    FullWidth = true,
                                    Class = "mob-btn-stretch",
                                    OnClick = _ => Submit(),
                                },
                                new MobileButton
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordUsePairing),
                                    Variant = MobileButtonVariant.Plain,
                                    FullWidth = true,
                                    Class = "mob-btn-stretch",
                                    OnClick = _ => Navigator?.ShowPairing(Host),
                                },
                            ],
                        },
                    ],
                },
            ],
        };

    private void Submit()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var outcome = workspace.AccessWithPasswordAsync(Host, _password).GetAwaiter().GetResult();
        if (outcome == AccessOutcome.Succeeded)
        {
            Navigator?.Back();
            Navigator?.ShowHost(Host);
            return;
        }

        _error = outcome switch
        {
            AccessOutcome.NotAPassword => MobileLangResources.Get(MobileLangResourceKind.AccessPasswordInvalid),
            AccessOutcome.HostOffline => MobileLangResources.Get(MobileLangResourceKind.AccessPasswordUnreachable),
            _ => MobileLangResources.Get(MobileLangResourceKind.AccessPasswordWrong),
        };
        if (IsMounted) Invalidate();
    }
}
