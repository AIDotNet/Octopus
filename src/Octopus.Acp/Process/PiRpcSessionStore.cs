using System.Globalization;
using System.Text;
using System.Text.Json;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Process;

/// <summary>Locates and lists Pi <c>.jsonl</c> session files without depending on ACP session/list support.</summary>
internal static class PiRpcSessionStore
{
    internal const int DefaultPageSize = 50;

    private const int MaxTitleLength = 100;
    private const int MaxSummaryLength = 180;

    private static readonly EnumerationOptions FileEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MaxRecursionDepth = 3,
    };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string ResolveSessionRoot(AcpLaunchPlan plan)
    {
        for (var i = 0; i < plan.Arguments.Count; i++)
        {
            var arg = plan.Arguments[i];
            if (string.Equals(arg, "--session-dir", StringComparison.Ordinal)
                && i + 1 < plan.Arguments.Count
                && !string.IsNullOrWhiteSpace(plan.Arguments[i + 1]))
            {
                return NormalizeAbsolutePath(ExpandHome(plan.Arguments[i + 1].Trim()), plan.WorkingDirectory);
            }
            if (arg.StartsWith("--session-dir=", StringComparison.Ordinal))
            {
                var inline = arg["--session-dir=".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(inline))
                {
                    return NormalizeAbsolutePath(ExpandHome(inline), plan.WorkingDirectory);
                }
            }
        }

        if (TryGetEnv(plan, "PI_CODING_AGENT_SESSION_DIR", out var envSessionDir) && !string.IsNullOrWhiteSpace(envSessionDir))
        {
            return NormalizeAbsolutePath(ExpandHome(envSessionDir.Trim()), plan.WorkingDirectory);
        }

        var agentDir = ResolveAgentDir(plan);
        var settingsPath = Path.Combine(agentDir, "settings.json");
        try
        {
            if (File.Exists(settingsPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && Str(doc.RootElement, "sessionDir") is { } configured
                    && !string.IsNullOrWhiteSpace(configured))
                {
                    var expanded = ExpandHome(configured.Trim());
                    return Path.IsPathRooted(expanded)
                        ? Path.GetFullPath(expanded)
                        : Path.GetFullPath(expanded, agentDir);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return Path.Combine(agentDir, "sessions");
    }

    internal static Task<AcpSessionListResult> ListSessionsAsync(
        AcpLaunchPlan plan,
        string? workingDirectory,
        string? cursor,
        CancellationToken cancellationToken) =>
        Task.Run(() => ListSessions(plan, workingDirectory, cursor, cancellationToken), cancellationToken);

    internal static string? TryFindSessionFile(AcpLaunchPlan plan, string sessionId, string? workingDirectory) =>
        TryFindSessionFileCore(plan, sessionId, workingDirectory);

    internal static string? TryFindSessionFileAnyCwd(AcpLaunchPlan plan, string sessionId) =>
        TryFindSessionFileCore(plan, sessionId, workingDirectory: null);

    private static AcpSessionListResult ListSessions(
        AcpLaunchPlan plan,
        string? workingDirectory,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var root = ResolveSessionRoot(plan);
        var byId = new Dictionary<string, AcpSessionInfo>(StringComparer.Ordinal);
        foreach (var file in EnumerateSessionFiles(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = ScanSessionFile(file, workingDirectory, cancellationToken);
            if (info is null) continue;

            if (byId.TryGetValue(info.SessionId, out var existing))
            {
                var newSort = info.UpdatedAt ?? info.CreatedAt ?? DateTimeOffset.MinValue;
                var oldSort = existing.UpdatedAt ?? existing.CreatedAt ?? DateTimeOffset.MinValue;
                if (newSort > oldSort) byId[info.SessionId] = info;
            }
            else
            {
                byId[info.SessionId] = info;
            }
        }

        var sorted = byId.Values
            .OrderByDescending(static s => s.UpdatedAt ?? s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
        var offset = 0;
        if (!string.IsNullOrWhiteSpace(cursor)
            && int.TryParse(cursor.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 0)
        {
            offset = parsed;
        }

        var page = sorted.Skip(offset).Take(DefaultPageSize).ToList();
        var nextCursor = (long)offset + page.Count < sorted.Count
            ? (offset + page.Count).ToString(CultureInfo.InvariantCulture)
            : null;
        return new AcpSessionListResult { Sessions = page, NextCursor = nextCursor };
    }

    private static string? TryFindSessionFileCore(AcpLaunchPlan plan, string sessionId, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var id = sessionId.Trim();
        if (id.Contains('/') || id.Contains('\\') || id.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(id))
            {
                return Path.GetFullPath(id);
            }
        }

        string? bestFile = null;
        var bestWrite = DateTimeOffset.MinValue;
        foreach (var file in EnumerateSessionFiles(ResolveSessionRoot(plan)))
        {
            try
            {
                if (!HeaderMatches(file, id, workingDirectory)) continue;
                var write = new FileInfo(file).LastWriteTimeUtc;
                if (bestFile is null || write > bestWrite)
                {
                    bestFile = Path.GetFullPath(file);
                    bestWrite = write;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return bestFile;
    }

    private static IEnumerable<string> EnumerateSessionFiles(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return [];
        try
        {
            return Directory.EnumerateFiles(root, "*.jsonl", FileEnumerationOptions).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool HeaderMatches(string file, string sessionId, string? workingDirectory)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || Str(root, "type") != "session") return false;
                if (!string.Equals(Str(root, "id"), sessionId, StringComparison.OrdinalIgnoreCase)) return false;
                return string.IsNullOrWhiteSpace(workingDirectory) || SamePath(Str(root, "cwd"), workingDirectory);
            }
            catch (JsonException)
            {
            }
        }
        return false;
    }

    private static AcpSessionInfo? ScanSessionFile(string path, string? workingDirectory, CancellationToken cancellationToken)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            string? sessionId = null;
            string? cwd = null;
            string? sessionName = null;
            string? firstUserTitle = null;
            string? lastAssistant = null;
            string? model = null;
            DateTimeOffset? createdAt = null;
            DateTimeOffset? lastMessageAt = null;
            var messageCount = 0;
            var lineIndex = 0;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineIndex++;
                if (string.IsNullOrWhiteSpace(line) || line[0] != '{') continue;

                JsonDocument? parsedDoc;
                try
                {
                    parsedDoc = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }
                using var doc = parsedDoc;

                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = Str(root, "type");

                if (lineIndex == 1 || sessionId is null)
                {
                    if (type != "session" || string.IsNullOrWhiteSpace(Str(root, "id"))) return null;
                    sessionId = Str(root, "id")!.Trim();
                    cwd = Str(root, "cwd");
                    if (!string.IsNullOrWhiteSpace(workingDirectory) && !SamePath(cwd, workingDirectory))
                    {
                        return null;
                    }
                    createdAt = ParseTime(Str(root, "timestamp"));
                    continue;
                }

                switch (type)
                {
                    case "session_info":
                        if (Str(root, "name") is { } name && !string.IsNullOrWhiteSpace(name))
                        {
                            sessionName = name.Trim();
                        }
                        break;
                    case "model_change":
                    {
                        var provider = Str(root, "provider");
                        var modelId = Str(root, "modelId");
                        if (!string.IsNullOrWhiteSpace(modelId))
                        {
                            model = !string.IsNullOrWhiteSpace(provider)
                                ? $"{provider.Trim()}/{modelId.Trim()}"
                                : modelId.Trim();
                        }
                        break;
                    }
                    case "message":
                    {
                        if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) break;
                        var role = Str(msg, "role");
                        if (role is not ("user" or "assistant" or "toolResult")) break;
                        messageCount++;
                        if ((ParseTimeProp(root, "timestamp") ?? ParseTimeProp(msg, "timestamp")) is { } ts)
                        {
                            lastMessageAt = ts;
                        }

                        var text = ExtractMessageText(msg);
                        if (string.IsNullOrWhiteSpace(text)) break;
                        text = text.Trim();
                        if (role == "user")
                        {
                            firstUserTitle ??= Truncate(text, MaxTitleLength);
                        }
                        else if (role == "assistant")
                        {
                            lastAssistant = Truncate(text, MaxSummaryLength);
                        }
                        break;
                    }
                }
            }

            if (sessionId is null) return null;
            var updatedAt = lastMessageAt ?? createdAt ?? new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);

            return new AcpSessionInfo
            {
                SessionId = sessionId,
                Cwd = cwd,
                Title = sessionName ?? firstUserTitle ?? sessionId,
                Summary = lastAssistant,
                SummaryRole = lastAssistant is not null ? "assistant" : null,
                Model = model,
                MessageCount = messageCount,
                CreatedAt = createdAt,
                UpdatedAt = updatedAt,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ResolveAgentDir(AcpLaunchPlan plan)
    {
        if (TryGetEnv(plan, "PI_CODING_AGENT_DIR", out var envAgentDir) && !string.IsNullOrWhiteSpace(envAgentDir))
        {
            return Path.GetFullPath(ExpandHome(envAgentDir.Trim()));
        }
        var home = ResolveHome(plan);
        return Path.Combine(home, ".pi", "agent");
    }

    private static string ResolveHome(AcpLaunchPlan plan)
    {
        if (TryGetEnv(plan, "HOME", out var home) && !string.IsNullOrWhiteSpace(home)) return ExpandHome(home.Trim());
        if (TryGetEnv(plan, "USERPROFILE", out var profile) && !string.IsNullOrWhiteSpace(profile)) return ExpandHome(profile.Trim());
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static bool TryGetEnv(AcpLaunchPlan plan, string key, out string value)
    {
        value = "";
        foreach (var unset in plan.UnsetEnvironment)
        {
            if (string.Equals(unset, key, StringComparison.OrdinalIgnoreCase)) return false;
        }
        foreach (var (k, v) in plan.Environment)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }
        return false;
    }

    private static string ExpandHome(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home)) return Path.Combine(home, path[2..]);
        }
        return path;
    }

    private static string NormalizeAbsolutePath(string path, string? baseDirectory) =>
        Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : string.IsNullOrWhiteSpace(baseDirectory)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(path, baseDirectory);

    private static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return string.Equals(NormalizeComparablePath(a), NormalizeComparablePath(b), PathComparison);
    }

    private static string NormalizeComparablePath(string path)
    {
        var trimmed = path.Trim();
        if (OperatingSystem.IsWindows()) trimmed = trimmed.Replace('/', '\\');
        if (trimmed.Length <= 1) return trimmed;
        var withoutTrailing = trimmed.TrimEnd('/', '\\');
        return withoutTrailing.Length == 0 ? trimmed[..1] : withoutTrailing;
    }

    private static string? ExtractMessageText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;

        StringBuilder? sb = null;
        foreach (var block in content.EnumerateArray())
        {
            string? piece = null;
            if (block.ValueKind == JsonValueKind.String)
            {
                piece = block.GetString();
            }
            else if (block.ValueKind == JsonValueKind.Object)
            {
                var blockType = Str(block, "type");
                if (blockType is "text" or "output_text" or "input_text" or null)
                {
                    piece = Str(block, "text");
                }
            }
            if (string.IsNullOrWhiteSpace(piece)) continue;
            sb ??= new StringBuilder();
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(piece.Trim());
        }
        return sb?.ToString();
    }

    private static string? Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max].TrimEnd();

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static DateTimeOffset? ParseTimeProp(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.String) return ParseTime(prop.GetString());
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var num) && num > 0)
        {
            try
            {
                return num >= 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(num)
                    : DateTimeOffset.FromUnixTimeSeconds(num);
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }
        return null;
    }

    private static DateTimeOffset? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, styles, out var dto))
        {
            return dto;
        }
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) && num > 0)
        {
            try
            {
                return num >= 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(num)
                    : DateTimeOffset.FromUnixTimeSeconds(num);
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }
        return null;
    }
}
