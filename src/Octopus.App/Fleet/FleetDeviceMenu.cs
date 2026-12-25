using AwA.Arc;
using Octopus.App.Sidebar;
using Octopus.Core.Fleet;
using K = Octopus.App.Localization.AppLangResourceKind;

namespace Octopus.App.Fleet;

/// <summary>What a right-click on a machine offers. Every machine has a menu; what does not apply to its kind is left out.</summary>
public static class FleetDeviceMenu
{
    public static IReadOnlyList<ArcMenuItem> Items(FleetWorkbenchState state, FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(device);
        var key = device.Key;
        var items = new List<ArcMenuItem>
        {
            new("fleet-menu-details", FleetText.T(K.FleetMenuDetails), Icon: ArcIcons.Info, OnClick: () => state.OpenDevice(key)),
        };
        if (device.IsLocal)
        {
            items.Add(new("fleet-menu-new-task", FleetText.T(K.FleetNewTask), Icon: ArcIcons.Plus, OnClick: () => state.OpenDispatch(key)));
        }
        else if (device.HostId is not null)
        {
            items.Add(new("fleet-menu-dispatch", FleetText.T(K.FleetDispatchHere), Icon: ArcIcons.Send, IsEnabled: device.IsOnline, OnClick: () => state.OpenDispatch(key)));
        }

        if (device.Projects.FirstOrDefault() is { } project)
        {
            items.Add(new("fleet-menu-terminal", FleetText.T(K.FleetOpenTerminal), Icon: ArcIcons.Terminal, IsEnabled: device.IsOnline, OnClick: () => _ = state.Host.OpenTerminalAsync(project.Id)));
        }

        // An SSH host has no agents of its own; the same tab tells how to put Octopus there.
        items.Add(new(
            "fleet-menu-install",
            FleetText.T(device.IsSsh ? K.FleetSshInstall : K.FleetInstallAgent),
            Icon: ArcIcons.Download,
            IsEnabled: device.IsOnline,
            OnClick: () => state.OpenDevice(key, FleetDeviceTab.Agents)));

        items.Add(ArcMenuItem.Separator("fleet-menu-sep-look"));
        items.Add(new("fleet-menu-rename", FleetText.T(K.FleetMenuRename), Icon: ArcIcons.Pencil, OnClick: () => _ = state.RenameAsync(key)));
        items.Add(new("fleet-menu-look", FleetText.T(K.FleetMenuLook), Icon: ArcIcons.Palette, OnClick: () => state.OpenDevice(key, FleetDeviceTab.Look)));

        if (!device.IsLocal)
        {
            AddRules(items, state, device);
        }

        items.Add(ArcMenuItem.Separator("fleet-menu-sep-manage"));
        if (device.HostId is not null)
        {
            items.Add(device.Status == AwDeviceConnectionStatus.Offline
                ? new("fleet-menu-connect", FleetText.T(K.FleetReconnect), Icon: ArcIcons.RefreshCw, OnClick: () => _ = state.ReconnectAsync(key))
                : new("fleet-menu-disconnect", FleetText.T(K.FleetMenuDisconnect), Icon: ArcIcons.Unlink, OnClick: () => _ = state.DisconnectAsync(key)));
        }

        items.Add(new(
            "fleet-menu-settings",
            FleetText.T(device.IsSsh ? K.FleetMenuSshSettings : K.FleetMenuSettings),
            Icon: ArcIcons.Settings,
            OnClick: () => state.Host.OpenDeviceSettings(device)));
        if (state.Host.CanRemoveDevice(device))
        {
            items.Add(new("fleet-menu-remove", FleetText.T(K.FleetMenuRemove), Icon: ArcIcons.Trash2, Danger: true, OnClick: () => _ = state.RemoveAsync(key)));
        }

        return items;
    }

    private static void AddRules(List<ArcMenuItem> items, FleetWorkbenchState state, FleetDevice device)
    {
        var key = device.Key;
        var currentZoneId = state.ZoneIdOf(key);
        items.Add(ArcMenuItem.Separator("fleet-menu-sep-rules"));
        foreach (var zone in state.Zones.Where(z => !string.Equals(z.Id, currentZoneId, StringComparison.Ordinal)))
        {
            var id = zone.Id;
            items.Add(new(
                $"fleet-menu-zone-{id}",
                FleetText.F(K.FleetMenuMoveToZone, FleetText.ZoneName(zone)),
                Icon: FleetText.ZoneIcon(zone),
                OnClick: () => state.SetDeviceZone(key, id)));
        }

        if (currentZoneId is not null)
        {
            items.Add(new(
                $"fleet-menu-zone-{FleetZone.Standard}",
                FleetText.F(K.FleetMenuLeaveZone, state.ZoneNameOf(currentZoneId)),
                Icon: ArcIcons.LogOut,
                OnClick: () => state.SetDeviceZone(key, null)));
        }

        if (device.HostId is not null)
        {
            items.Add(new(
                "fleet-menu-allow",
                FleetText.T(device.IsAllowed ? K.FleetMenuDisallowAgents : K.FleetAllowAgents),
                Icon: device.IsAllowed ? ArcIcons.Ban : ArcIcons.AtSign,
                OnClick: () => state.Host.SetDeviceAllowed(device, !device.IsAllowed)));
        }
    }
}
