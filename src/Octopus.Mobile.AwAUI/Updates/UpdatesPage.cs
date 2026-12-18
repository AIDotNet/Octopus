using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Updates;

/// <summary>In-app update check, release notes viewer, download, and defer page.</summary>
public sealed class UpdatesPage : Component
{
    public MobileUpdater? Updater { get; set; }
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
        var updater = Updater ?? MobileHost.Updater;
        var stateLabel = updater.State switch
        {
            MobileUpdateState.Checking => MobileLangResources.Get(MobileLangResourceKind.UpdateChecking),
            MobileUpdateState.UpToDate => MobileLangResources.Get(MobileLangResourceKind.UpdateUpToDate),
            MobileUpdateState.Available => $"{MobileLangResources.Get(MobileLangResourceKind.UpdateAvailable)} {updater.AvailableVersion}",
            MobileUpdateState.Downloading => MobileLangResources.Get(MobileLangResourceKind.UpdateDownloading),
            MobileUpdateState.Ready => MobileLangResources.Get(MobileLangResourceKind.UpdateReady),
            MobileUpdateState.Failed => updater.ErrorMessage ?? MobileLangResources.Get(MobileLangResourceKind.UpdateFailedNetwork),
            _ => $"v{updater.InstalledVersion}",
        };

        var cardChildren = new List<Node>
        {
            new Text($"{MobileLangResources.Get(MobileLangResourceKind.UpdateCurrent)}: v{updater.InstalledVersion}") { Class = "mob-card-title" },
            new Text(stateLabel) { Class = "mob-card-muted" },
        };

        if (!string.IsNullOrWhiteSpace(updater.ReleaseNotes))
        {
            cardChildren.Add(MobileMarkdownRenderer.Build(updater.ReleaseNotes));
        }

        if (updater.State == MobileUpdateState.Available)
        {
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.UpdateActionDownload),
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = ev =>
                {
                    _ = updater.DownloadAndInstallAsync();
                    if (IsMounted) Invalidate();
                },
            });
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer3Days),
                Variant = MobileButtonVariant.Tinted,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = ev =>
                {
                    updater.Defer(3);
                    if (IsMounted) Invalidate();
                },
            });
        }
        else
        {
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.Refresh),
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = ev =>
                {
                    updater.CheckNowAsync().GetAwaiter().GetResult();
                    if (IsMounted) Invalidate();
                },
            });
        }

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.UpdateRowTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.UpdateRowTitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [new Div { Class = "mob-card", Children = [.. cardChildren] }] }],
        };
    }
}
