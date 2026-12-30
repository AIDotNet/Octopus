using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Process;

/// <summary>
/// Tracks Pi <c>read</c>/<c>edit</c>/<c>write</c> file snapshots so ACP tool updates can carry locations and diffs.
/// </summary>
internal sealed class PiRpcToolTracker
{
    private const long MaxSnapshotBytes = 2 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, PendingFileTool> _pending = new(StringComparer.Ordinal);

    private sealed record PendingFileTool(
        string AbsolutePath,
        string? OldText,
        string? WriteContent,
        int? StartLine,
        List<KeyValuePair<string, string>>? Edits);

    public void OnToolStart(
        AcpToolCallUpdate update,
        string toolCallId,
        string toolName,
        JsonElement? args,
        string workingDirectory)
    {
        if (ResolveAbsPath(args, workingDirectory) is not { } absPath) return;

        switch (toolName.ToLowerInvariant())
        {
            case "read":
            {
                var line = TryGetPositiveInt(args, "offset") ?? TryGetPositiveInt(args, "line");
                update.Locations.Add(new AcpToolLocation { Path = absPath, Line = line });
                break;
            }
            case "edit":
            {
                var oldText = TryReadUtf8Text(absPath);
                var edits = ParseEdits(args);
                int? startLine = null;
                if (!string.IsNullOrEmpty(oldText) && edits.Count > 0 && !string.IsNullOrEmpty(edits[0].Key))
                {
                    var firstOld = edits[0].Key;
                    var index = oldText.IndexOf(firstOld, StringComparison.Ordinal);
                    if (index >= 0 && oldText.IndexOf(firstOld, index + 1, StringComparison.Ordinal) < 0)
                    {
                        startLine = CountLineAt(oldText, index);
                    }
                }
                update.Locations.Add(new AcpToolLocation { Path = absPath, Line = startLine });
                _pending[toolCallId] = new PendingFileTool(absPath, oldText, null, startLine, edits);
                break;
            }
            case "write":
            {
                var oldText = TryReadUtf8Text(absPath);
                var content = GetString(args, "content");
                update.Locations.Add(new AcpToolLocation { Path = absPath });
                _pending[toolCallId] = new PendingFileTool(absPath, oldText, content, null, null);
                break;
            }
        }
    }

    public void OnToolEnd(
        AcpToolCallUpdate update,
        string toolCallId,
        string toolName,
        bool isError,
        JsonElement? result,
        string workingDirectory)
    {
        _pending.TryRemove(toolCallId, out var pending);
        ExtractDetails(result, out var firstChangedLine, out var patch);
        if (pending is null) return;

        update.Locations.Add(new AcpToolLocation { Path = pending.AbsolutePath, Line = firstChangedLine ?? pending.StartLine });
        if (isError) return;

        if (string.Equals(toolName, "write", StringComparison.OrdinalIgnoreCase))
        {
            var diskNewText = TryReadUtf8Text(pending.AbsolutePath);
            var effectiveNewText = diskNewText ?? pending.WriteContent ?? "";
            if (pending.OldText is null || !string.Equals(pending.OldText, effectiveNewText, StringComparison.Ordinal))
            {
                update.Diffs.Add(new AcpToolDiff
                {
                    Path = pending.AbsolutePath,
                    OldText = pending.OldText,
                    NewText = effectiveNewText,
                });
            }
            return;
        }

        if (string.Equals(toolName, "edit", StringComparison.OrdinalIgnoreCase))
        {
            var diskNewText = TryReadUtf8Text(pending.AbsolutePath);
            var gitPatch = string.IsNullOrWhiteSpace(patch) ? null : patch;
            if (pending.OldText is not null && diskNewText is not null)
            {
                if (!string.Equals(pending.OldText, diskNewText, StringComparison.Ordinal) || gitPatch is not null)
                {
                    update.Diffs.Add(new AcpToolDiff
                    {
                        Path = pending.AbsolutePath,
                        OldText = pending.OldText,
                        NewText = diskNewText,
                        GitPatch = gitPatch,
                    });
                }
            }
            else if (gitPatch is not null)
            {
                update.Diffs.Add(new AcpToolDiff
                {
                    Path = pending.AbsolutePath,
                    OldText = pending.OldText ?? JoinEditOld(pending.Edits),
                    NewText = diskNewText ?? JoinEditNew(pending.Edits) ?? "",
                    GitPatch = gitPatch,
                });
            }
            else if (pending.Edits is { Count: > 0 })
            {
                update.Diffs.Add(new AcpToolDiff
                {
                    Path = pending.AbsolutePath,
                    OldText = JoinEditOld(pending.Edits),
                    NewText = JoinEditNew(pending.Edits) ?? "",
                });
            }
        }
    }

