using System.Text;
using System.Text.RegularExpressions;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

/// <summary>
/// Skills that come with Octopus. A person attaches one to a prompt as a tag; the agent gets the absolute path of its
/// SKILL.md in a reminder behind the text, which works for every agent, with or without a skill system of its own.
/// </summary>
public static partial class AwBuiltinSkills
{
    public const string FleetAssets = "octopus-fleet-assets";
    public const string Plugin = "octopus-plugin";

    private const string Opening = "<system-reminder>\nThe user selected the built-in skill \"";

    public static IReadOnlyList<string> All { get; } = [FleetAssets, Plugin];

    /// <summary>Where looks and rooms made with <see cref="FleetAssets"/> belong; set when the app starts.</summary>
    public static string? FleetAssetDirectory { get; set; }

    public static string Describe(string skill) => AppLangResources.Get(
        skill == FleetAssets ? AppLangResourceKind.SkillFleetAssetsDescription : AppLangResourceKind.SkillPluginDescription);

    /// <summary>The folder of a built-in skill, beside the executable or in the macOS bundle; null when it is missing.</summary>
    public static string? DirectoryOf(string skill)
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "BuiltinSkills", skill);
        if (Directory.Exists(beside))
        {
            return beside;
        }

        var bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "BuiltinSkills", skill));
        return Directory.Exists(bundle) ? bundle : null;
    }

    /// <summary>The prompt with a reminder for each skill. Skills whose files are missing are left out.</summary>
    public static string Attach(string text, IReadOnlyList<string>? skills)
    {
        if (skills is not { Count: > 0 })
        {
            return text;
        }

        var prompt = new StringBuilder(text);
        foreach (var skill in skills)
        {
            if (DirectoryOf(skill) is not { } folder)
            {
                continue;
            }

            _ = prompt.Append("\n\n").Append(Opening).Append(skill)
                .Append("\" for this message. Read this file first, then follow it:\n").Append(Path.Combine(folder, "SKILL.md"));
            if (skill == FleetAssets && FleetAssetDirectory is { Length: > 0 } assets)
            {
                _ = prompt.Append("\nSave the result as: ").Append(Path.Combine(assets, "<id>", "asset.json"));
            }

            _ = prompt.Append("\n</system-reminder>");
        }

        return prompt.ToString();
    }

    /// <summary>The skills named in a prompt made by <see cref="Attach"/>.</summary>
    public static IReadOnlyList<string> Read(string? prompt) =>
        prompt is null || !prompt.Contains(Opening, StringComparison.Ordinal)
            ? []
            : [.. ReminderPattern().Matches(prompt).Select(static m => m.Groups["skill"].Value).Distinct(StringComparer.Ordinal)];

    /// <summary>The prompt as the person wrote it.</summary>
    public static string Strip(string prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return prompt.Contains(Opening, StringComparison.Ordinal) ? ReminderPattern().Replace(prompt, "").TrimEnd() : prompt;
    }

    [GeneratedRegex("""\s*<system-reminder>\nThe user selected the built-in skill "(?<skill>[a-z0-9-]+)".*?</system-reminder>""", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ReminderPattern();
}
