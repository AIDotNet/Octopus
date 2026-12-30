using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>One entry in Octopus's built-in offline model catalog.</summary>
public sealed class CatalogModelEntry
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Vendor { get; set; } = "";
    public List<ProviderProtocol> Protocols { get; set; } = [];
    public int? ContextWindow { get; set; }
    public int? MaxOutputTokens { get; set; }
    public List<string>? SupportedEfforts { get; set; }
    public ModelSlotTier RecommendedTier { get; set; } = ModelSlotTier.None;
    public bool Reasoning { get; set; }
    public bool Tools { get; set; } = true;
    public bool Vision { get; set; }

    public bool SupportsProtocol(ProviderProtocol protocol) =>
        Protocols.Count == 0 || Protocols.Contains(protocol);
}

internal sealed class ModelCatalogDocument
{
    public int Version { get; set; } = 1;
    public List<CatalogModelEntry> Models { get; set; } = [];
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    Converters = [typeof(ModelCatalogJsonContext.ProtocolConverter), typeof(ModelCatalogJsonContext.TierConverter)])]
[JsonSerializable(typeof(ModelCatalogDocument))]
internal sealed partial class ModelCatalogJsonContext : JsonSerializerContext
{
    public sealed class ProtocolConverter() : JsonStringEnumConverter<ProviderProtocol>(JsonNamingPolicy.CamelCase);
    public sealed class TierConverter() : JsonStringEnumConverter<ModelSlotTier>(JsonNamingPolicy.CamelCase);
}

/// <summary>
/// Built-in offline model metadata catalog used to autocomplete manual model entry, enrich fetched <c>/models</c>
/// responses with missing context windows / effort tiers, and assist provider test model selection.
/// </summary>
public static class ModelCatalog
{
    private static readonly Lazy<IReadOnlyList<CatalogModelEntry>> LazyAll = new(LoadEmbeddedCatalog);
    private static readonly Lazy<Dictionary<string, CatalogModelEntry>> LazyById = new(BuildIndex);

    public static IReadOnlyList<CatalogModelEntry> All => LazyAll.Value;

    /// <summary>Finds a catalog entry by exact ID or vendor-stripped ID (e.g. <c>anthropic/claude-opus-5.6</c>).</summary>
    public static CatalogModelEntry? Find(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        var index = LazyById.Value;
        if (index.TryGetValue(trimmed, out var direct))
        {
            return direct;
        }

        var slash = trimmed.LastIndexOf('/');
        if (slash >= 0 && slash < trimmed.Length - 1)
        {
            var tail = trimmed[(slash + 1)..];
            if (index.TryGetValue(tail, out var stripped))
            {
                return stripped;
            }

            var dotted = tail.Replace('.', '-');
            if (index.TryGetValue(dotted, out var dashed))
            {
                return dashed;
            }
        }

        var normalized = trimmed.Replace('.', '-');
        return index.TryGetValue(normalized, out var normMatch) ? normMatch : null;
    }

    /// <summary>Searches catalog models by ID, display name, or vendor, optionally filtered by protocol.</summary>
    public static IReadOnlyList<CatalogModelEntry> Search(
        string? query,
        IReadOnlyCollection<ProviderProtocol>? protocols = null,
        int limit = 24)
    {
        var q = query?.Trim() ?? "";
        var results = new List<CatalogModelEntry>();
        foreach (var entry in All)
        {
            if (protocols is { Count: > 0 } && !protocols.Any(entry.SupportsProtocol))
            {
                continue;
            }

            if (q.Length > 0
                && !entry.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !entry.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !entry.Vendor.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            results.Add(entry);
            if (results.Count >= limit)
            {
                break;
            }
        }

        return results;
    }

    /// <summary>Converts a catalog entry into a <see cref="ManagedModelSpec"/> ready to attach to a provider.</summary>
    public static ManagedModelSpec ToManagedModelSpec(CatalogModelEntry entry, bool assignRecommendedTier = true)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new ManagedModelSpec
        {
            Id = entry.Id,
            DisplayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? null : entry.DisplayName,
            Enabled = true,
            Tier = assignRecommendedTier ? entry.RecommendedTier : ModelSlotTier.None,
            SupportedEfforts = entry.SupportedEfforts is { Count: > 0 } ? [.. entry.SupportedEfforts] : null,
            ContextWindow = entry.ContextWindow,
        };
    }

    /// <summary>Fills missing metadata on <paramref name="spec"/> from the built-in catalog without overwriting user choices.</summary>
    public static void Enrich(ManagedModelSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (Find(spec.Id) is not { } entry)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(spec.DisplayName) && !string.IsNullOrWhiteSpace(entry.DisplayName))
        {
            spec.DisplayName = entry.DisplayName;
        }

        if (spec.ContextWindow is null && entry.ContextWindow is > 0)
        {
            spec.ContextWindow = entry.ContextWindow;
        }

        if (spec.SupportedEfforts is not { Count: > 0 } && entry.SupportedEfforts is { Count: > 0 })
        {
            spec.SupportedEfforts = [.. entry.SupportedEfforts];
        }
    }

    private static IReadOnlyList<CatalogModelEntry> LoadEmbeddedCatalog()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(static n => n.EndsWith("model-catalog.json", StringComparison.OrdinalIgnoreCase));
        if (resourceName is null)
        {
            return [];
        }

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return [];
        }

        var doc = JsonSerializer.Deserialize(stream, ModelCatalogJsonContext.Default.ModelCatalogDocument);
        return doc?.Models ?? [];
    }

    private static Dictionary<string, CatalogModelEntry> BuildIndex()
    {
        var map = new Dictionary<string, CatalogModelEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in All)
        {
            if (!string.IsNullOrWhiteSpace(entry.Id))
            {
                map.TryAdd(entry.Id.Trim(), entry);
            }
        }

        return map;
    }
}
