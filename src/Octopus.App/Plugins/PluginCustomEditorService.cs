using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.App.Files;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

/// <summary>An open file tab bound to a plugin custom editor (<c>contributes.editors</c>).</summary>
public sealed class PluginOpenDocument(
    PluginHost plugin,
    string instanceId,
    EditorContribution contribution,
    string filePath)
{
    public PluginHost Plugin { get; } = plugin;
    public string PluginId => Plugin.Id;
    public string InstanceId { get; } = instanceId;
    public EditorContribution Contribution { get; } = contribution;
    public FileAccessKind Access => Contribution.Access;
    public string FilePath { get; internal set; } = filePath;
}

/// <summary>
/// Resolves plugin-contributed custom file editors (<c>contributes.editors</c>) and serves the scoped
/// <c>document.readText</c> / <c>readBytes</c> / <c>writeText</c> / <c>writeBytes</c> routes for open instances.
/// Security boundary: a custom editor may only access the single file opened for its <c>instanceId</c>,
/// bounded by <see cref="MaxDocumentBytes"/> and gated by <see cref="EditorContribution.Access"/>.
/// </summary>
public sealed class PluginCustomEditorService(PluginManager manager)
{
    public const long MaxDocumentBytes = 8L * 1024 * 1024;
    private const int BinaryProbeBytes = 4096;

    private readonly ConcurrentDictionary<(string PluginId, string InstanceId), PluginOpenDocument> _documents = new();

    /// <summary>Returns the first enabled plugin's default custom editor matching <paramref name="filePath"/>, or null.</summary>
    public (PluginHost Host, EditorContribution Editor)? FindDefaultEditor(string filePath, string? projectRoot = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        foreach (var match in FindMatchingEditors(filePath, projectRoot))
        {
            if (match.Editor.Priority == EditorPriority.Default)
            {
                return match;
            }
        }
        return null;
    }

    /// <summary>Returns all enabled plugin editors whose <c>selector</c>, <c>maxSize</c>, and <c>binary</c> constraints match <paramref name="filePath"/>.</summary>
    public IReadOnlyList<(PluginHost Host, EditorContribution Editor)> FindMatchingEditors(string filePath, string? projectRoot = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return [];

        // Fast zero-allocation exit when no enabled plugin declares any custom editor.
        var anyEditor = false;
        foreach (var h in manager.Hosts)
        {
            if (h.State is not (PluginHostState.Failed or PluginHostState.Stopped) && h.Manifest.Contributes.Editors.Count > 0)
            {
                anyEditor = true;
                break;
            }
        }
        if (!anyEditor) return [];

        var fileName = Path.GetFileName(filePath);
        string? relativePath = null;
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            try
            {
                var rel = Path.GetRelativePath(projectRoot, filePath);
                if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                {
                    relativePath = rel.Replace('\\', '/');
                }
            }
            catch (ArgumentException)
            {
            }
        }

        long? fileLength = null;
        bool? isBinary = null;
        List<(PluginHost Host, EditorContribution Editor)> matches = [];

