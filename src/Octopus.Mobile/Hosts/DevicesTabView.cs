using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Tab 2 (Devices): paired online/offline computers, unpaired account hosts (pairing / access password),
/// swipeable row quick actions (reconnect / mute), and Add Host entry.
/// </summary>
public sealed class DevicesTabView : Component
{
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }

    protected override void OnMount()
    {
        Workspace?.Changed += OnWorkspaceChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnWorkspaceChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnWorkspaceChanged() { if (IsMounted) Invalidate(); }

    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var children = new List<Node>();

        var online = workspace.Hosts.Where(static h => h.IsPaired && h.IsOnline).ToList();
        var offline = workspace.Hosts.Where(static h => h.IsPaired && !h.IsOnline).ToList();
        var unpaired = workspace.Hosts.Where(static h => !h.IsPaired).ToList();

        if (online.Count > 0)
        {
            var rows = new List<Node>();
            foreach (var host in online)
            {
                rows.Add(BuildPairedHostRow(workspace, host));
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.HostsOnline),
                Inset = true,
                Children = [.. rows],
            });
        }

        if (offline.Count > 0)
        {
            var rows = new List<Node>();
            foreach (var host in offline)
            {
                rows.Add(BuildPairedHostRow(workspace, host));
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.HostsOffline),
                Inset = true,
                Children = [.. rows],
            });
        }

        if (unpaired.Count > 0)
        {
            var rows = new List<Node>();
            foreach (var host in unpaired)
            {
                var captured = host;
                var actionText = captured.AcceptsPassword
                    ? MobileLangResources.Get(MobileLangResourceKind.AccessPasswordAction)
                    : MobileLangResources.Get(MobileLangResourceKind.Pair);
                rows.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = captured.Platform ?? MobileLangResources.Get(MobileLangResourceKind.HostsNotPaired),
                    Icon = ArcIcons.Laptop,
                    Trailing = new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(actionText)] },
                    ShowChevron = true,
                    OnClick = ev =>
                    {
                        if (captured.AcceptsPassword)
                        {
                            Navigator?.ShowAccessPassword(captured);
                        }
                        else
                        {
                            Navigator?.ShowPairing(captured);
                        }
                    },
                });
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.HostsNotPaired),
                Inset = true,
                Children = [.. rows],
            });
        }

        children.Add(new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.AddHost),
            Icon = ArcIcons.Plus,
            Variant = MobileButtonVariant.Tinted,
            FullWidth = true,
            Class = "mob-btn-stretch",
            OnClick = _ => Navigator?.ShowAddHost(),
        });

        var root = new Div { Class = "mob-body", Children = [.. children] };
        root.Attributes["data-testid"] = "devices-tab-view";
        return root;
    }

    private Node BuildPairedHostRow(IRemoteWorkspace workspace, RemoteHost host)
    {
        var linkText = host.Link switch
        {
            HostLink.Lan => MobileLangResources.Get(MobileLangResourceKind.LinkLan),
            HostLink.Relay => MobileLangResources.Get(MobileLangResourceKind.LinkRelay),
            _ => MobileLangResources.Get(MobileLangResourceKind.LinkOffline),
        };
        var pillClass = host.IsOnline ? "mob-pill mob-pill-success" : "mob-pill";
        var muted = MobilePreferences.Current.IsHostNotificationMuted(host.Id);

        return new SwipeableRow
        {
            TrailingActions =
            [
                new SwipeRowAction(
                    Label: muted ? "Unmute" : "Mute",
                    Icon: muted ? ArcIcons.Bell : ArcIcons.BellOff,
                    OnInvoke: () =>
                    {
                        MobilePreferences.Current.SetHostNotificationMuted(host.Id, !muted);
                        if (IsMounted) Invalidate();
                    }),
                new SwipeRowAction(
                    Label: MobileLangResources.Get(MobileLangResourceKind.Refresh),
                    Icon: ArcIcons.RefreshCw,
                    Primary: true,
                    OnInvoke: () => _ = workspace.RefreshAsync()),
            ],
            Children =
            [
                new ListItem
                {
                    Title = host.Name,
                    Description = $"{host.Projects.Count} projects · {host.Platform ?? "Desktop"}",
                    Icon = host.IsCloud ? ArcIcons.Cloud : ArcIcons.Monitor,
                    Trailing = new Span { Class = pillClass, Children = [new Text(linkText)] },
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowHost(host),
                },
            ],
        };
    }
}
