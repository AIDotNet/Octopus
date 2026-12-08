using System.Text.Json;
using System.Text.Json.Nodes;

namespace Octopus.App.Appearance;

/// <summary>Supplies fonts explicitly configured in Windows Terminal without changing the saved terminal choice.</summary>
public interface IWindowsTerminalFontCatalog
{
    IReadOnlyList<string> GetPreferredFontFamilies();
}

/// <summary>Reads Windows Terminal's user settings and fragment profiles on Windows; returns no fonts elsewhere.</summary>
public sealed class WindowsTerminalFontCatalog : IWindowsTerminalFontCatalog
{
    private const string PackageStatePath = "Packages/Microsoft.WindowsTerminal_8wekyb3d8bbwe/LocalState";
    private const string LegacyStatePath = "Microsoft/Windows Terminal";
    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public IReadOnlyList<string> GetPreferredFontFamilies()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localData))
            {
                return [];
            }

            var fonts = new List<string>();
            var packagedState = Path.Combine(localData, PackageStatePath);
            var legacyState = Path.Combine(localData, LegacyStatePath);
            AddSettingsFonts(fonts, Path.Combine(packagedState, "settings.json"));
            AddSettingsFonts(fonts, Path.Combine(legacyState, "settings.json"));
            AddFragmentFonts(fonts, Path.Combine(packagedState, "Fragments"));
            AddFragmentFonts(fonts, Path.Combine(legacyState, "Fragments"));
            return fonts;
        }
        catch (Exception)
        {
            return [];
        }
    }

    internal static IReadOnlyList<string> ReadFromFiles(string? settingsPath, IEnumerable<string> fragmentPaths)
    {
        var fonts = new List<string>();
        AddSettingsFonts(fonts, settingsPath);
        foreach (var fragment in fragmentPaths.Order(StringComparer.OrdinalIgnoreCase))
        {
            AddFragmentFonts(fonts, fragment);
        }
        return fonts;
    }

    private static void AddSettingsFonts(List<string> fonts, string? settingsPath)
    {
        var root = ReadJson(settingsPath);
        if (root?["profiles"] is not JsonObject profiles)
        {
            return;
        }
        AddFace(fonts, profiles["defaults"]);
        AddProfiles(fonts, profiles["list"]);
    }

    private static void AddFragmentFonts(List<string> fonts, string? fragmentPath)
    {
        if (string.IsNullOrWhiteSpace(fragmentPath))
        {
            return;
        }

        if (Directory.Exists(fragmentPath))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(fragmentPath, "*.json", SearchOption.AllDirectories)
                             .Order(StringComparer.OrdinalIgnoreCase))
                {
                    AddFragmentFonts(fonts, file);
                }
            }
            catch (Exception)
            {
                // A missing or unreadable fragment directory must not hide fonts from readable fragments.
            }
            return;
        }

        AddProfiles(fonts, ReadJson(fragmentPath)?["profiles"]);
    }

    private static void AddProfiles(List<string> fonts, JsonNode? profiles)
    {
        if (profiles is not JsonArray list)
        {
            return;
        }
        foreach (var profile in list)
        {
            if (profile is JsonObject item)
            {
                AddFace(fonts, item);
            }
        }
    }

    private static void AddFace(List<string> fonts, JsonNode? profile)
    {
        if (profile is not JsonObject item
            || item["font"] is not JsonObject font
            || font["face"] is not JsonValue value
            || !value.TryGetValue<string>(out var face)
            || string.IsNullOrWhiteSpace(face))
        {
            return;
        }

        var name = face.Trim();
        if (fonts.Any(fontName => string.Equals(fontName, name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        fonts.Add(name);
    }

    private static JsonObject? ReadJson(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            // Windows Terminal may rewrite its settings while the picker is open.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return JsonNode.Parse(reader.ReadToEnd(), documentOptions: JsoncOptions) as JsonObject;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
