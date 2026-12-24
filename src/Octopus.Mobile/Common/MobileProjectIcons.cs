using AwA.Arc;
using AwAUI.Svg;

using Octopus.App.Common.Icons;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Common;

/// <summary>
/// Resolves a remote project's real desktop appearance (custom picture thumbnail, built-in pixel icon, Lucide vector
/// icon, or colored initial letter) for mobile badges.
/// </summary>
public static class MobileProjectIcons
{
    private static readonly string[] FallbackPalette =
    [
        "#5B8DEF", "#C2783E", "#3FA796", "#B5609E", "#7A8B45", "#D97757", "#6E7BD9", "#2F9E7E",
    ];

    /// <summary>Every Lucide icon offered by the desktop project appearance picker, by the name the host sends.</summary>
    public static IReadOnlyDictionary<string, SvgDocument> Offered { get; } = new Dictionary<string, SvgDocument>(StringComparer.Ordinal)
    {
        ["Code"] = ArcIcons.Code,
        ["Terminal"] = ArcIcons.Terminal,
        ["Globe"] = ArcIcons.Globe,
        ["Server"] = ArcIcons.Server,
        ["Database"] = ArcIcons.Database,
        ["Cloud"] = ArcIcons.Cloud,
        ["Smartphone"] = ArcIcons.Smartphone,
        ["Monitor"] = ArcIcons.Monitor,
        ["Laptop"] = ArcIcons.Laptop,
        ["Cpu"] = ArcIcons.Cpu,
        ["Bot"] = LucideGlyphs.Bot,
        ["Brain"] = ArcIcons.Brain,
        ["Sparkles"] = ArcIcons.Sparkles,
        ["Rocket"] = LucideGlyphs.Rocket,
        ["Zap"] = ArcIcons.Zap,
        ["Flame"] = LucideGlyphs.Flame,
        ["Star"] = ArcIcons.Star,
        ["Heart"] = ArcIcons.Heart,
        ["Gamepad2"] = LucideGlyphs.Gamepad2,
        ["Music"] = ArcIcons.Music,
        ["Camera"] = ArcIcons.Camera,
        ["BookOpen"] = ArcIcons.BookOpen,
        ["FileText"] = ArcIcons.FileText,
        ["Package"] = ArcIcons.Package,
        ["Puzzle"] = LucideGlyphs.Puzzle,
        ["Wrench"] = ArcIcons.Wrench,
        ["FlaskConical"] = LucideGlyphs.FlaskConical,
        ["Shield"] = ArcIcons.Shield,
        ["Leaf"] = LucideGlyphs.Leaf,
    };

    /// <summary>The icon of a desktop Lucide name (e.g. "Rocket"); null for pixel icons, empty and unknown names.</summary>
    public static SvgDocument? ParseLucide(string? name) =>
        !string.IsNullOrWhiteSpace(name) && Offered.TryGetValue(name, out var icon) ? icon : null;

    /// <summary>Parses a built-in desktop pixel icon reference ("pixel:t-rex"); returns null for anything else.</summary>
    public static PixelIcon? ParsePixel(string? name) => PixelIcons.Parse(name);

    /// <summary>First visible character (surrogate-pair safe) for the fallback letter badge.</summary>
    public static string InitialOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "P";
        var trimmed = name.Trim();
        return char.ConvertFromUtf32(char.ConvertToUtf32(trimmed, 0)).ToUpperInvariant();
    }

    /// <summary>The badge fill: transparent when showing a custom picture, otherwise the project's color or stable fallback.</summary>
    public static UiBrush BrushOf(RemoteProject project)
    {
        if (project.ImageBitmap is not null) return UiBrush.Transparent;
        if (!string.IsNullOrWhiteSpace(project.Color) && UiColor.TryParse(project.Color, out var parsed))
        {
            return UiBrush.FromColor(parsed);
        }
        var key = !string.IsNullOrWhiteSpace(project.Id) ? project.Id : project.Name;
        var hash = 17;
        foreach (var ch in key) hash = unchecked(hash * 31 + ch);
        var hex = FallbackPalette[(int)((uint)hash % (uint)FallbackPalette.Length)];
        return UiBrush.FromColor(UiColor.Parse(hex));
    }
}
