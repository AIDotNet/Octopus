using System.Text;

namespace Octopus.App.AgentGui;

/// <summary>
/// Session/turn-scoped temporary disk spill store for tool outputs and diffs that exceed inline timeline bounds.
/// Keeps UI memory bounded while preserving full un-truncated payloads until the owning tool/turn/tab is disposed.
/// </summary>
public sealed class ToolOutputSpillStore : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private readonly object _gate = new();
    private readonly string _rootDirectory;
    private bool _directoryCreated;
    private bool _disposed;

    public ToolOutputSpillStore(string? rootDirectory = null)
    {
        _rootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Path.GetTempPath(), "octopus-timeline-spill", Guid.NewGuid().ToString("N"))
            : rootDirectory;
    }

    public string RootDirectory => _rootDirectory;

    /// <summary>Writes or overwrites a named spill payload on disk and returns its full path.</summary>
    public string? WriteSnapshot(string key, string content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        lock (_gate)
        {
            if (_disposed) return null;
            var path = EnsureFilePath(key);
            File.WriteAllText(path, content, Utf8NoBom);
            return path;
        }
    }

    /// <summary>
    /// Appends incremental chunks to a spill payload on disk. When spilling for the first time,
    /// writes <paramref name="initialPrefix"/> before appending <paramref name="chunks"/>.
    /// </summary>
    public string? AppendChunks(string key, string? initialPrefix, IReadOnlyList<string> chunks)
    {
        if (chunks.Count == 0 && string.IsNullOrEmpty(initialPrefix)) return null;
        lock (_gate)
        {
            if (_disposed) return null;
            var path = EnsureFilePath(key);
            var exists = File.Exists(path);
            using var stream = new FileStream(path, exists ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, Utf8NoBom);
            var hasPrior = exists && stream.Length > 0;
            if (!exists && !string.IsNullOrEmpty(initialPrefix))
            {
                writer.Write(initialPrefix);
                hasPrior = true;
            }
            for (var i = 0; i < chunks.Count; i++)
            {
                if (hasPrior) writer.Write('\n');
                writer.Write(chunks[i]);
                hasPrior = true;
            }
            return path;
        }
    }

    /// <summary>Reads a previously spilled payload from disk, or null if unavailable.</summary>
    public static string? ReadAll(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, Utf8NoBom) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string EnsureFilePath(string key)
    {
        if (!_directoryCreated)
        {
            Directory.CreateDirectory(_rootDirectory);
            _directoryCreated = true;
        }
        return Path.Combine(_rootDirectory, SanitizeFileName(key));
    }

    private static string SanitizeFileName(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "payload.log";
        var sb = new StringBuilder(Math.Min(key.Length, 96));
        foreach (var c in key)
        {
            if (sb.Length >= 96) break;
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        }
        var sanitized = sb.ToString().Trim('.');
        return string.IsNullOrEmpty(sanitized) ? "payload.log" : sanitized;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        if (!_directoryCreated) return;
        try
        {
            if (Directory.Exists(_rootDirectory))
            {
                Directory.Delete(_rootDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