    public static void PopulateReplayToolCall(
        AcpToolCallUpdate update,
        string toolName,
        JsonElement? args,
        JsonElement? toolResult,
        bool isError,
        string workingDirectory)
    {
        if (ResolveAbsPath(args, workingDirectory) is not { } absPath) return;
        ExtractDetails(toolResult, out var firstChangedLine, out var patch);
        var gitPatch = string.IsNullOrWhiteSpace(patch) ? null : patch;

        switch (toolName.ToLowerInvariant())
        {
            case "read":
            {
                var line = TryGetPositiveInt(args, "offset") ?? TryGetPositiveInt(args, "line");
                update.Locations.Add(new AcpToolLocation { Path = absPath, Line = line });
                break;
            }
            case "edit":
            {
                update.Locations.Add(new AcpToolLocation { Path = absPath, Line = firstChangedLine });
                if (isError) break;
                var edits = ParseEdits(args);
                if (gitPatch is not null || edits.Count > 0)
                {
                    update.Diffs.Add(new AcpToolDiff
                    {
                        Path = absPath,
                        OldText = JoinEditOld(edits),
                        NewText = JoinEditNew(edits) ?? "",
                        GitPatch = gitPatch,
                    });
                }
                break;
            }
            case "write":
            {
                update.Locations.Add(new AcpToolLocation { Path = absPath });
                if (isError) break;
                var content = GetString(args, "content");
                if (content is not null || gitPatch is not null)
                {
                    update.Diffs.Add(new AcpToolDiff
                    {
                        Path = absPath,
                        OldText = null,
                        NewText = content ?? "",
                        GitPatch = gitPatch,
                    });
                }
                break;
            }
        }
    }

    public void Clear() => _pending.Clear();

    private static string? ResolveAbsPath(JsonElement? args, string workingDirectory)
    {
        var rawPath = GetString(args, "path") ?? GetString(args, "file_path");
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        return ResolvePath(rawPath, workingDirectory);
    }

    private static string ResolvePath(string rawPath, string workingDirectory)
    {
        var path = rawPath.Trim();
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                path = Path.Combine(home, path[2..]);
            }
        }
        try
        {
            return string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(path, workingDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static string? TryReadUtf8Text(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > MaxSnapshotBytes) return null;
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > MaxSnapshotBytes || Array.IndexOf(bytes, (byte)0) >= 0) return null;
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PathTooLongException)
        {
            return null;
        }
    }

    private static List<KeyValuePair<string, string>> ParseEdits(JsonElement? args)
    {
        var result = new List<KeyValuePair<string, string>>();
        if (args is not { ValueKind: JsonValueKind.Object } obj) return result;

        if (obj.TryGetProperty("edits", out var editsProp))
        {
            if (editsProp.ValueKind == JsonValueKind.Array)
            {
                AddEditsFromArray(editsProp, result);
            }
            else if (editsProp.ValueKind == JsonValueKind.Object)
            {
                AddSingleEdit(editsProp, result);
            }
            else if (editsProp.ValueKind == JsonValueKind.String && editsProp.GetString() is { Length: > 0 } json)
            {
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Array)
                    {
                        AddEditsFromArray(root, result);
                    }
                    else if (root.ValueKind == JsonValueKind.Object)
                    {
                        AddSingleEdit(root, result);
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (GetString(obj, "oldText") is { } legacyOld && GetString(obj, "newText") is { } legacyNew)
        {
            result.Add(new KeyValuePair<string, string>(legacyOld, legacyNew));
        }
        return result;
    }

    private static void AddEditsFromArray(JsonElement array, List<KeyValuePair<string, string>> result)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object) AddSingleEdit(item, result);
        }
    }

    private static void AddSingleEdit(JsonElement item, List<KeyValuePair<string, string>> result)
    {
        var oldText = GetString(item, "oldText");
        var newText = GetString(item, "newText");
        if (oldText is not null || newText is not null)
        {
            result.Add(new KeyValuePair<string, string>(oldText ?? "", newText ?? ""));
        }
    }

    private static void ExtractDetails(JsonElement? result, out int? firstChangedLine, out string? patch)
    {
        firstChangedLine = null;
        patch = null;
        if (result is not { ValueKind: JsonValueKind.Object } root) return;
        if (!root.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Object) return;

        if (details.TryGetProperty("firstChangedLine", out var lineProp)
            && lineProp.ValueKind == JsonValueKind.Number
            && lineProp.TryGetInt32(out var line))
        {
            firstChangedLine = line;
        }
        patch = GetString(details, "patch");
    }

    private static string? JoinEditOld(List<KeyValuePair<string, string>>? edits) =>
        edits is { Count: > 0 } ? string.Join("\n", edits.Select(static e => e.Key)) : "";

    private static string? JoinEditNew(List<KeyValuePair<string, string>>? edits) =>
        edits is { Count: > 0 } ? string.Join("\n", edits.Select(static e => e.Value)) : "";

    private static int CountLineAt(string text, int charIndex)
    {
        var line = 1;
        for (var i = 0; i < charIndex && i < text.Length; i++)
        {
            if (text[i] == '\n') line++;
        }
        return line;
    }

    private static string? GetString(JsonElement? element, string propertyName) =>
        element is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int? TryGetPositiveInt(JsonElement? args, string propertyName)
    {
        if (args is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty(propertyName, out var prop)
            || prop.ValueKind != JsonValueKind.Number
            || !prop.TryGetInt32(out var value)
            || value <= 0)
        {
            return null;
        }
        return value;
    }
}

