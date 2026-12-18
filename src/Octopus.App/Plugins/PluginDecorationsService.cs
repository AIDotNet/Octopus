using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Octopus.App.Common.Abstractions;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

public sealed record PluginFileDecoration(string? Badge, IBrush? ColorBrush, string? Tooltip, bool Propagate);

public sealed record PluginItemDecoration(string? Badge, IBrush? ColorBrush, bool Dot, string? Tooltip);

/// <summary>
/// Host coordinator for <c>octopus.decorations</c>: lazily queries directory-scoped file decoration providers
/// with bounded caching & timeouts, and pushes O(1) incremental updates for sidebar item decorations and project rail badges.
/// </summary>
public sealed class PluginDecorationsService
{
    public const int MaxFileProvidersPerPlugin = 8;
    public const int MaxCachedDirectories = 128;
    private static readonly TimeSpan ProviderTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);
    private static readonly IBrush DefaultBadgeBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));

    private readonly ConcurrentDictionary<(string PluginId, string Key), FileProviderEntry> _fileProviders = new();
    private readonly ConcurrentDictionary<(string PluginId, string ItemId), PluginItemDecoration> _itemDecorations = new();
    private readonly ConcurrentDictionary<(string PluginId, string ProjectId), int> _projectBadges = new();

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, DirectoryCacheEntry> _dirCache = new(StringComparer.Ordinal);
    private long _cacheTouchSeq;

    public bool HasFileProviders => !_fileProviders.IsEmpty;

    /// <summary>Raised on the UI thread when file decorations for <c>directory</c> (or all directories when null) should refresh.</summary>
    public event Action<string?>? FileDecorationsInvalidated;

    /// <summary>Raised on the UI thread when an individual sidebar item's plugin decoration changes.</summary>
    public event Action<string>? ItemDecorationChanged;

    /// <summary>Raised on the UI thread when an individual project's aggregated plugin badge count changes.</summary>
    public event Action<string>? ProjectBadgeChanged;

    // ---------------------------------------------------------------- File decoration providers

    public void RegisterFileProvider(PluginHost plugin, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var count = _fileProviders.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (count >= MaxFileProvidersPerPlugin && !_fileProviders.ContainsKey((plugin.Id, key)))
        {
            plugin.Write(PluginLogLevel.Warn, $"File decoration provider limit ({MaxFileProvidersPerPlugin}) reached for \"{plugin.Id}\".");
            return;
        }
        _fileProviders[(plugin.Id, key)] = new FileProviderEntry(plugin, key);
        InvalidateDirectoryCache(null);
        RaiseOnUi(() => FileDecorationsInvalidated?.Invoke(null));
    }

    public void UnregisterFileProvider(PluginHost plugin, string key)
    {
        if (_fileProviders.TryRemove((plugin.Id, key), out _))
        {
            InvalidateDirectoryCache(null);
            RaiseOnUi(() => FileDecorationsInvalidated?.Invoke(null));
        }
    }

    public void RefreshFileProvider(PluginHost plugin, string key, string? directory)
    {
        if (!_fileProviders.ContainsKey((plugin.Id, key))) return;
        var normalized = string.IsNullOrWhiteSpace(directory) ? null : NormalizeDirKey(directory);
        InvalidateDirectoryCache(normalized);
        RaiseOnUi(() => FileDecorationsInvalidated?.Invoke(normalized));
    }

    /// <summary>
    /// Lazily resolves merged plugin file decorations for a single loaded directory (returns empty immediately when no
    /// providers are registered). Results are cached per directory with bounded LRU eviction.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, PluginFileDecoration>> GetFileDecorationsAsync(string directory, CancellationToken cancellationToken = default)
    {
        if (_fileProviders.IsEmpty || string.IsNullOrWhiteSpace(directory))
        {
            return EmptyFileDecorations;
        }

        var dirKey = NormalizeDirKey(directory);
        var now = DateTimeOffset.UtcNow;
        lock (_cacheLock)
        {
            if (_dirCache.TryGetValue(dirKey, out var cached) && now - cached.CreatedAt <= CacheTtl)
            {
                cached.LastTouch = Interlocked.Increment(ref _cacheTouchSeq);
                return cached.Map;
            }
        }

        var providers = _fileProviders.Values.ToArray();
        if (providers.Length == 0) return EmptyFileDecorations;

        var merged = new Dictionary<string, PluginFileDecoration>(PathComparer);
        foreach (var provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = new JsonArray((JsonNode?)JsonValue.Create(directory));
            var json = await PluginWorkbench.InvokeQuietlyAsync(provider.Plugin, provider.Key, args, ProviderTimeout).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) continue;

            try
            {
                if (JsonNode.Parse(json) is not JsonObject map) continue;
                foreach (var (rawKey, value) in map)
                {
                    if (value is not JsonObject obj) continue;
                    var parsed = ParseFileDecoration(obj);
                    if (parsed is null) continue;
                    var resolvedKey = NormalizeEntryPath(directory, rawKey);
                    merged[resolvedKey] = parsed;
                }
            }
            catch (Exception)
            {
            }
        }

        StoreDirectoryCache(dirKey, new DirectoryCacheEntry(merged, now, Interlocked.Increment(ref _cacheTouchSeq)));
        return merged;
    }

    // ---------------------------------------------------------------- Item decorations

    public void SetItemDecoration(PluginHost plugin, string itemId, JsonObject? spec)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        var key = (plugin.Id, itemId);
        if (spec is null)
        {
            if (_itemDecorations.TryRemove(key, out _))
            {
                RaiseOnUi(() => ItemDecorationChanged?.Invoke(itemId));
            }
            return;
        }

        var parsed = ParseItemDecoration(spec);
        if (parsed is null)
        {
            if (_itemDecorations.TryRemove(key, out _))
            {
                RaiseOnUi(() => ItemDecorationChanged?.Invoke(itemId));
            }
            return;
        }

        _itemDecorations[key] = parsed;
        RaiseOnUi(() => ItemDecorationChanged?.Invoke(itemId));
    }

    public PluginItemDecoration? GetItemDecoration(string itemId)
    {
        if (_itemDecorations.IsEmpty || string.IsNullOrWhiteSpace(itemId)) return null;
        PluginItemDecoration? result = null;
        foreach (var (key, value) in _itemDecorations)
        {
            if (string.Equals(key.ItemId, itemId, StringComparison.Ordinal))
            {
                result = value;
            }
        }
        return result;
    }

    // ---------------------------------------------------------------- Project badges

    public void SetProjectBadge(PluginHost plugin, string projectId, int? count)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return;
        var key = (plugin.Id, projectId);
        if (count is not > 0)
        {
            if (_projectBadges.TryRemove(key, out _))
            {
                RaiseOnUi(() => ProjectBadgeChanged?.Invoke(projectId));
            }
            return;
        }

        var clamped = Math.Clamp(count.Value, 1, 9999);
        _projectBadges[key] = clamped;
        RaiseOnUi(() => ProjectBadgeChanged?.Invoke(projectId));
    }

    public int GetProjectBadgeCount(string projectId)
    {
        if (_projectBadges.IsEmpty || string.IsNullOrWhiteSpace(projectId)) return 0;
        var total = 0;
        foreach (var (key, count) in _projectBadges)
        {
            if (string.Equals(key.ProjectId, projectId, StringComparison.Ordinal))
            {
                total += count;
            }
        }
        return Math.Min(total, 9999);
    }

    // ---------------------------------------------------------------- Cleanup

    public void RemoveAll(PluginHost plugin)
    {
        var removedFileProvider = false;
        foreach (var key in _fileProviders.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removedFileProvider |= _fileProviders.TryRemove(key, out _);
        }
        if (removedFileProvider)
        {
            InvalidateDirectoryCache(null);
            RaiseOnUi(() => FileDecorationsInvalidated?.Invoke(null));
        }

        var changedItems = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in _itemDecorations.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            if (_itemDecorations.TryRemove(key, out _)) changedItems.Add(key.ItemId);
        }
        if (changedItems.Count > 0)
        {
            RaiseOnUi(() =>
            {
                foreach (var id in changedItems) ItemDecorationChanged?.Invoke(id);
            });
        }

        var changedProjects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in _projectBadges.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            if (_projectBadges.TryRemove(key, out _)) changedProjects.Add(key.ProjectId);
        }
        if (changedProjects.Count > 0)
        {
            RaiseOnUi(() =>
            {
                foreach (var id in changedProjects) ProjectBadgeChanged?.Invoke(id);
            });
        }
    }

    // ---------------------------------------------------------------- Helpers

    private void InvalidateDirectoryCache(string? dirKey)
    {
        lock (_cacheLock)
        {
            if (dirKey is null)
            {
                _dirCache.Clear();
                return;
            }
            _dirCache.Remove(dirKey);
        }
    }

    private void StoreDirectoryCache(string dirKey, DirectoryCacheEntry entry)
    {
        lock (_cacheLock)
        {
            _dirCache[dirKey] = entry;
            while (_dirCache.Count > MaxCachedDirectories)
            {
                string? oldest = null;
                var oldestTouch = long.MaxValue;
                foreach (var pair in _dirCache)
                {
                    if (pair.Value.LastTouch < oldestTouch)
                    {
                        oldestTouch = pair.Value.LastTouch;
                        oldest = pair.Key;
                    }
                }
                if (oldest is null) break;
                _dirCache.Remove(oldest);
            }
        }
    }

    private static PluginFileDecoration? ParseFileDecoration(JsonObject obj)
    {
        var badge = ReadShortString(obj, "badge", 4);
        var color = PluginTextEditorService.TryResolveOptionalBrush(ReadShortString(obj, "color", 32));
        var tooltip = ReadShortString(obj, "tooltip", 256);
        var propagate = obj["propagate"] is JsonValue pv && pv.TryGetValue<bool>(out var p) && p;
        if (badge is null && color is null && tooltip is null) return null;
        return new PluginFileDecoration(badge, color ?? DefaultBadgeBrush, tooltip, propagate);
    }

    private static PluginItemDecoration? ParseItemDecoration(JsonObject obj)
    {
        var badge = ReadShortString(obj, "badge", 12);
        var color = PluginTextEditorService.TryResolveOptionalBrush(ReadShortString(obj, "color", 32));
        var dot = obj["dot"] is JsonValue dv && dv.TryGetValue<bool>(out var d) && d;
        var tooltip = ReadShortString(obj, "tooltip", 256);
        if (badge is null && !dot) return null;
        return new PluginItemDecoration(badge, color ?? DefaultBadgeBrush, dot, tooltip);
    }

    private static string? ReadShortString(JsonObject obj, string key, int maxLen)
    {
        if (obj[key] is not JsonValue v || !v.TryGetValue<string>(out var s)) return null;
        var trimmed = s.Trim();
        if (trimmed.Length == 0) return null;
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static string NormalizeDirKey(string directory) =>
        Path.TrimEndingDirectorySeparator(directory.Trim());

    private static string NormalizeEntryPath(string directory, string key)
    {
        var trimmed = key.Trim();
        if (Path.IsPathRooted(trimmed)) return Path.TrimEndingDirectorySeparator(trimmed);
        return Path.TrimEndingDirectorySeparator(Path.Combine(directory, trimmed.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static void RaiseOnUi(Action action)
    {
        if (UiDispatcher.Current.CheckAccess()) action();
        else UiDispatcher.Current.Post(action);
    }

    private static readonly IReadOnlyDictionary<string, PluginFileDecoration> EmptyFileDecorations =
        new Dictionary<string, PluginFileDecoration>();

    private sealed record FileProviderEntry(PluginHost Plugin, string Key);

    private sealed class DirectoryCacheEntry(IReadOnlyDictionary<string, PluginFileDecoration> map, DateTimeOffset createdAt, long lastTouch)
    {
        public IReadOnlyDictionary<string, PluginFileDecoration> Map { get; } = map;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public long LastTouch { get; set; } = lastTouch;
    }
}
