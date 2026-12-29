using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using K = Octopus.App.Localization.AppLangResourceKind;

namespace Octopus.App.Fleet;

/// <summary>Inspects a device on the fleet canvas without changing the current project's execution target.</summary>
public sealed class AwFleetSidebarView : Component
{
    private string _query = "";

    public FleetWorkbenchState? State { get; set; }

    public AwWindowChromeController? Chrome { get; set; }

    protected override void OnMount() => State?.Changed += OnChanged;

    protected override void OnUnmount() => State?.Changed -= OnChanged;

    private void OnChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        if (State is not { } state) return new Fragment();

        var devices = new NodeList();
        var query = _query.Trim();
        foreach (var device in state.Snapshot.Devices)
        {
            var name = state.NameOf(device.Key);
            if (!name.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;

            var status = device.IsLocal ? AppLangResources.Get(K.FleetThisComputer) : device.StatusText;
            var icon = device.Kind switch
            {
                AwDeviceKind.Local => AwSidebarStyles.LaptopIcon,
                AwDeviceKind.Ssh => ArcIcons.Server,
                AwDeviceKind.Cloud => ArcIcons.Cloud,
                _ => ArcIcons.Monitor,
            };
            var selected = state.AnchorKey == device.Key;
            devices.Add(new Div
            {
                Key = device.Key,
                Class = selected ? "octopus-inset-row selected" : "octopus-inset-row",
                TabIndex = 0,
                Attributes =
                {
                    ["data-nav-device"] = device.Key,
                    ["role"] = "button",
                    ["aria-label"] = name + " · " + status,
                    ["aria-pressed"] = selected ? "true" : "false",
                    ["title"] = name + " · " + status,
                },
                OnClick = _ => state.OpenDevice(device.Key),
                OnKeyDown = e =>
                {
                    if (e.Key is "Enter" or " " or "Space")
                    {
                        e.PreventDefault();
                        e.StopPropagation();
                        state.OpenDevice(device.Key);
                    }
                },
                Children =
                [
                    new Svg(icon) { Class = "octopus-inset-page-icon" },
                    new Text(name) { Class = "octopus-inset-row-name" },
                    new Div { Class = device.IsOnline ? "octopus-status-dot online" : "octopus-status-dot offline" },
                    new Text(status) { Class = "octopus-nav-device-status" },
                ],
            });
        }
        if (devices.Count == 0)
        {
            devices.Add(new Text(AppLangResources.Get(K.ExplorerNoMatches)) { Class = "octopus-nav-empty" });
        }

        return new Div
        {
            Class = "octopus-inset-sidebar split",
            Attributes = { ["data-slot"] = "navigation-fleet-sidebar" },
            Children =
            [
                new AwWindowDragStrip
                {
                    Class = "octopus-inset-title-row",
                    Chrome = Chrome,
                    Children = [new Text(AppLangResources.Get(K.NavigationDevices)) { Class = "octopus-inset-title" }],
                },
                new Div
                {
                    Class = "octopus-inset-search",
                    Children =
                    [
                        new SearchField
                        {
                            Value = _query,
                            ValueChanged = text =>
                            {
                                _query = text;
                                Invalidate();
                            },
                            Placeholder = AppLangResources.Get(K.NavigationFilterDevices),
                            Class = "octopus-inset-search-field",
                        },
                    ],
                },
                new ScrollArea
                {
                    Class = "flex-1 min-h-0",
                    ShowFadeMask = false,
                    Children = [new Div { Class = "octopus-inset-pages", Children = devices }],
                },
            ],
        };
    }

    protected override bool PropsEqual(Component other) =>
        other is AwFleetSidebarView o && ReferenceEquals(o.State, State) && ReferenceEquals(o.Chrome, Chrome);

    protected override void AdoptProps(Component other)
    {
        var o = (AwFleetSidebarView)other;
        if (!ReferenceEquals(State, o.State))
        {
            State?.Changed -= OnChanged;
            State = o.State;
            State?.Changed += OnChanged;
        }
        Chrome = o.Chrome;
    }
}
