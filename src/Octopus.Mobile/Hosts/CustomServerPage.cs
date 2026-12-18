using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>Self-hosted Octopus relay server setup page.</summary>
public sealed class CustomServerPage : Component
{
    private string _serverUrl = "https://octoterm.si";
    private string _accessKey = string.Empty;

    public string? InitialLink { get; set; }
    public IAccountSession? Account { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        if (!string.IsNullOrWhiteSpace(InitialLink))
        {
            _serverUrl = InitialLink;
        }
        else if (Account?.Server is { Length: > 0 } existing)
        {
            _serverUrl = existing;
        }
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
            Title = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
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
                                new Text(MobileLangResources.Get(MobileLangResourceKind.SignInServerHint)) { Class = "mob-card-muted" },
                                new TextField
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
                                    Value = _serverUrl,
                                    ValueChanged = v =>
                                    {
                                        _serverUrl = v;
                                        if (IsMounted) Invalidate();
                                    },
                                    Clearable = true,
                                },
                                new TextField
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.SignInAccessKey),
                                    Placeholder = MobileLangResources.Get(MobileLangResourceKind.SignInAccessKeyPlaceholder),
                                    Value = _accessKey,
                                    ValueChanged = v =>
                                    {
                                        _accessKey = v;
                                        if (IsMounted) Invalidate();
                                    },
                                },
                                new MobileButton
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.SignInStart),
                                    Variant = MobileButtonVariant.Filled,
                                    FullWidth = true,
                                    Class = "mob-btn-stretch",
                                    OnClick = ev =>
                                    {
                                        var account = Account ?? MobileHost.Account;
                                        _ = account.SignInAsync(_serverUrl);
                                        Navigator?.ShowFirst();
                                    },
                                },
                            ],
                        },
                    ],
                },
            ],
        };
}
