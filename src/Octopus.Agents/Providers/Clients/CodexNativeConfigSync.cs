using System.Globalization;
using System.Text;
using Octopus.Agents.Providers.Takeover.Editing;
using Octopus.Agents.Signals;
using Octopus.Storage;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace Octopus.Agents.Providers;

internal readonly record struct CodexNativeContextSettings(int? ModelContextWindow, int? ModelAutoCompactTokenLimit);

/// <summary>
/// Keeps Octopus's isolated Codex <c>config.toml</c> overlays and MCP configs aligned with the user's native
/// <c>~/.codex/config.toml</c>—in particular rotating Computer Use (<c>node_repl</c>) pipe addresses such as
/// <c>SKY_CUA_NATIVE_PIPE_DIRECTORY</c> on Windows.
/// </summary>
public static class CodexNativeConfigSync
{
    public const string SkyCuaNativePipeDirectoryEnv = "SKY_CUA_NATIVE_PIPE_DIRECTORY";
    internal const string ManagedHeaderPrefix = "# Managed by Octopus";
    internal const string NativeSectionsMarker = "# --- Native ~/.codex/config.toml sections (synced by Octopus) ---";
    private const string WindowsComputerUsePipePrefix = "codex-computer-use-";

    public static string NativeConfigPath(string? userHome = null)
    {
        var home = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome;
        return Path.Combine(home, ".codex", "config.toml");
    }

