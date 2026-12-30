using System.Numerics;
using AwA.Arc;
using Octopus.Core.Fleet;
using K = Octopus.App.Localization.AppLangResourceKind;

namespace Octopus.App.Fleet;

/// <summary>Context menus for zones and empty canvas areas.</summary>
public static class FleetZoneMenu
{
    public static IReadOnlyList<ArcMenuItem> ForZone(FleetWorkbenchState state, FleetZoneConfig zone)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(zone);
        var id = zone.Id;
        var devices = state.DevicesInZone(id);
        var offlineCount = devices.Count(static d => d.HostId is not null && d.Status == Sidebar.AwDeviceConnectionStatus.Offline);
        var items = new List<ArcMenuItem>
        {
            new("fleet-zone-menu-edit", FleetText.T(K.FleetZoneMenuEdit), Icon: ArcIcons.SlidersHorizontal, OnClick: () => state.OpenZone(id)),
            new("fleet-zone-menu-devices", FleetText.F(K.FleetZoneMenuDevices, devices.Count), Icon: ArcIcons.Server, OnClick: () => state.OpenZone(id, FleetZoneTab.Devices)),
            ArcMenuItem.Separator("fleet-zone-menu-sep-view"),
            new(
                "fleet-zone-menu-collapse",
                FleetText.T(zone.IsCollapsed ? K.FleetZoneExpand : K.FleetZoneCollapse),
                Icon: zone.IsCollapsed ? ArcIcons.Maximize2 : ArcIcons.Minimize2,
                OnClick: () => state.ToggleZoneCollapsed(id)),
            new(
                "fleet-zone-menu-lock",
                FleetText.T(zone.IsLocked ? K.FleetZoneUnlock : K.FleetZoneLock),
                Icon: zone.IsLocked ? ArcIcons.LockOpen : ArcIcons.Lock,
                OnClick: () => state.ToggleZoneLocked(id)),
            new(
                "fleet-zone-menu-tidy",
                FleetText.T(K.FleetZoneTidy),
                Icon: ArcIcons.LayoutGrid,
                IsEnabled: !zone.IsCollapsed,
                OnClick: () => state.TidyZone(id)),
            new(
                "fleet-zone-menu-fit",
                FleetText.T(K.FleetZoneFitSize),
                Icon: ArcIcons.Shrink,
                IsEnabled: zone.Width is not null || zone.Height is not null,
                OnClick: () => state.FitZoneSize(id)),
            ArcMenuItem.Separator("fleet-zone-menu-sep-policy"),
            new(
                "fleet-zone-menu-pause",
                FleetText.T(zone.DispatchPaused ? K.FleetZoneResumeDispatch : K.FleetZonePauseDispatch),
                Icon: zone.DispatchPaused ? ArcIcons.Play : ArcIcons.Pause,
                OnClick: () => state.UpdateZone(id, z => z.DispatchPaused = !z.DispatchPaused)),
        };

        if (offlineCount > 0)
        {
            items.Add(new(
                "fleet-zone-menu-reconnect",
                FleetText.F(K.FleetZoneBatchReconnect, offlineCount),
                Icon: ArcIcons.RefreshCw,
                OnClick: () => _ = state.ReconnectZoneAsync(id)));
        }

        items.Add(ArcMenuItem.Separator("fleet-zone-menu-sep-manage"));
        items.Add(new("fleet-zone-menu-duplicate", FleetText.T(K.FleetZoneDuplicate), Icon: ArcIcons.Copy, OnClick: () => _ = state.DuplicateZone(id)));
        items.Add(new("fleet-zone-menu-hide", FleetText.T(K.FleetZoneHide), Icon: ArcIcons.EyeOff, OnClick: () => state.ToggleZoneHidden(id)));
        items.Add(new("fleet-zone-menu-delete", FleetText.T(K.FleetZoneDelete), Icon: ArcIcons.Trash2, Danger: true, OnClick: () => state.DeleteZone(id)));
        return items;
    }

    public static IReadOnlyList<ArcMenuItem> ForCanvas(FleetWorkbenchState state, Vector2 scenePoint)
    {
        ArgumentNullException.ThrowIfNull(state);
        return
        [
            new(
                "fleet-canvas-new-group",
                FleetText.F(K.FleetZoneNewHerePreset, FleetText.PresetName(FleetZonePreset.Standard)),
                Icon: ArcIcons.Folder,
                OnClick: () => _ = state.CreateZone(FleetZonePreset.Standard, x: scenePoint.X, y: scenePoint.Y)),
            new(
                "fleet-canvas-new-lab",
                FleetText.F(K.FleetZoneNewHerePreset, FleetText.PresetName(FleetZonePreset.Lab)),
                Icon: ArcIcons.Zap,
                OnClick: () => _ = state.CreateZone(FleetZonePreset.Lab, x: scenePoint.X, y: scenePoint.Y)),
            new(
                "fleet-canvas-new-prod",
                FleetText.F(K.FleetZoneNewHerePreset, FleetText.PresetName(FleetZonePreset.Production)),
                Icon: ArcIcons.ShieldCheck,
                OnClick: () => _ = state.CreateZone(FleetZonePreset.Production, x: scenePoint.X, y: scenePoint.Y)),
            new(
                "fleet-canvas-new-readonly",
                FleetText.F(K.FleetZoneNewHerePreset, FleetText.PresetName(FleetZonePreset.ReadOnly)),
                Icon: ArcIcons.Eye,
                OnClick: () => _ = state.CreateZone(FleetZonePreset.ReadOnly, x: scenePoint.X, y: scenePoint.Y)),
            new(
                "fleet-canvas-new-maint",
                FleetText.F(K.FleetZoneNewHerePreset, FleetText.PresetName(FleetZonePreset.Maintenance)),
                Icon: ArcIcons.Pause,
                OnClick: () => _ = state.CreateZone(FleetZonePreset.Maintenance, x: scenePoint.X, y: scenePoint.Y)),
            ArcMenuItem.Separator("fleet-canvas-sep"),
            new("fleet-canvas-manage-zones", FleetText.T(K.FleetZonesManage), Icon: ArcIcons.Layers, OnClick: () => state.OpenZoneList()),
            new("fleet-canvas-tidy", FleetText.T(K.FleetTidy), Icon: ArcIcons.LayoutGrid, OnClick: () => state.Tidy()),
        ];
    }
}
