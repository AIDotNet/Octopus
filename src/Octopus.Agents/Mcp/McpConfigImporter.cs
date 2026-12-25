using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Signals;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;

namespace Octopus.Agents.Mcp;

/// <summary>Result of parsing an MCP JSON or TOML configuration snippet.</summary>
public sealed record McpImportParseResult(
    IReadOnlyList<McpServerRecord> Servers,
    IReadOnlyList<string> Warnings,
    string? Error = null);

/// <summary>One MCP server discovered from a locally installed AI tool configuration file.</summary>
public sealed record McpDiscoveredServer(
    string SourceId,
    string SourceLabel,
    string SourcePath,
    McpServerRecord Record);

/// <summary>
/// NativeAOT-safe parser, local-tool auto-discoverer, standard JSON exporter, and tool schema sample generator
/// for <see cref="McpServerRecord"/> entries.
/// </summary>
public static class McpConfigImporter
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly string[] SensitiveKeyTokens =
    [
        "TOKEN",
        "SECRET",
        "KEY",
        "PASSWORD",
        "PASSWD",
        "AUTHORIZATION",
        "BEARER",
        "COOKIE",
        "CREDENTIAL",
        "AUTH",
    ];

    /// <summary>Returns true when an env var or HTTP header key likely holds a secret value.</summary>
    public static bool IsSensitiveKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        foreach (var token in SensitiveKeyTokens)
        {
            if (key.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Parses pasted MCP JSON in any common schema:
    /// Claude Desktop/Code/Cursor (<c>mcpServers</c>), VS Code (<c>servers</c>), OpenCode (<c>mcp</c>),
    /// a bare server map (<c>{ "my-mcp": { ... } }</c>), or a single server object (<c>{ "command": ... }</c>).
    /// </summary>
    public static McpImportParseResult ParseJson(string? rawJson, string? fallbackSingleName = null)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new McpImportParseResult([], [], "JSON input is empty.");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawJson.Trim(), documentOptions: LenientJsonOptions);
        }
        catch (JsonException ex)
        {
            return new McpImportParseResult([], [], $"Invalid JSON: {ex.Message}");
        }

        if (root is not JsonObject rootObj)
        {
            return new McpImportParseResult([], [], "Root JSON value must be an object.");
        }

        var servers = new List<McpServerRecord>();
        var warnings = new List<string>();

        if (TryGetObjectProperty(rootObj, "mcpServers", out var mcpServersObj))
        {
            ParseServerMap(mcpServersObj, servers, warnings);
        }
        else if (TryGetObjectProperty(rootObj, "servers", out var vsCodeServersObj))
        {
            ParseServerMap(vsCodeServersObj, servers, warnings);
        }
        else if (TryGetObjectProperty(rootObj, "mcp", out var openCodeMcpObj))
        {
            ParseServerMap(openCodeMcpObj, servers, warnings);
        }
        else if (LooksLikeSingleServerObject(rootObj))
        {
            var singleName = ReadString(rootObj, "name")
                ?? (string.IsNullOrWhiteSpace(fallbackSingleName) ? "custom-mcp" : fallbackSingleName.Trim());
            var parsed = ParseServerObject(singleName, rootObj, warnings);
            if (parsed is not null)
            {
                servers.Add(parsed);
            }
        }
        else
        {
            ParseServerMap(rootObj, servers, warnings);
        }

        if (servers.Count == 0 && warnings.Count == 0)
        {
            return new McpImportParseResult([], warnings, "No MCP server entries found in JSON.");
        }

        return new McpImportParseResult(servers, warnings);
    }

    /// <summary>Parses Codex CLI <c>config.toml</c> <c>[mcp_servers.*]</c> tables.</summary>
    public static McpImportParseResult ParseCodexToml(string? rawToml)
    {
        if (string.IsNullOrWhiteSpace(rawToml))
        {
            return new McpImportParseResult([], []);
        }

        var flat = MiniToml.Parse(rawToml);
        var byServer = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (fullKey, val) in flat)
        {
            if (!fullKey.StartsWith("mcp_servers.", StringComparison.Ordinal))
            {
                continue;
            }

            var rest = fullKey["mcp_servers.".Length..];
            var dotIdx = rest.IndexOf('.');
            if (dotIdx <= 0 || dotIdx >= rest.Length - 1)
            {
                continue;
            }

            var serverName = rest[..dotIdx];
            var propPath = rest[(dotIdx + 1)..];
            if (!byServer.TryGetValue(serverName, out var bag))
            {
                bag = new Dictionary<string, object?>(StringComparer.Ordinal);
                byServer[serverName] = bag;
            }

            bag[propPath] = val;
        }

        var servers = new List<McpServerRecord>();
        var warnings = new List<string>();
        foreach (var (name, bag) in byServer)
        {
            var record = BuildRecordFromTomlBag(name, bag, warnings);
            if (record is not null)
            {
                servers.Add(record);
            }
        }

        return new McpImportParseResult(servers, warnings);
    }

    /// <summary>
    /// Scans well-known local configuration files for Claude Desktop, Claude Code, Cursor, Windsurf,
    /// VS Code, Gemini CLI, OpenCode, and Codex CLI without modifying them.
    /// </summary>
    public static IReadOnlyList<McpDiscoveredServer> DiscoverLocalConfigs(
        string? homeDirectory = null,
        string? projectRoot = null,
        string? appDataDirectory = null)
    {
        var home = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
        var appData = string.IsNullOrWhiteSpace(appDataDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : appDataDirectory;

        var sources = BuildDiscoverySources(home, appData, projectRoot);
        var discovered = new List<McpDiscoveredServer>();
        var seenFilePaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var (sourceId, label, path, isToml, isProjectScope) in sources)
        {
            if (string.IsNullOrWhiteSpace(path) || !seenFilePaths.Add(path) || !File.Exists(path))
            {
                continue;
            }

            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var parsed = isToml ? ParseCodexToml(text) : ParseConfigFileJson(text);
            foreach (var rec in parsed.Servers)
            {
                if (string.Equals(BotCatalog.NormalizeMcpServerName(rec.Name), "octopus-collab", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (isProjectScope && !string.IsNullOrWhiteSpace(projectRoot))
                {
                    rec.Scope = McpScopes.Project;
                    rec.ProjectPath = projectRoot.Trim();
                }

                discovered.Add(new McpDiscoveredServer(sourceId, label, path, rec));
            }
        }

        return discovered;
    }

    /// <summary>Serializes a single <see cref="McpServerRecord"/> into standard <c>mcpServers</c> JSON.</summary>
    public static string ExportToStandardJson(McpServerRecord server, bool maskSecrets = false)
    {
        ArgumentNullException.ThrowIfNull(server);
        return ExportAllToStandardJson([server], maskSecrets);
    }

    /// <summary>Serializes multiple <see cref="McpServerRecord"/> entries into standard <c>mcpServers</c> JSON.</summary>
    public static string ExportAllToStandardJson(IEnumerable<McpServerRecord> servers, bool maskSecrets = false)
    {
        ArgumentNullException.ThrowIfNull(servers);
        var map = new JsonObject();
        foreach (var server in servers)
        {
            if (server is null || string.IsNullOrWhiteSpace(server.Name))
            {
                continue;
            }

            var key = server.Name.Trim();
            var entry = new JsonObject();
            var transport = McpTransportKinds.Normalize(server.Transport);
            if (transport == McpTransportKinds.Stdio)
            {
                entry["command"] = server.Command?.Trim() ?? "";
                var argsArr = new JsonArray();
                foreach (var arg in server.Args)
                {
                    argsArr.Add((JsonNode?)JsonValue.Create(arg));
                }

                entry["args"] = argsArr;
                if (server.Env.Count > 0)
                {
                    var envObj = new JsonObject();
                    foreach (var (k, v) in server.Env)
                    {
                        envObj[k] = maskSecrets && IsSensitiveKey(k) ? MaskValue(v) : v;
                    }

                    entry["env"] = envObj;
                }
            }
            else
            {
                entry["type"] = transport;
                entry["url"] = server.Url?.Trim() ?? "";
                if (server.Headers.Count > 0)
                {
                    var hdrObj = new JsonObject();
                    foreach (var (k, v) in server.Headers)
                    {
                        hdrObj[k] = maskSecrets && IsSensitiveKey(k) ? MaskValue(v) : v;
                    }

                    entry["headers"] = hdrObj;
                }
            }

            map[key] = entry;
        }

        var root = new JsonObject();
        root["mcpServers"] = map;
        return root.ToJsonString(IndentedJsonOptions);
    }

    /// <summary>
    /// Builds a starter JSON arguments template from an MCP tool's JSON Schema so users can invoke tools
    /// without manually typing every property name.
    /// </summary>
    public static string BuildSampleArgumentsJson(string? inputSchemaJson)
    {
        if (string.IsNullOrWhiteSpace(inputSchemaJson))
        {
            return "{}";
        }

        try
        {
            if (JsonNode.Parse(inputSchemaJson) is not JsonObject schema
                || schema["properties"] is not JsonObject props
                || props.Count == 0)
            {
                return "{}";
            }

            var required = new HashSet<string>(StringComparer.Ordinal);
            if (schema["required"] is JsonArray reqArr)
            {
                foreach (var item in reqArr)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name))
                    {
                        required.Add(name);
                    }
                }
            }

            var sample = new JsonObject();
            var includeAll = required.Count == 0 && props.Count <= 4;
            foreach (var (propName, propNode) in props)
            {
                if (!includeAll && !required.Contains(propName))
                {
                    continue;
                }

                sample[propName] = BuildSampleValue(propNode as JsonObject);
            }

            return sample.Count == 0 ? "{}" : sample.ToJsonString(IndentedJsonOptions);
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    private static JsonNode? BuildSampleValue(JsonObject? propSchema)
    {
        if (propSchema is null)
        {
            return JsonValue.Create("");
        }

        if (propSchema["default"] is { } defNode)
        {
            return defNode.DeepClone();
        }

        if (propSchema["enum"] is JsonArray enumArr && enumArr.Count > 0 && enumArr[0] is { } firstEnum)
        {
            return firstEnum.DeepClone();
        }

        var typeName = ResolveSchemaType(propSchema["type"]);
        return typeName switch
        {
            "integer" or "number" => JsonValue.Create(0),
            "boolean" => JsonValue.Create(false),
            "array" => new JsonArray(),
            "object" => new JsonObject(),
            _ => JsonValue.Create(""),
        };
    }

    private static string ResolveSchemaType(JsonNode? typeNode)
    {
        if (typeNode is JsonValue val && val.TryGetValue<string>(out var s))
        {
            return s.Trim().ToLowerInvariant();
        }

        if (typeNode is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue itemVal
                    && itemVal.TryGetValue<string>(out var candidate)
                    && !string.Equals(candidate, "null", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate.Trim().ToLowerInvariant();
                }
            }
        }

        return "string";
    }

    private static McpImportParseResult ParseConfigFileJson(string rawJson)
    {
        // Config files like ~/.claude.json or ~/.gemini/settings.json hold many unrelated keys,
        // so only inspect known MCP wrapper objects (mcpServers / servers / mcp).
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawJson.Trim(), documentOptions: LenientJsonOptions);
        }
        catch (JsonException)
        {
            return new McpImportParseResult([], []);
        }

        if (root is not JsonObject rootObj)
        {
            return new McpImportParseResult([], []);
        }

        var servers = new List<McpServerRecord>();
        var warnings = new List<string>();
        if (TryGetObjectProperty(rootObj, "mcpServers", out var mcpServersObj))
        {
            ParseServerMap(mcpServersObj, servers, warnings);
        }
        else if (TryGetObjectProperty(rootObj, "servers", out var serversObj))
        {
            ParseServerMap(serversObj, servers, warnings);
        }
        else if (TryGetObjectProperty(rootObj, "mcp", out var mcpObj))
        {
            ParseServerMap(mcpObj, servers, warnings);
        }

        return new McpImportParseResult(servers, warnings);
    }

    private static void ParseServerMap(
        JsonObject map,
        List<McpServerRecord> results,
        List<string> warnings)
    {
        foreach (var (name, node) in map)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (node is not JsonObject entryObj)
            {
                warnings.Add($"Skipped '{name}': entry is not a JSON object.");
                continue;
            }

            var rec = ParseServerObject(name.Trim(), entryObj, warnings);
            if (rec is not null)
            {
                results.Add(rec);
            }
        }
    }

    private static McpServerRecord? ParseServerObject(
        string name,
        JsonObject obj,
        List<string> warnings)
    {
        var rawType = ReadString(obj, "transport") ?? ReadString(obj, "type");
        var url = ReadString(obj, "url") ?? ReadString(obj, "serverUrl") ?? ReadString(obj, "httpUrl");
        var (command, commandArgs) = ReadCommandAndArgs(obj);

        string transport;
        if (!string.IsNullOrWhiteSpace(rawType))
        {
            var lower = rawType.Trim().ToLowerInvariant();
            transport = lower switch
            {
                "sse" => McpTransportKinds.Sse,
                "http" or "streamable-http" or "streamablehttp" or "remote" => McpTransportKinds.Http,
                "stdio" or "local" => McpTransportKinds.Stdio,
                _ => !string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(command)
                    ? McpTransportKinds.Http
                    : McpTransportKinds.Stdio,
            };
        }
        else
        {
            transport = !string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(command)
                ? McpTransportKinds.Http
                : McpTransportKinds.Stdio;
        }

        if (transport == McpTransportKinds.Stdio && string.IsNullOrWhiteSpace(command))
        {
            warnings.Add($"Skipped '{name}': missing 'command' for stdio MCP server.");
            return null;
        }

        if (transport != McpTransportKinds.Stdio && string.IsNullOrWhiteSpace(url))
        {
            warnings.Add($"Skipped '{name}': missing 'url' for {transport} MCP server.");
            return null;
        }

        var enabled = true;
        if (obj["disabled"] is JsonValue disabledVal && disabledVal.TryGetValue<bool>(out var disabledFlag))
        {
            enabled = !disabledFlag;
        }
        else if (obj["enabled"] is JsonValue enabledVal && enabledVal.TryGetValue<bool>(out var enabledFlag))
        {
            enabled = enabledFlag;
        }

        var env = ReadStringMap(obj, "env");
        if (env.Count == 0)
        {
            env = ReadStringMap(obj, "environment");
        }

        var headers = ReadStringMap(obj, "headers");
        if (headers.Count == 0)
        {
            headers = ReadStringMap(obj, "httpHeaders");
        }

        return new McpServerRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = name,
            Description = ReadString(obj, "description"),
            Transport = transport,
            Scope = McpScopes.Global,
            Enabled = enabled,
            Command = transport == McpTransportKinds.Stdio ? command : null,
            Args = transport == McpTransportKinds.Stdio ? commandArgs : [],
            Env = env,
            Url = transport != McpTransportKinds.Stdio ? url : null,
            Headers = headers,
            AssignMode = McpAssignModes.All,
        };
    }

    private static McpServerRecord? BuildRecordFromTomlBag(
        string name,
        Dictionary<string, object?> bag,
        List<string> warnings)
    {
        var command = bag.TryGetValue("command", out var cmdObj) ? cmdObj as string : null;
        var url = bag.TryGetValue("url", out var urlObj) ? urlObj as string : null;

        var args = new List<string>();
        if (bag.TryGetValue("args", out var argsObj) && argsObj is List<object?> argList)
        {
            foreach (var item in argList)
            {
                if (item is string s)
                {
                    args.Add(s);
                }
            }
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in bag)
        {
            if (k.StartsWith("env.", StringComparison.Ordinal) && v is string ev)
            {
                env[k["env.".Length..]] = ev;
            }
            else if (k.StartsWith("http_headers.", StringComparison.Ordinal) && v is string hv)
            {
                headers[k["http_headers.".Length..]] = hv;
            }
        }

        var enabled = true;
        if (bag.TryGetValue("enabled", out var enObj) && enObj is MiniToml.Raw rawEn)
        {
            enabled = !string.Equals(rawEn.Text, "false", StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(command))
        {
            return new McpServerRecord
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = name,
                Transport = McpTransportKinds.Stdio,
                Scope = McpScopes.Global,
                Enabled = enabled,
                Command = command.Trim(),
                Args = args,
                Env = env,
                AssignMode = McpAssignModes.All,
            };
        }

        if (!string.IsNullOrWhiteSpace(url))
        {
            return new McpServerRecord
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = name,
                Transport = McpTransportKinds.Http,
                Scope = McpScopes.Global,
                Enabled = enabled,
                Url = url.Trim(),
                Headers = headers,
                AssignMode = McpAssignModes.All,
            };
        }

        warnings.Add($"Skipped Codex MCP '{name}': missing command or url.");
        return null;
    }

    private static (string? Command, List<string> Args) ReadCommandAndArgs(JsonObject obj)
    {
        var args = new List<string>();
        string? command = null;

        if (obj["command"] is JsonArray cmdArray)
        {
            for (var i = 0; i < cmdArray.Count; i++)
            {
                if (cmdArray[i] is JsonValue item && item.TryGetValue<string>(out var s))
                {
                    if (i == 0)
                    {
                        command = s.Trim();
                    }
                    else
                    {
                        args.Add(s);
                    }
                }
            }
        }
        else
        {
            command = ReadString(obj, "command");
        }

        if (obj["args"] is JsonArray argsArray)
        {
            foreach (var node in argsArray)
            {
                if (node is JsonValue item && item.TryGetValue<string>(out var s))
                {
                    args.Add(s);
                }
            }
        }

        return (command, args);
    }

    private static bool LooksLikeSingleServerObject(JsonObject obj) =>
        obj.ContainsKey("command")
        || obj.ContainsKey("url")
        || obj.ContainsKey("serverUrl")
        || obj.ContainsKey("httpUrl");

    private static bool TryGetObjectProperty(JsonObject parent, string name, out JsonObject result)
    {
        foreach (var (key, node) in parent)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && node is JsonObject obj)
            {
                result = obj;
                return true;
            }
        }

        result = new JsonObject();
        return false;
    }

    private static string? ReadString(JsonObject obj, string key)
    {
        foreach (var (k, node) in obj)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)
                && node is JsonValue val
                && val.TryGetValue<string>(out var s)
                && !string.IsNullOrWhiteSpace(s))
            {
                return s.Trim();
            }
        }

        return null;
    }

    private static Dictionary<string, string> ReadStringMap(JsonObject obj, string key)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!TryGetObjectProperty(obj, key, out var mapObj))
        {
            return dict;
        }

        foreach (var (k, node) in mapObj)
        {
            if (string.IsNullOrWhiteSpace(k) || node is null)
            {
                continue;
            }

            if (node is JsonValue val)
            {
                dict[k.Trim()] = val.TryGetValue<string>(out var s) ? s : val.ToJsonString();
            }
        }

        return dict;
    }

    private static string MaskValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && value.Length > 13)
        {
            return "Bearer ••••••••" + value[^4..];
        }

        return value.Length <= 6 ? "••••••••" : "••••••••" + value[^4..];
    }

    private static List<(string Id, string Label, string Path, bool IsToml, bool IsProjectScope)> BuildDiscoverySources(
        string? home,
        string? appData,
        string? projectRoot)
    {
        var list = new List<(string, string, string, bool, bool)>();

        if (!string.IsNullOrWhiteSpace(home))
        {
            // Claude Desktop
            if (OperatingSystem.IsMacOS())
            {
                list.Add(("claude-desktop", "Claude Desktop",
                    Path.Combine(home, "Library", "Application Support", "Claude", "claude_desktop_config.json"), false, false));
            }
            else if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(appData))
            {
                list.Add(("claude-desktop", "Claude Desktop",
                    Path.Combine(appData, "Claude", "claude_desktop_config.json"), false, false));
            }
            else
            {
                list.Add(("claude-desktop", "Claude Desktop",
                    Path.Combine(home, ".config", "Claude", "claude_desktop_config.json"), false, false));
            }

            // Claude Code
            list.Add(("claude-code", "Claude Code", Path.Combine(home, ".claude.json"), false, false));
            list.Add(("claude-code-settings", "Claude Code", Path.Combine(home, ".claude", "settings.json"), false, false));

            // Cursor & Windsurf
            list.Add(("cursor", "Cursor", Path.Combine(home, ".cursor", "mcp.json"), false, false));
            list.Add(("windsurf", "Windsurf", Path.Combine(home, ".codeium", "windsurf", "mcp_config.json"), false, false));

            // VS Code
            if (OperatingSystem.IsMacOS())
            {
                list.Add(("vscode", "VS Code",
                    Path.Combine(home, "Library", "Application Support", "Code", "User", "mcp.json"), false, false));
            }
            else if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(appData))
            {
                list.Add(("vscode", "VS Code",
                    Path.Combine(appData, "Code", "User", "mcp.json"), false, false));
            }
            else
            {
                list.Add(("vscode", "VS Code",
                    Path.Combine(home, ".config", "Code", "User", "mcp.json"), false, false));
            }

            // Gemini CLI, OpenCode, Codex CLI
            list.Add(("gemini", "Gemini CLI", Path.Combine(home, ".gemini", "settings.json"), false, false));
            list.Add(("opencode", "OpenCode", Path.Combine(home, ".config", "opencode", "opencode.json"), false, false));
            list.Add(("codex", "Codex CLI", Path.Combine(home, ".codex", "config.toml"), true, false));
        }

        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            list.Add(("project-mcp", "Project (.mcp.json)", Path.Combine(projectRoot, ".mcp.json"), false, true));
            list.Add(("project-cursor", "Project (.cursor/mcp.json)", Path.Combine(projectRoot, ".cursor", "mcp.json"), false, true));
            list.Add(("project-vscode", "Project (.vscode/mcp.json)", Path.Combine(projectRoot, ".vscode", "mcp.json"), false, true));
        }

        return list;
    }
}