    /// <summary>
    /// Reads explicit top-level <c>model_context_window</c> and <c>model_auto_compact_token_limit</c> settings from
    /// the user's native <c>~/.codex/config.toml</c>.
    /// </summary>
    internal static CodexNativeContextSettings TryReadNativeContextSettings(string nativeConfigPath)
    {
        if (string.IsNullOrWhiteSpace(nativeConfigPath) || !File.Exists(nativeConfigPath))
        {
            return default;
        }

        try
        {
            var values = MiniToml.Parse(File.ReadAllText(nativeConfigPath));
            var contextWindow = values.TryGetValue("model_context_window", out var rawWindow)
                && TryParsePositiveTomlInt(rawWindow, out var parsedWindow)
                ? parsedWindow
                : (int?)null;
            var autoCompactLimit = values.TryGetValue("model_auto_compact_token_limit", out var rawCompact)
                && TryParsePositiveTomlInt(rawCompact, out var parsedCompact)
                ? parsedCompact
                : (int?)null;
            return new CodexNativeContextSettings(contextWindow, autoCompactLimit);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private static bool TryParsePositiveTomlInt(object? raw, out int value)
    {
        var text = raw switch
        {
            MiniToml.Raw scalar => scalar.Text,
            string str => str,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(text))
        {
            value = 0;
            return false;
        }

        var normalized = text.Trim().Replace("_", string.Empty, StringComparison.Ordinal);
        if (int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            value = parsed;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>Reads <c>[mcp_servers.node_repl.env].SKY_CUA_NATIVE_PIPE_DIRECTORY</c> (or any MCP server env entry with that key) from a Codex <c>config.toml</c>.</summary>
    public static string? TryReadSkyCuaPipe(string configTomlPath)
    {
        if (string.IsNullOrWhiteSpace(configTomlPath) || !File.Exists(configTomlPath))
        {
            return null;
        }

        try
        {
            return TryReadSkyCuaPipeFromText(File.ReadAllText(configTomlPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? TryReadSkyCuaPipeFromText(string? tomlText)
    {
        if (string.IsNullOrWhiteSpace(tomlText))
        {
            return null;
        }

        var values = MiniToml.Parse(tomlText);
        if (values.TryGetValue($"mcp_servers.node_repl.env.{SkyCuaNativePipeDirectoryEnv}", out var direct)
            && direct is string directStr
            && !string.IsNullOrWhiteSpace(directStr))
        {
            return directStr.Trim();
        }

        var suffix = $".env.{SkyCuaNativePipeDirectoryEnv}";
        foreach (var (key, val) in values)
        {
            if (key.StartsWith("mcp_servers.", StringComparison.Ordinal)
                && key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && val is string str
                && !string.IsNullOrWhiteSpace(str))
            {
                return str.Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the live <c>SKY_CUA_NATIVE_PIPE_DIRECTORY</c> value. On Windows, when the configured value points to
    /// a <c>\\.\pipe\codex-computer-use-*</c> pipe that no longer exists and exactly one active pipe with that prefix
    /// is present, returns the live pipe address; otherwise preserves <paramref name="configuredValue"/>.
    /// </summary>
    public static string? ResolveLiveSkyCuaPipe(
        string? configuredValue,
        Func<IReadOnlyList<string>>? enumerateWindowsPipes = null)
    {
        if (string.IsNullOrWhiteSpace(configuredValue))
        {
            return null;
        }

        var trimmed = configuredValue.Trim();
        if (!TryParseWindowsComputerUsePipe(trimmed, out var prefix, out var configuredPipeName, out var trailingSep))
        {
            return trimmed;
        }

        var rawActive = (enumerateWindowsPipes ?? EnumerateActiveWindowsComputerUsePipes)();
        if (rawActive is null || rawActive.Count == 0)
        {
            return trimmed;
        }

        var activeNames = new List<string>(rawActive.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in rawActive)
        {
            var name = ExtractPipeName(entry);
            if (!string.IsNullOrWhiteSpace(name)
                && name.StartsWith(WindowsComputerUsePipePrefix, StringComparison.OrdinalIgnoreCase)
                && seen.Add(name))
            {
                activeNames.Add(name);
            }
        }

        if (activeNames.Count == 0)
        {
            return trimmed;
        }

        if (seen.Contains(configuredPipeName))
        {
            return trimmed;
        }

        return activeNames.Count == 1 ? prefix + activeNames[0] + trailingSep : trimmed;
    }

    /// <summary>Reads <c>SKY_CUA_NATIVE_PIPE_DIRECTORY</c> from native <c>~/.codex/config.toml</c> and applies live Windows pipe resolution.</summary>
    public static string? ResolveEffectiveSkyCuaPipe(
        string nativeConfigPath,
        Func<IReadOnlyList<string>>? enumerateWindowsPipes = null) =>
        ResolveLiveSkyCuaPipe(TryReadSkyCuaPipe(nativeConfigPath), enumerateWindowsPipes);

    /// <summary>True when a tool output or error string matches a Codex Computer Use (<c>node_repl</c>) stale/missing native pipe failure.</summary>
    public static bool IsComputerUsePipeError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("Computer Use native pipe is unavailable", StringComparison.OrdinalIgnoreCase)
            || text.Contains("failed to connect native pipe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Extracts non-credential sections (<c>[mcp_servers.*]</c>, <c>[projects.*]</c>) from the user's native
    /// <c>~/.codex/config.toml</c>, patching <c>SKY_CUA_NATIVE_PIPE_DIRECTORY</c> when a live Windows pipe replacement is resolved.
    /// </summary>
    internal static string ExtractSafeSections(
        string nativeConfigPath,
        Func<IReadOnlyList<string>>? enumerateWindowsPipes = null)
    {
        if (string.IsNullOrWhiteSpace(nativeConfigPath) || !File.Exists(nativeConfigPath))
        {
            return "";
        }

        try
        {
            var rawText = File.ReadAllText(nativeConfigPath);
            var extracted = ExtractSafeSectionsFromText(rawText);
            if (string.IsNullOrWhiteSpace(extracted))
            {
                return "";
            }

            var rawPipe = TryReadSkyCuaPipeFromText(extracted);
            var livePipe = ResolveLiveSkyCuaPipe(rawPipe, enumerateWindowsPipes);
            if (!string.IsNullOrWhiteSpace(livePipe)
                && !string.Equals(rawPipe, livePipe, StringComparison.Ordinal))
            {
                extracted = PatchSkyCuaPipeInToml(extracted, livePipe);
            }

            return extracted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    internal static string ExtractSafeSectionsFromText(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return "";
        }

        // Prefer AST-based extraction so nested arrays (e.g. `["--flag"]`) or bracketed lines inside
        // multiline strings never prematurely end a [mcp_servers.*] or [projects.*] table.
        var doc = SyntaxParser.Parse(rawText);
        if (!doc.HasErrors)
        {
            var sb = new StringBuilder();
            foreach (var table in doc.Tables)
            {
                var segments = NameSegments(table);
                if (segments.Count == 0
                    || (!string.Equals(segments[0], "mcp_servers", StringComparison.Ordinal)
                        && !string.Equals(segments[0], "projects", StringComparison.Ordinal)))
                {
                    continue;
                }

                var start = table.Span.Offset;
                var end = Math.Min(rawText.Length, table.Span.Offset + table.Span.Length);
                if (end <= start)
                {
                    continue;
                }

                var slice = rawText[start..end].Trim('\r', '\n');
                if (slice.Length == 0)
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                sb.AppendLine(slice);
            }

            return sb.ToString();
        }

        // Fallback for partially invalid user TOML files: scan line-by-line by table header.
        var fallback = new StringBuilder();
        var keep = false;
        using var reader = new StringReader(rawText);
        while (reader.ReadLine() is { } rawLine)
        {
            var header = StripTomlComment(rawLine).Trim();
            if (header.StartsWith('[') && header.EndsWith(']'))
            {
                keep = IsSafeCodexTableHeader(header);
            }
            if (keep)
            {
                fallback.AppendLine(rawLine);
            }
        }

        return fallback.ToString();
    }

    /// <summary>
    /// Refreshes the native <c>[mcp_servers.*]</c> / <c>[projects.*]</c> sections of an Octopus-managed isolated
    /// <c>CODEX_HOME/config.toml</c> in place while leaving Octopus's provider header untouched.
    /// </summary>
    public static bool SyncIsolatedCodexConfig(
        string isolatedCodexHome,
        string nativeConfigPath,
        Func<IReadOnlyList<string>>? enumerateWindowsPipes = null)
    {
        if (string.IsNullOrWhiteSpace(isolatedCodexHome) || string.IsNullOrWhiteSpace(nativeConfigPath))
        {
            return false;
        }

        var configPath = Path.Combine(isolatedCodexHome, "config.toml");
        if (!File.Exists(configPath))
        {
            return false;
        }

        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(Path.GetFullPath(configPath), Path.GetFullPath(nativeConfigPath), pathComparer))
        {
            return false;
        }

        string existing;
        try
        {
            existing = File.ReadAllText(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (!existing.StartsWith(ManagedHeaderPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var managedHeader = ExtractManagedHeader(existing);
        var nativeContext = TryReadNativeContextSettings(nativeConfigPath);
        managedHeader = SyncTopLevelContextSettings(managedHeader, nativeContext);
        var preserved = ExtractSafeSections(nativeConfigPath, enumerateWindowsPipes);
        var updated = ComposeManagedConfig(managedHeader, preserved);
        if (string.Equals(existing, updated, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            AtomicFile.WriteAllText(configPath, updated);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// When <paramref name="environment"/> points <c>CODEX_HOME</c> at an Octopus-managed isolated directory, refreshes
    /// its <c>config.toml</c> from native <c>~/.codex/config.toml</c> before launching or reconnecting Codex.
    /// </summary>
    public static bool TryRefreshManagedCodexHome(
        IReadOnlyDictionary<string, string>? environment,
        string? userHome = null,
        Func<IReadOnlyList<string>>? enumerateWindowsPipes = null)
    {
        var codexHome = ResolveEnvValue(environment, "CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            return false;
        }

        return SyncIsolatedCodexConfig(codexHome, NativeConfigPath(userHome), enumerateWindowsPipes);
    }

    private static string SyncTopLevelContextSettings(string managedHeader, CodexNativeContextSettings settings)
    {
        var updated = UpsertTopLevelIntKey(managedHeader, "model_context_window", settings.ModelContextWindow);
        return UpsertTopLevelIntKey(updated, "model_auto_compact_token_limit", settings.ModelAutoCompactTokenLimit);
    }

    private static string UpsertTopLevelIntKey(string managedHeader, string key, int? value)
    {
        var newline = managedHeader.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = managedHeader.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var firstTableIndex = lines.FindIndex(static line => StripTomlComment(line).TrimStart().StartsWith('['));
        var topLevelEnd = firstTableIndex >= 0 ? firstTableIndex : lines.Count;
        var existingIndex = -1;
        for (var i = 0; i < topLevelEnd; i++)
        {
            var trimmed = StripTomlComment(lines[i]).Trim();
            if (trimmed.StartsWith(key, StringComparison.Ordinal)
                && trimmed.Length > key.Length
                && trimmed[key.Length..].TrimStart().StartsWith('='))
            {
                existingIndex = i;
                break;
            }
        }

        if (value is > 0)
        {
            var formatted = string.Create(CultureInfo.InvariantCulture, $"{key} = {value.Value}");
            if (existingIndex >= 0)
            {
                if (string.Equals(lines[existingIndex], formatted, StringComparison.Ordinal))
                {
                    return managedHeader;
                }
                lines[existingIndex] = formatted;
            }
            else
            {
                var insertAt = topLevelEnd;
                while (insertAt > 0 && string.IsNullOrWhiteSpace(lines[insertAt - 1]))
                {
                    insertAt--;
                }
                lines.Insert(insertAt, formatted);
            }
        }
        else if (existingIndex >= 0)
        {
            lines.RemoveAt(existingIndex);
        }
        else
        {
            return managedHeader;
        }

        return string.Join(newline, lines);
    }

    internal static string ComposeManagedConfig(string managedHeader, string preservedNativeSections)
    {
        var sb = new StringBuilder();
        var trimmedHeader = managedHeader.TrimEnd('\r', '\n');
        sb.AppendLine(trimmedHeader);
        if (!string.IsNullOrWhiteSpace(preservedNativeSections))
        {
            sb.AppendLine();
            sb.AppendLine(NativeSectionsMarker);
            sb.Append(preservedNativeSections);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Surgically replaces any <c>SKY_CUA_NATIVE_PIPE_DIRECTORY</c> value under <c>mcp_servers.*.env</c> in
    /// <paramref name="toml"/> (supporting standard sub-tables, dotted keys, quoted server names, and inline tables).
    /// </summary>
    internal static string PatchSkyCuaPipeInToml(string toml, string newPipeValue)
    {
        if (string.IsNullOrEmpty(toml) || string.IsNullOrWhiteSpace(newPipeValue))
        {
            return toml;
        }

        var doc = SyntaxParser.Parse(toml);
        if (doc.HasErrors)
        {
            return toml;
        }

        var spans = new List<(int Offset, int Length)>();

        foreach (var kv in doc.KeyValues)
        {
            CollectSkyCuaSpans([], kv, spans);
        }

        foreach (var table in doc.Tables)
        {
            var tableSegments = NameSegments(table);
            if (tableSegments.Count == 0 || !string.Equals(tableSegments[0], "mcp_servers", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var item in table.Items)
            {
                CollectSkyCuaSpans(tableSegments, item, spans);
            }
        }

        if (spans.Count == 0)
        {
            return toml;
        }

        var replacement = TomlValueText.ForString(newPipeValue);
        var updated = toml;
        foreach (var (offset, length) in spans.OrderByDescending(static s => s.Offset))
        {
            updated = TextTool.Splice(updated, offset, offset + length, replacement);
        }

        return SyntaxParser.Parse(updated).HasErrors ? toml : updated;
    }

    private static void CollectSkyCuaSpans(
        IReadOnlyList<string> prefixSegments,
        KeyValueSyntax kv,
        List<(int Offset, int Length)> spans)
    {
        var full = new List<string>(prefixSegments.Count + 4);
        full.AddRange(prefixSegments);
        full.AddRange(KeySegments(kv.Key));

        if (full.Count >= 4
            && string.Equals(full[0], "mcp_servers", StringComparison.Ordinal)
            && string.Equals(full[^2], "env", StringComparison.Ordinal)
            && string.Equals(full[^1], SkyCuaNativePipeDirectoryEnv, StringComparison.OrdinalIgnoreCase)
            && kv.Value is { } valueNode)
        {
            spans.Add((valueNode.Span.Offset, valueNode.Span.Length));
            return;
        }

        if (full.Count >= 3
            && string.Equals(full[0], "mcp_servers", StringComparison.Ordinal)
            && string.Equals(full[^1], "env", StringComparison.Ordinal)
            && kv.Value is InlineTableSyntax inlineTable)
        {
            foreach (var inlineItem in inlineTable.Items)
            {
                if (inlineItem.KeyValue is { } innerKv)
                {
                    CollectSkyCuaSpans(full, innerKv, spans);
                }
            }
        }
    }

    private static string ExtractManagedHeader(string existing)
    {
        var markerIndex = existing.IndexOf(NativeSectionsMarker, StringComparison.Ordinal);
        if (markerIndex >= 0)
        {
            return existing[..markerIndex].TrimEnd('\r', '\n');
        }

        // Legacy Octopus overlay files predate NativeSectionsMarker: keep everything outside the mirrored
        // [mcp_servers.*] and [projects.*] sections.
        var sb = new StringBuilder();
        var skipping = false;
        using var reader = new StringReader(existing);
        while (reader.ReadLine() is { } rawLine)
        {
            var header = StripTomlComment(rawLine).Trim();
            if (header.StartsWith('[') && header.EndsWith(']'))
            {
                skipping = IsSafeCodexTableHeader(header);
            }

            if (!skipping)
            {
                sb.AppendLine(rawLine);
            }
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    internal static bool IsSafeCodexTableHeader(string trimmedHeader)
    {
        if (!trimmedHeader.StartsWith('[') || !trimmedHeader.EndsWith(']'))
        {
            return false;
        }

        var inner = trimmedHeader.StartsWith("[[", StringComparison.Ordinal) && trimmedHeader.EndsWith("]]", StringComparison.Ordinal)
            ? trimmedHeader[2..^2].Trim()
            : trimmedHeader[1..^1].Trim();
        if (inner.Length == 0)
        {
            return false;
        }

        string firstSegment;
        if (inner[0] == '"')
        {
            var endQuote = inner.IndexOf('"', 1);
            if (endQuote <= 1) return false;
            firstSegment = inner[1..endQuote];
        }
        else if (inner[0] == '\'')
        {
            var endQuote = inner.IndexOf('\'', 1);
            if (endQuote <= 1) return false;
            firstSegment = inner[1..endQuote];
        }
        else
        {
            var dotIdx = inner.IndexOf('.');
            firstSegment = (dotIdx >= 0 ? inner[..dotIdx] : inner).Trim();
        }

        return string.Equals(firstSegment, "mcp_servers", StringComparison.Ordinal)
            || string.Equals(firstSegment, "projects", StringComparison.Ordinal);
    }

    internal static string StripTomlComment(string line)
    {
        var inDouble = false;
        var inSingle = false;
        var escaped = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inDouble)
            {
                if (escaped) { escaped = false; continue; }
                if (ch == '\\') { escaped = true; continue; }
                if (ch == '"') inDouble = false;
            }
            else if (inSingle)
            {
                if (ch == '\'') inSingle = false;
            }
            else
            {
                if (ch == '"') inDouble = true;
                else if (ch == '\'') inSingle = true;
                else if (ch == '#') return line[..i];
            }
        }

        return line;
    }

    private static bool TryParseWindowsComputerUsePipe(
        string value,
        out string prefix,
        out string pipeName,
        out string trailingSeparator)
    {
        foreach (var candidatePrefix in new[] { @"\\.\pipe\", @"\\?\pipe\", "//./pipe/", "//?/pipe/" })
        {
            if (value.StartsWith(candidatePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = value[candidatePrefix.Length..];
                var sep = "";
                if (rest.EndsWith('\\') || rest.EndsWith('/'))
                {
                    sep = rest[^1..];
                    rest = rest[..^1];
                }

                if (rest.StartsWith(WindowsComputerUsePipePrefix, StringComparison.OrdinalIgnoreCase)
                    && rest.Length > WindowsComputerUsePipePrefix.Length
                    && rest.IndexOfAny(['\\', '/']) < 0)
                {
                    prefix = value[..candidatePrefix.Length];
                    pipeName = rest;
                    trailingSeparator = sep;
                    return true;
                }
            }
        }

        prefix = "";
        pipeName = "";
        trailingSeparator = "";
        return false;
    }

    private static string ExtractPipeName(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return "";
        }

        var trimmed = entry.Trim();
        var lastSep = trimmed.LastIndexOfAny(['\\', '/']);
        return lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
    }

    private static IReadOnlyList<string> EnumerateActiveWindowsComputerUsePipes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(@"\\.\pipe\", WindowsComputerUsePipePrefix + "*")
                .Select(ExtractPipeName)
                .Where(static n => !string.IsNullOrWhiteSpace(n))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? ResolveEnvValue(IReadOnlyDictionary<string, string>? env, string key)
    {
        if (env is null || env.Count == 0)
        {
            return null;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var (k, v) in env)
        {
            if (comparer.Equals(k, key) && !string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }

        return null;
    }

    private static List<string> NameSegments(TableSyntaxBase t)
    {
        var list = new List<string>();
        if (t.Name?.Key is not null) list.Add(Unquote(t.Name.Key.ToString().Trim()));
        if (t.Name is not null)
        {
            foreach (var d in t.Name.DotKeys)
            {
                if (d.Key is not null) list.Add(Unquote(d.Key.ToString().Trim()));
            }
        }

        return list;
    }

    private static List<string> KeySegments(KeySyntax? key)
    {
        var list = new List<string>();
        if (key?.Key is not null) list.Add(Unquote(key.Key.ToString().Trim()));
        if (key is not null)
        {
            foreach (var d in key.DotKeys)
            {
                if (d.Key is not null) list.Add(Unquote(d.Key.ToString().Trim()));
            }
        }

        return list;
    }

    private static string Unquote(string key) =>
        key.Length >= 2 && ((key[0] == '"' && key[^1] == '"') || (key[0] == '\'' && key[^1] == '\''))
            ? key[0] == '"'
                ? key[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal)
                : key[1..^1]
            : key;
}

/// <summary>
/// Watches the user's native <c>~/.codex/config.toml</c> and mirrors updated <c>[mcp_servers.*]</c> /
/// <c>[projects.*]</c> sections into every existing Octopus-managed isolated <c>CODEX_HOME</c> so Codex restarts and
/// Computer Use pipe rotations propagate immediately to disk.
/// </summary>
public sealed class CodexNativeConfigWatcher : IDisposable
{
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(200);

    private readonly ProviderMaterializer _materializer;
    private readonly string _nativeCodexDir;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private bool _disposed;

    public CodexNativeConfigWatcher(
        ProviderMaterializer materializer,
        string? userHome = null,
        TimeSpan? debounce = null)
    {
        _materializer = materializer;
        var home = string.IsNullOrWhiteSpace(userHome)
            ? materializer.NativeHome
            : userHome;
        _nativeCodexDir = Path.Combine(home, ".codex");
        _debounce = debounce ?? DefaultDebounce;
    }

    /// <summary>Raised after a native <c>~/.codex/config.toml</c> change updates one or more isolated Codex overlays.</summary>
    public event EventHandler? Synced;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _watcher is not null || !Directory.Exists(_nativeCodexDir))
            {
                return;
            }

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(_nativeCodexDir, "*")
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
                };
                watcher.Changed += OnFileEvent;
                watcher.Created += OnFileEvent;
                watcher.Renamed += OnRenamedEvent;
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
                watcher = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                watcher?.Dispose();
                return;
            }
        }

        TrySyncNow();
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (IsNativeConfigFile(e.FullPath))
        {
            ScheduleSync();
        }
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (IsNativeConfigFile(e.FullPath) || IsNativeConfigFile(e.OldFullPath))
        {
            ScheduleSync();
        }
    }

    private static bool IsNativeConfigFile(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && string.Equals(Path.GetFileName(path), "config.toml", StringComparison.OrdinalIgnoreCase);

    private void ScheduleSync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _debounceTimer ??= new Timer(static state => ((CodexNativeConfigWatcher)state!).TrySyncNow(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            try
            {
                _debounceTimer.Change(_debounce, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void TrySyncNow()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (_materializer.SyncAllIsolatedCodexConfigs() > 0)
            {
                Synced?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        Timer? timer;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            watcher = _watcher;
            _watcher = null;
            timer = _debounceTimer;
            _debounceTimer = null;
        }

        try { timer?.Dispose(); } catch (ObjectDisposedException) { }
        try
        {
            if (watcher is not null)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }
}