        foreach (var host in manager.Hosts)
        {
            if (host.State is PluginHostState.Failed or PluginHostState.Stopped) continue;
            foreach (var editor in host.Manifest.Contributes.Editors)
            {
                if (!MatchesSelector(editor.Selector, fileName, relativePath)) continue;

                if (editor.MaxSize is { } maxSize)
                {
                    fileLength ??= TryGetLength(filePath);
                    if (fileLength is { } len && len > maxSize) continue;
                }
                if (!editor.Binary)
                {
                    isBinary ??= DetectBinary(filePath);
                    if (isBinary == true) continue;
                }
                matches.Add((host, editor));
            }
        }
        return matches;
    }

    public void RegisterDocument(PluginOpenDocument document) =>
        _documents[(document.PluginId, document.InstanceId)] = document;

    public void UnregisterDocument(string pluginId, string instanceId) =>
        _documents.TryRemove((pluginId, instanceId), out _);

    public void RemoveAll(PluginHost plugin)
    {
        foreach (var key in _documents.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _documents.TryRemove(key, out _);
        }
    }

    public void NotifyDiskChanged(string pluginId, string instanceId)
    {
        if (!_documents.TryGetValue((pluginId, instanceId), out var doc)) return;
        var size = TryGetLength(doc.FilePath) ?? 0;
        var payload = new JsonObject
        {
            ["path"] = doc.FilePath,
            ["size"] = size,
        };
        doc.Plugin.Emit("document.changed", payload, args => args?["instanceId"]?.GetValue<string>() == instanceId);
    }

    public void NotifyRenamed(string pluginId, string instanceId, string newPath)
    {
        if (!_documents.TryGetValue((pluginId, instanceId), out var doc)) return;
        var oldPath = doc.FilePath;
        doc.FilePath = newPath;
        var payload = new JsonObject
        {
            ["oldPath"] = oldPath,
            ["newPath"] = newPath,
        };
        doc.Plugin.Emit("document.renamed", payload, args => args?["instanceId"]?.GetValue<string>() == instanceId);
    }

    // ---------------------------------------------------------------- document.* API handlers

    public async Task<string> ReadTextAsync(PluginHost plugin, string instanceId, string? encodingName, CancellationToken ct)
    {
        var doc = RequireDocument(plugin, instanceId);
        var info = RequireExistingFile(doc);
        var limit = EffectiveLimit(doc);
        if (info.Length > limit)
        {
            throw new PluginApiException("TooLarge", $"File exceeds the {limit} byte document read limit.");
        }
        var encoding = ResolveEncoding(encodingName);
        return await File.ReadAllTextAsync(doc.FilePath, encoding, ct).ConfigureAwait(false);
    }

    public async Task<string> ReadBytesBase64Async(PluginHost plugin, string instanceId, long? offset, int? length, CancellationToken ct)
    {
        var doc = RequireDocument(plugin, instanceId);
        var info = RequireExistingFile(doc);
        var limit = EffectiveLimit(doc);
        var start = offset ?? 0;
        if (start < 0) throw new PluginApiException("InvalidArg", "offset must be non-negative.");
        if (start >= info.Length) return "";

        var remaining = info.Length - start;
        var desired = length is > 0 ? Math.Min(remaining, length.Value) : remaining;
        if (desired > limit)
        {
            throw new PluginApiException("TooLarge", $"Requested byte range exceeds the {limit} byte document limit.");
        }

        var buffer = new byte[(int)desired];
        await using var stream = new FileStream(doc.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32 * 1024, useAsync: true);
        if (start > 0) stream.Seek(start, SeekOrigin.Begin);
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return Convert.ToBase64String(buffer, 0, total);
    }

    public Task WriteTextAsync(PluginHost plugin, string instanceId, string text, CancellationToken ct)
    {
        var doc = RequireWritableDocument(plugin, instanceId);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > EffectiveLimit(doc))
        {
            throw new PluginApiException("TooLarge", $"Content exceeds the {EffectiveLimit(doc)} byte document write limit.");
        }
        return Task.Run(() => AtomicFileWriter.WriteAllBytes(doc.FilePath, bytes), ct);
    }

    public Task WriteBytesBase64Async(PluginHost plugin, string instanceId, string base64, CancellationToken ct)
    {
        var doc = RequireWritableDocument(plugin, instanceId);
        byte[] bytes;
        try
        {
            bytes = string.IsNullOrEmpty(base64) ? [] : Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new PluginApiException("InvalidArg", "Document bytes payload must be valid Base64.");
        }
        if (bytes.Length > EffectiveLimit(doc))
        {
            throw new PluginApiException("TooLarge", $"Content exceeds the {EffectiveLimit(doc)} byte document write limit.");
        }
        return Task.Run(() => AtomicFileWriter.WriteAllBytes(doc.FilePath, bytes), ct);
    }

    public static bool DetectBinary(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[BinaryProbeBytes];
            var read = stream.Read(buf, 0, buf.Length);
            for (var i = 0; i < read; i++)
            {
                if (buf[i] == 0) return true;
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private PluginOpenDocument RequireDocument(PluginHost plugin, string instanceId)
    {
        if (!_documents.TryGetValue((plugin.Id, instanceId), out var doc))
        {
            throw new PluginApiException("NotFound", $"No open custom editor document \"{instanceId}\" belongs to this plugin.");
        }
        return doc;
    }

    private PluginOpenDocument RequireWritableDocument(PluginHost plugin, string instanceId)
    {
        var doc = RequireDocument(plugin, instanceId);
        if (doc.Access != FileAccessKind.ReadWrite)
        {
            throw new PluginApiException("PermissionDenied", $"Custom editor \"{doc.Contribution.Id}\" is declared read-only (\"access\": \"read\").");
        }
        return doc;
    }

    private static FileInfo RequireExistingFile(PluginOpenDocument doc)
    {
        var info = new FileInfo(doc.FilePath);
        if (!info.Exists)
        {
            throw new PluginApiException("NotFound", $"File \"{doc.FilePath}\" does not exist.");
        }
        return info;
    }

    private static long EffectiveLimit(PluginOpenDocument doc) =>
        doc.Contribution.MaxSize is { } max ? Math.Min(max, MaxDocumentBytes) : MaxDocumentBytes;

    private static Encoding ResolveEncoding(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || name.Equals("utf8", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8;
        }
        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            throw new PluginApiException("InvalidArg", $"Unsupported encoding \"{name}\".");
        }
    }

    private static bool MatchesSelector(IReadOnlyList<string> selectors, string fileName, string? relativePath)
    {
        foreach (var raw in selectors)
        {
            var pattern = raw.Trim().Replace('\\', '/');
            if (pattern.Length == 0) continue;
            if (pattern.Contains('/'))
            {
                if (relativePath is not null && Glob.IsMatch(pattern, relativePath)) return true;
            }
            else if (Glob.IsMatch(pattern, fileName))
            {
                return true;
            }
        }
        return false;
    }

    private static long? TryGetLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
