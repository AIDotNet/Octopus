using System.Collections.Concurrent;
using AwAUI.Svg;

namespace Octopus.App.Common.Icons;

/// <summary>
/// The full Lucide set, for icon names that come from plugins and so cannot be known at compile time.
/// Only the icons actually asked for are kept: the embedded list is scanned once per new name.
/// </summary>
public static class LucideIconStore
{
    private const string ResourceName = "Octopus.App.Assets.LucideIcons.lucide-icons.txt";

    // Names come from plugins; a plugin that makes them up must not grow the cache without end.
    private const int MaxCachedNames = 1024;

    private static readonly ConcurrentDictionary<string, SvgDocument?> Cache = new(StringComparer.Ordinal);

    /// <summary>Finds an icon by its kebab-case Lucide name or alias (<c>snowflake</c>, <c>help-circle</c>); null when unknown.</summary>
    public static SvgDocument? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var key = name.Trim().ToLowerInvariant();
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var body = ReadBody(key);
        if (body is ['=', .. var target])
        {
            body = ReadBody(target);
        }

        var document = body is null
            ? null
            : SvgDocument.Parse(
                "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" "
                + $"stroke-width=\"1.75\" stroke-linecap=\"round\" stroke-linejoin=\"round\">{body}</svg>");
        return Cache.Count < MaxCachedNames ? Cache.GetOrAdd(key, document) : document;
    }

    private static string? ReadBody(string name)
    {
        using var stream = typeof(LucideIconStore).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > name.Length + 1 && line[name.Length] == '\t' && line.StartsWith(name, StringComparison.Ordinal))
            {
                return line[(name.Length + 1)..];
            }
        }

        return null;
    }
}
