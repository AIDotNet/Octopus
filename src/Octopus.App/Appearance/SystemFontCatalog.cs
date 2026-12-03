using Avalonia.Media;

namespace Octopus.App.Appearance;

/// <summary>Enumerates locally installed font family names available for interface font customization.</summary>
public interface ISystemFontCatalog
{
    IReadOnlyList<string> GetInstalledFontFamilies();
}

/// <summary>Reads locally installed font families from Avalonia's <see cref="FontManager"/>.</summary>
public sealed class SystemFontCatalog : ISystemFontCatalog
{
    /// <summary>
    /// Trims, removes blank entries and macOS private dot-prefixed system families, deduplicates case-insensitively,
    /// and sorts alphabetically.
    /// </summary>
    public static IReadOnlyList<string> FilterAndSort(IEnumerable<string?> rawNames)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var raw in rawNames)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            var name = raw.Trim();
            // Skip macOS CoreText internal hidden fonts (e.g. ".AppleSystemUIFont") and Windows vertical CJK fonts ("@Microsoft YaHei").
            if (name.StartsWith('.') || name.StartsWith('@'))
            {
                continue;
            }
            if (seen.Add(name))
            {
                list.Add(name);
            }
        }
        list.Sort(StringComparer.CurrentCultureIgnoreCase);
        return list;
    }

    public IReadOnlyList<string> GetInstalledFontFamilies()
    {
        try
        {
            var fonts = FontManager.Current?.SystemFonts;
            if (fonts is null)
            {
                return [];
            }
            return FilterAndSort(fonts.Select(f => f.Name));
        }
        catch (Exception)
        {
            return [];
        }
    }
}
