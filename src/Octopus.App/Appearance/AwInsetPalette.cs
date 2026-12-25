namespace Octopus.App.Appearance;

/// <summary>
/// Colors of the inset layout: a darker window than Arc's defaults, so that the sidebar can do without borders and the
/// workspace card stands out against it. Used only while no plugin theme brings its own colors.
/// </summary>
internal static class AwInsetPalette
{
    private sealed record Colors(
        string Shell,
        string Card,
        string Raised,
        string Popup,
        string Muted,
        string Line,
        string Border,
        string BorderStrong,
        string Foreground,
        string Secondary,
        string Tertiary,
        string Hover,
        string Selected);

    private static readonly Colors Dark = new(
        Shell: "#050506",
        Card: "#0E0E0F",
        Raised: "#161617",
        Popup: "#19191B",
        Muted: "#131314",
        Line: "#212123",
        Border: "#2D2D30",
        BorderStrong: "#48484C",
        Foreground: "#F2F2F2",
        Secondary: "#B6B6BA",
        Tertiary: "#85858B",
        Hover: "rgba(255, 255, 255, 0.055)",
        Selected: "#19191B");

    private static readonly Colors Light = new(
        Shell: "#F2F2F4",
        Card: "#FFFFFF",
        Raised: "#F7F7F8",
        Popup: "#FFFFFF",
        Muted: "#F4F4F6",
        Line: "#E8E8EB",
        Border: "#DCDCE0",
        BorderStrong: "#C0C0C6",
        Foreground: "#0F0F11",
        Secondary: "#55555B",
        Tertiary: "#74747B",
        Hover: "rgba(15, 15, 20, 0.05)",
        Selected: "#FFFFFF");

    private static readonly Dictionary<string, string> DarkVariables = Build(Dark);
    private static readonly Dictionary<string, string> LightVariables = Build(Light);

    /// <summary>The CSS custom properties the inset layout replaces, by name.</summary>
    public static IReadOnlyDictionary<string, string> Variables(bool isDark) => isDark ? DarkVariables : LightVariables;

    private static Dictionary<string, string> Build(Colors c) => new(StringComparer.Ordinal)
    {
        ["--arc-background"] = c.Card,
        ["--arc-surface"] = c.Raised,
        ["--arc-surface-raised"] = c.Popup,
        ["--arc-surface-muted"] = c.Muted,
        ["--arc-foreground"] = c.Foreground,
        ["--arc-text-secondary"] = c.Secondary,
        ["--arc-text-muted"] = c.Tertiary,
        ["--arc-border"] = c.Border,
        ["--arc-border-subtle"] = c.Line,
        ["--arc-border-strong"] = c.BorderStrong,
        ["--octopus-theme-window-background"] = c.Shell,
        ["--octopus-theme-activity-bar-background"] = c.Shell,
        ["--octopus-theme-activity-bar-border"] = c.Line,
        ["--octopus-theme-side-bar-background"] = c.Shell,
        ["--octopus-theme-side-bar-border"] = c.Line,
        ["--octopus-theme-side-bar-foreground"] = c.Foreground,
        ["--octopus-theme-panel-background"] = c.Card,
        ["--octopus-theme-panel-border"] = c.Line,
        ["--octopus-theme-workspace-background"] = c.Card,
        ["--octopus-theme-workspace-border"] = c.Line,
        ["--octopus-theme-tab-active-background"] = c.Raised,
        ["--octopus-theme-tab-active-border"] = c.Border,
        ["--octopus-theme-tab-hover-background"] = c.Hover,
        ["--octopus-theme-tab-inactive-foreground"] = c.Tertiary,
        ["--octopus-theme-list-hover-background"] = c.Hover,
        ["--octopus-theme-list-active-background"] = c.Selected,
        ["--octopus-theme-list-active-foreground"] = c.Foreground,
        ["--octopus-theme-status-bar-background"] = c.Shell,
        ["--octopus-theme-status-bar-foreground"] = c.Secondary,
        ["--octopus-theme-status-bar-muted-foreground"] = c.Tertiary,
        ["--octopus-theme-status-bar-hover-foreground"] = c.Foreground,
        ["--octopus-theme-status-bar-hover-background"] = c.Hover,
        ["--octopus-theme-status-bar-border"] = c.Line,
        ["--octopus-theme-splitter-background"] = c.Shell,
        ["--octopus-theme-composer-background"] = c.Muted,
        ["--octopus-theme-composer-border"] = c.Border,
        ["--octopus-theme-capsule-background"] = c.Raised,
        ["--octopus-theme-capsule-border"] = c.Border,
        ["--octopus-theme-input-background"] = c.Raised,
        ["--octopus-theme-input-border"] = c.Border,
        ["--octopus-theme-tooltip-background"] = c.Popup,
        ["--octopus-theme-tooltip-border"] = c.Border,
        ["--octopus-theme-settings-background"] = c.Card,
        ["--octopus-theme-settings-side-bar-background"] = c.Shell,
        ["--octopus-theme-scrollbar-thumb"] = c.Foreground + "3D",
        ["--octopus-theme-scrollbar-track"] = "transparent",
    };
}
