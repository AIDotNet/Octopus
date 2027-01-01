using System.Globalization;
using AwA.Arc;
using AwAUI.Svg;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Fleet;
using K = Octopus.App.Localization.AppLangResourceKind;

namespace Octopus.App.Fleet;

/// <summary>Words and symbols the parts of the page share.</summary>
internal static class FleetText
{
    public static SvgDocument Hive { get; } = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round">
          <path d="M12 1l5 3v6l-5 3-5-3V4zM7 10l-5 3v6l5 3 5-3v-6m5-3 5 3v6l-5 3-5-3"/>
        </svg>
        """);

    public static SvgDocument Machine(FleetDevice device) => device switch
    {
        { Kind: AwDeviceKind.Cloud } => ArcIcons.Cloud,
        { IsLocal: true } => ArcIcons.Laptop,
        { IsSsh: true } or { Os: "linux" } => ArcIcons.Server,
        { Os: "macos" } => ArcIcons.Laptop,
        _ => ArcIcons.Monitor,
    };

    public static string HiveStatus(FleetHive hive, FleetDevice device) => hive.Status switch
    {
        FleetTaskState.Running => F(K.FleetHiveRunning, hive.Count),
        FleetTaskState.Failed => F(K.FleetHiveFailed, hive.Count),
        { } status => $"{hive.Count} {State(status)}",
        _ => T(device.IsOnline ? K.FleetIdle : K.FleetNotConnected),
    };

    public static SvgDocument Fleet { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="9" y="3" width="6" height="5" rx="1"/><rect x="2" y="16" width="6" height="5" rx="1"/><rect x="16" y="16" width="6" height="5" rx="1"/><path d="M12 8v4M5 16v-4h14v4"/></svg>""");

    public static string T(K kind) => AppLangResources.Get(kind);

    public static string F(K kind, params object[] values) => AppLangResources.Format(kind, values);

    public static string Number(double value) => value.ToString("0", CultureInfo.InvariantCulture);

    public static string Elapsed(TimeSpan time) => time switch
    {
        { TotalSeconds: < 60 } => FormattableString.Invariant($"{Math.Max(0, (int)time.TotalSeconds)}s"),
        { TotalMinutes: < 60 } => FormattableString.Invariant($"{(int)time.TotalMinutes}m {time.Seconds:00}s"),
        // The seconds of a long turn only distract.
        _ => FormattableString.Invariant($"{(int)time.TotalHours}h {time.Minutes:00}m"),
    };

    public static string State(FleetTaskState state) => T(state switch
    {
        FleetTaskState.NeedsApproval => K.FleetStateNeedsApproval,
        FleetTaskState.Failed => K.FleetStateFailed,
        FleetTaskState.ToFetch => K.FleetStateToFetch,
        FleetTaskState.ToMerge => K.FleetStateToMerge,
        FleetTaskState.Fetching => K.FleetStateFetching,
        FleetTaskState.Running => K.FleetStateRunning,
        FleetTaskState.Finished => K.FleetStateFinished,
        _ => K.FleetStateDone,
    });

    public static SvgDocument Icon(FleetTaskState state) => state switch
    {
        FleetTaskState.NeedsApproval => ArcIcons.Pause,
        FleetTaskState.Failed => ArcIcons.X,
        FleetTaskState.ToFetch => ArcIcons.Download,
        FleetTaskState.ToMerge => ArcIcons.GitBranch,
        FleetTaskState.Running or FleetTaskState.Fetching => ArcIcons.LoaderCircle,
        FleetTaskState.Finished => ArcIcons.Check,
        _ => ArcIcons.Trash2,
    };

    /// <summary>The state's color, as the end of a class name.</summary>
    public static string Tone(FleetTaskState state) => state switch
    {
        FleetTaskState.NeedsApproval => "ask",
        FleetTaskState.Failed => "bad",
        FleetTaskState.ToFetch or FleetTaskState.ToMerge => "ok",
        FleetTaskState.Fetching or FleetTaskState.Running => "run",
        _ => "idle",
    };

    /// <summary>The one thing to do next; null while there is nothing to do.</summary>
    public static string? Action(FleetTaskState state) => state switch
    {
        FleetTaskState.NeedsApproval => T(K.FleetActionView),
        FleetTaskState.Failed => T(K.FleetActionHandle),
        FleetTaskState.ToFetch => T(K.FleetActionFetch),
        FleetTaskState.ToMerge => T(K.FleetActionReview),
        FleetTaskState.Done => T(K.FleetActionClean),
        FleetTaskState.Finished => T(K.FleetActionDismiss),
        _ => null,
    };

    public static string Zone(FleetZone zone) => T(zone switch
    {
        FleetZone.Production => K.FleetZoneProduction,
        FleetZone.Lab => K.FleetZoneLab,
        _ => K.FleetZoneStandard,
    });

    public static string ZoneRule(FleetZone zone) => T(zone switch
    {
        FleetZone.Production => K.FleetZoneProductionRule,
        FleetZone.Lab => K.FleetZoneLabRule,
        _ => K.FleetZoneStandardRule,
    });

    public static string ZoneName(FleetZoneConfig? zone)
    {
        if (zone is null) return T(K.FleetZoneStandard);
        if (zone.Name is { Length: > 0 } custom) return custom;
        return zone.Id switch
        {
            FleetDeviceState.ProductionZone => T(K.FleetZoneProduction),
            FleetDeviceState.LabZone => T(K.FleetZoneLab),
            _ => zone.Id,
        };
    }

    public static string ZoneShortRule(FleetZoneConfig zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (zone.Description is { Length: > 0 } desc) return desc;
        var policy = zone.EffectivePolicy();
        if (policy.DispatchPaused) return T(K.FleetZonePausedShort);
        if (zone.Id == FleetDeviceState.ProductionZone && policy == FleetZonePolicy.Production) return T(K.FleetZoneProductionShort);
        if (zone.Id == FleetDeviceState.LabZone && policy == FleetZonePolicy.Lab) return T(K.FleetZoneLabShort);

        List<string> parts = [];
        if (policy.IsReadOnly) parts.Add(T(K.FleetZoneReadOnlyShort));
        else if (policy.PermissionOverride == PermissionModes.Full) parts.Add(T(K.FleetZoneLabShort));
        else if (policy.PermissionOverride == PermissionModes.AcceptEdits) parts.Add(T(K.FleetPermissionEdits));
        else if (policy.PermissionOverride == PermissionModes.Default) parts.Add(T(K.FleetPermissionAsk));

        if (policy.RequireConfirmation) parts.Add(T(K.FleetZoneProductionShort));
        if (!policy.AllowAgentDelegate) parts.Add(T(K.FleetZoneNoAgentsShort));

        return parts.Count > 0 ? string.Join(" · ", parts) : T(K.FleetZoneGroupShort);
    }

    public static string ZoneLongRule(FleetZoneConfig? zone)
    {
        if (zone is null) return T(K.FleetZoneStandardRule);
        var policy = zone.EffectivePolicy();
        if (zone.Id == FleetDeviceState.ProductionZone && policy == FleetZonePolicy.Production) return T(K.FleetZoneProductionRule);
        if (zone.Id == FleetDeviceState.LabZone && policy == FleetZonePolicy.Lab) return T(K.FleetZoneLabRule);
        return ZoneShortRule(zone);
    }

    public static string PresetName(string preset) => T(preset switch
    {
        FleetZonePreset.Lab => K.FleetZoneLab,
        FleetZonePreset.Production => K.FleetZoneProduction,
        FleetZonePreset.ReadOnly => K.FleetZonePresetReadOnly,
        FleetZonePreset.Maintenance => K.FleetZonePresetMaintenance,
        _ => K.FleetZonePresetGroup,
    });

    public static SvgDocument ZoneIcon(FleetZoneConfig zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return ZoneIconByKey(zone.Icon) ?? (zone.EffectivePolicy() switch
        {
            { DispatchPaused: true } => ArcIcons.Pause,
            { RequireConfirmation: true } => ArcIcons.ShieldCheck,
            { PermissionOverride: PermissionModes.Full } => ArcIcons.Zap,
            { PermissionOverride: PermissionModes.Plan } => ArcIcons.Eye,
            _ => ArcIcons.Layers,
        });
    }

    public static SvgDocument? ZoneIconByKey(string? key) => key switch
    {
        FleetZoneIcons.Zap => ArcIcons.Zap,
        FleetZoneIcons.Shield => ArcIcons.ShieldCheck,
        FleetZoneIcons.Eye => ArcIcons.Eye,
        FleetZoneIcons.Pause => ArcIcons.Pause,
        FleetZoneIcons.Folder => ArcIcons.Folder,
        FleetZoneIcons.Server => ArcIcons.Server,
        FleetZoneIcons.Cloud => ArcIcons.Cloud,
        FleetZoneIcons.Cpu => ArcIcons.Cpu,
        FleetZoneIcons.Wrench => ArcIcons.Wrench,
        FleetZoneIcons.Sparkles => ArcIcons.Sparkles,
        _ => null,
    };

    /// <summary>The line under a machine's name: how it is connected, how far away it is and how busy.</summary>
    public static string Subtitle(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        string?[] parts =
        [
            device.IsLocal ? null : device.IsSsh ? "SSH" : device.StatusText,
            device.RttMs is { } rtt ? $"{rtt.ToString(CultureInfo.InvariantCulture)} ms" : null,
            device.Cpu is { } cpu ? $"CPU {Number(cpu)}%" : null,
        ];
        var text = string.Join(" · ", parts.Where(static p => !string.IsNullOrEmpty(p)));
        return text.Length > 0 ? text : T(device.IsOnline ? K.FleetOnline : K.FleetOffline);
    }

    public static IReadOnlyList<SelectOption> Permissions() =>
    [
        new(PermissionModes.Default, T(K.FleetPermissionAsk)),
        new(PermissionModes.AcceptEdits, T(K.FleetPermissionEdits)),
        new(PermissionModes.Full, T(K.FleetPermissionFull)),
    ];

    public static IReadOnlyList<SelectOption> ZonePermissionOverrides() =>
    [
        new("", T(K.FleetZonePermInherit)),
        new(PermissionModes.Full, T(K.FleetPermissionFull)),
        new(PermissionModes.AcceptEdits, T(K.FleetPermissionEdits)),
        new(PermissionModes.Default, T(K.FleetPermissionAsk)),
        new(PermissionModes.Plan, T(K.FleetZonePermPlan)),
    ];
}
