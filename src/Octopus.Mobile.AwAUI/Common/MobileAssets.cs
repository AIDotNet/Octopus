using System.Reflection;
using System.Text.Json;
using AwAUI.UI;

namespace Octopus.Mobile.Common;

/// <summary>
/// Loads shared embedded assets linked from <c>src/Octopus.App/Assets/</c>
/// (logo PNG, pixel icons, model icons, connector icons, and agent logos) without duplicating files.
/// </summary>
public static class MobileAssets
{
    private static readonly Assembly ResourceAssembly = typeof(MobileAssets).Assembly;

    private static readonly Lazy<IReadOnlyList<string>> AgentLogoIdsLazy = new(() =>
    {
        const string prefix = "Octopus.Mobile.Assets.AgentLogos.";
        const string suffix = ".json";
        return ResourceAssembly.GetManifestResourceNames()
            .Where(static n => n.StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(suffix, StringComparison.Ordinal))
            .Select(static n => n[prefix.Length..^suffix.Length])
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    });

    public static IReadOnlyList<string> AgentLogoIds => AgentLogoIdsLazy.Value;

    public static bool HasLogoPng => ResourceAssembly.GetManifestResourceInfo("Octopus.Mobile.Assets.logo.png") is not null;

    public static bool HasPixelIconsJson => ResourceAssembly.GetManifestResourceInfo("Octopus.Mobile.Assets.PixelIcons.pixel-icons.json") is not null;

    public static bool HasModelIconsJson => ResourceAssembly.GetManifestResourceInfo("Octopus.Mobile.Assets.ModelIcons.model-icons.json") is not null;

    public static bool HasConnectorIconsJson => ResourceAssembly.GetManifestResourceInfo("Octopus.Mobile.Assets.ConnectorIcons.connector-icons.json") is not null;

    public static Stream? OpenResource(string logicalName) => ResourceAssembly.GetManifestResourceStream(logicalName);

    public static int CountJsonArrayOrObjectEntries(string logicalName)
    {
        using var stream = OpenResource(logicalName);
        if (stream is null) return 0;
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.ValueKind switch
        {
            JsonValueKind.Array => doc.RootElement.GetArrayLength(),
            JsonValueKind.Object => doc.RootElement.EnumerateObject().Count(),
            _ => 0,
        };
    }

    public static Node BuildAgentBadge(string? agentId, string? agentName, string? fallbackColor = null, double size = 32)
    {
        var (color, letter) = ResolveAgentVisual(agentId, agentName, fallbackColor);
        var sizePx = $"{size:0}px";
        var fontPx = $"{Math.Max(11, size * 0.45):0}px";
        var tile = new Div
        {
            Class = "mob-avatar",
            Style = $"width: {sizePx}; height: {sizePx}; min-width: {sizePx}; background-color: {color}; font-size: {fontPx};",
            Children = [new Text(letter)],
        };
        tile.Attributes["data-agent-id"] = agentId ?? string.Empty;
        return tile;
    }

    public static (string Color, string Letter) ResolveAgentVisual(string? agentId, string? agentName, string? fallbackColor = null)
    {
        (string? Color, string? Letter) known = agentId?.ToLowerInvariant() switch
        {
            "claude" => ("#D97757", "C"),
            "codex" => ("#10A37F", "X"),
            "gemini" => ("#4285F4", "G"),
            "cursor" => ("#2563EB", "▲"),
            "copilot" => ("#8250DF", "P"),
            "qwen" => ("#615CED", "Q"),
            "agy" => ("#4F46E5", "A"),
            _ => (null, null),
        };
        if (known.Color is not null && known.Letter is not null)
        {
            return (known.Color, known.Letter);
        }

        var label = !string.IsNullOrWhiteSpace(agentName) ? agentName : agentId ?? "?";
        var letter = char.ToUpperInvariant(label.Trim()[0]).ToString();
        return (string.IsNullOrWhiteSpace(fallbackColor) ? "#5B5BD6" : fallbackColor, letter);
    }
}
