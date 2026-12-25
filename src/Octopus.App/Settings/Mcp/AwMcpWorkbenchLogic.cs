using System.Text;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;

namespace Octopus.App.Settings.Mcp;

/// <summary>Live health/configuration state for one MCP server in the Settings workbench.</summary>
public enum McpHealthStatus
{
    Idle,
    Testing,
    Connected,
    Failed,
    NeedsConfig,
    Disabled,
}

/// <summary>Last recorded connectivity probe outcome for an MCP server.</summary>
public sealed record McpProbeSnapshot(McpProbeResult Result, long ElapsedMs);

/// <summary>Editable key-value row for stdio environment variables or HTTP headers.</summary>
public sealed record McpKvRow(string RowId, string Key, string Value, bool Revealed = false);

/// <summary>Agent option shown in the MCP per-agent injection picker.</summary>
public sealed record McpAgentTargetOption(
    string Id,
    string Name,
    bool IsInstalled,
    bool SupportsAcp,
    bool SupportsCli);

/// <summary>
/// Pure, UI-free logic for the Settings → MCP Servers two-pane workbench:
/// status classification, connector/template matching, command argument parsing,
/// URL template variable extraction, Bearer token header sync, and agent capability summaries.
/// </summary>
public static class AwMcpWorkbenchLogic
{
    public const double NarrowBreakpointWidth = 740.0;

    /// <summary>Computes the visual status badge for an MCP server row and detail header.</summary>
    public static McpHealthStatus ComputeStatus(
        McpServerRecord server,
        McpProbeSnapshot? probe,
        bool isProbing)
    {
        ArgumentNullException.ThrowIfNull(server);

        if (!server.Enabled)
        {
            return McpHealthStatus.Disabled;
        }

        if (isProbing)
        {
            return McpHealthStatus.Testing;
        }

        if (HasIncompleteConfig(server))
        {
            return McpHealthStatus.NeedsConfig;
        }

        if (probe is not null)
        {
            return probe.Result.Status switch
            {
                McpServerStatus.Connected => McpHealthStatus.Connected,
                McpServerStatus.Failed => McpHealthStatus.Failed,
                McpServerStatus.Disabled => McpHealthStatus.Disabled,
                _ => McpHealthStatus.Idle,
            };
        }

        return McpHealthStatus.Idle;
    }

    /// <summary>Returns true when a server requires user attention (failed probe or incomplete config).</summary>
    public static bool NeedsAttention(
        McpServerRecord server,
        McpProbeSnapshot? probe,
        bool isProbing)
    {
        var status = ComputeStatus(server, probe, isProbing);
        return status is McpHealthStatus.Failed or McpHealthStatus.NeedsConfig;
    }

    /// <summary>
    /// Returns true when the server is missing its command/URL or still contains an unresolved
    /// connector URL placeholder such as <c>{key}</c>, <c>{ak}</c>, or <c>{host}</c>.
    /// </summary>
    public static bool HasIncompleteConfig(McpServerRecord server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var transport = McpTransportKinds.Normalize(server.Transport);
        if (transport == McpTransportKinds.Stdio)
        {
            return string.IsNullOrWhiteSpace(server.Command);
        }

        if (string.IsNullOrWhiteSpace(server.Url))
        {
            return true;
        }

        return HasUnresolvedPlaceholder(server.Url);
    }

    /// <summary>Returns true when a URL still contains a <c>{placeholder}</c> token.</summary>
    public static bool HasUnresolvedPlaceholder(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var open = url.IndexOf('{');
        return open >= 0 && url.IndexOf('}', open + 1) > open + 1;
    }

    /// <summary>Matches a saved MCP server back to its <see cref="ConnectorAppDefinition"/> for brand icon and auth hints.</summary>
    public static ConnectorAppDefinition? ResolveConnectorApp(McpServerRecord server)
    {
        ArgumentNullException.ThrowIfNull(server);

        if (!string.IsNullOrWhiteSpace(server.SourceTemplateId)
            && server.SourceTemplateId.StartsWith("connector:", StringComparison.OrdinalIgnoreCase))
        {
            var appId = server.SourceTemplateId["connector:".Length..];
            var direct = BotCatalog.FindConnectorApp(appId);
            if (direct is not null)
            {
                return direct;
            }
        }

        if (McpTransportKinds.Normalize(server.Transport) != McpTransportKinds.Stdio
            && !string.IsNullOrWhiteSpace(server.Url)
            && Uri.TryCreate(server.Url.Trim(), UriKind.Absolute, out var srvUri))
        {
            foreach (var app in BotCatalog.ConnectorApps)
            {
                if (string.IsNullOrWhiteSpace(app.McpUrl))
                {
                    continue;
                }

                var sampleUrl = BotCatalog.ResolveMcpUrl(app) ?? app.McpUrl;
                if (Uri.TryCreate(sampleUrl, UriKind.Absolute, out var appUri)
                    && string.Equals(srvUri.Host, appUri.Host, StringComparison.OrdinalIgnoreCase))
                {
                    return app;
                }
            }
        }

        return null;
    }

    /// <summary>Matches a saved MCP server back to a built-in local template if applicable.</summary>
    public static McpTemplateDefinition? ResolveBuiltInTemplate(McpServerRecord server)
    {
        ArgumentNullException.ThrowIfNull(server);

        if (!string.IsNullOrWhiteSpace(server.SourceTemplateId))
        {
            var bySource = McpTemplateCatalog.BuiltIn.FirstOrDefault(t =>
                string.Equals(t.Id, server.SourceTemplateId, StringComparison.OrdinalIgnoreCase));
            if (bySource is not null)
            {
                return bySource;
            }
        }

        var normalizedName = BotCatalog.NormalizeMcpServerName(server.Name, fallback: "");
        return McpTemplateCatalog.BuiltIn.FirstOrDefault(t =>
            string.Equals(t.Id, normalizedName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Creates a prefilled <see cref="McpServerRecord"/> from a Bot remote connector definition.</summary>
    public static McpServerRecord InstantiateFromConnector(ConnectorAppDefinition app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var resolvedUrl = app.UrlVariable is { DefaultValue.Length: > 0 }
            ? BotCatalog.ResolveMcpUrl(app, app.UrlVariable.DefaultValue)
            : app.McpUrl;

        return new McpServerRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = BotCatalog.NormalizeMcpServerName(app.Id),
            Description = app.DescriptionEn,
            Transport = McpTransportKinds.Normalize(app.Transport),
            Scope = McpScopes.Global,
            Enabled = true,
            Url = resolvedUrl ?? "",
            AssignMode = McpAssignModes.All,
            SourceTemplateId = $"connector:{app.Id}",
        };
    }

    /// <summary>Extracts the current variable value from a connector URL template (e.g., <c>key</c> from AMap URL).</summary>
    public static string ExtractUrlVariableValue(ConnectorAppDefinition app, string? currentUrl)
    {
        if (app.UrlVariable is not { } v || string.IsNullOrWhiteSpace(app.McpUrl))
        {
            return "";
        }

        if (string.IsNullOrWhiteSpace(currentUrl))
        {
            return v.DefaultValue;
        }

        var token = "{" + v.Key + "}";
        var tokenIdx = app.McpUrl.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (tokenIdx < 0)
        {
            return v.DefaultValue;
        }

        var prefix = app.McpUrl[..tokenIdx];
        var suffix = app.McpUrl[(tokenIdx + token.Length)..];
        var trimmed = currentUrl.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return v.DefaultValue;
        }

        var tail = trimmed[prefix.Length..];
        if (suffix.Length > 0)
        {
            var suffixIdx = tail.IndexOf(suffix, StringComparison.OrdinalIgnoreCase);
            if (suffixIdx >= 0)
            {
                tail = tail[..suffixIdx];
            }
        }

        return string.Equals(tail, token, StringComparison.OrdinalIgnoreCase) ? "" : tail;
    }

    /// <summary>Applies a user-supplied URL variable value back onto a connector URL template.</summary>
    public static string ApplyUrlVariableValue(ConnectorAppDefinition app, string? value)
    {
        if (app.UrlVariable is not { } v || string.IsNullOrWhiteSpace(app.McpUrl))
        {
            return app.McpUrl ?? "";
        }

        var trimmed = value?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.IsNullOrEmpty(v.DefaultValue)
                ? app.McpUrl
                : BotCatalog.ResolveMcpUrl(app, v.DefaultValue) ?? app.McpUrl;
        }

        return BotCatalog.ResolveMcpUrl(app, trimmed) ?? app.McpUrl;
    }

    /// <summary>Returns the raw bearer token if <paramref name="headers"/> contains <c>Authorization: Bearer ...</c>.</summary>
    public static string ExtractBearerToken(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return "";
        }

        foreach (var (k, v) in headers)
        {
            if (string.Equals(k.Trim(), "Authorization", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(v))
            {
                var trimmed = v.Trim();
                if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed["Bearer ".Length..].Trim();
                }
            }
        }

        return "";
    }

    /// <summary>Sets or removes the <c>Authorization: Bearer ...</c> row in a mutable KV header list.</summary>
    public static List<McpKvRow> SetBearerTokenRow(IReadOnlyList<McpKvRow> rows, string? token)
    {
        var list = new List<McpKvRow>(rows.Count + 1);
        var trimmed = token?.Trim() ?? "";
        var replaced = false;

        foreach (var row in rows)
        {
            if (string.Equals(row.Key.Trim(), "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(trimmed) && !replaced)
                {
                    list.Add(row with { Key = "Authorization", Value = $"Bearer {trimmed}" });
                    replaced = true;
                }

                continue;
            }

            list.Add(row);
        }

        if (!string.IsNullOrEmpty(trimmed) && !replaced)
        {
            list.Insert(0, new McpKvRow(Guid.NewGuid().ToString("N")[..8], "Authorization", $"Bearer {trimmed}"));
        }

        return list;
    }

    /// <summary>Splits a shell-style argument string while preserving single- and double-quoted arguments.</summary>
    public static List<string> SplitCommandArgs(string? rawArgs)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            return result;
        }

        var current = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < rawArgs.Length; i++)
        {
            var ch = rawArgs[i];
            if (quote is { } q)
            {
                if (ch == '\\' && q == '"' && i + 1 < rawArgs.Length && rawArgs[i + 1] is '"' or '\\')
                {
                    current.Append(rawArgs[++i]);
                }
                else if (ch == q)
                {
                    quote = null;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    /// <summary>Formats an argument list back into an editable single-line string, quoting entries with spaces.</summary>
    public static string JoinCommandArgs(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0)
        {
            return "";
        }

        var parts = new string[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i] ?? "";
            if (a.Length == 0 || a.Any(char.IsWhiteSpace))
            {
                parts[i] = "\"" + a.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
            }
            else
            {
                parts[i] = a;
            }
        }

        return string.Join(' ', parts);
    }

    /// <summary>Returns a compact endpoint summary string for list rows.</summary>
    public static string FormatEndpointSummary(McpServerRecord server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (McpTransportKinds.Normalize(server.Transport) == McpTransportKinds.Stdio)
        {
            var cmd = server.Command?.Trim() ?? "";
            return server.Args.Count > 0 ? $"{cmd} {JoinCommandArgs(server.Args)}".Trim() : cmd;
        }

        return server.Url?.Trim() ?? "";
    }

    /// <summary>Matches a registered server against a search query and optional transport filter.</summary>
    public static bool MatchesFilter(McpServerRecord server, string? query, string? transportFilter)
    {
        ArgumentNullException.ThrowIfNull(server);

        if (!string.IsNullOrWhiteSpace(transportFilter)
            && !string.Equals(transportFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            var norm = McpTransportKinds.Normalize(server.Transport);
            if (string.Equals(transportFilter, "remote", StringComparison.OrdinalIgnoreCase))
            {
                if (norm == McpTransportKinds.Stdio)
                {
                    return false;
                }
            }
            else if (!string.Equals(norm, transportFilter, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var q = query.Trim();
        return (server.Name?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (server.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (server.Command?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (server.Url?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || server.Args.Any(a => a.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Generates a unique normalized server name by appending a numeric suffix when needed.</summary>
    public static string EnsureUniqueName(string desiredName, IEnumerable<McpServerRecord> existing)
    {
        var baseName = string.IsNullOrWhiteSpace(desiredName) ? "mcp-server" : desiredName.Trim();
        var used = new HashSet<string>(
            existing.Select(static s => BotCatalog.NormalizeMcpServerName(s.Name, fallback: "")),
            StringComparer.OrdinalIgnoreCase);

        if (!used.Contains(BotCatalog.NormalizeMcpServerName(baseName, fallback: "")))
        {
            return baseName;
        }

        for (var i = 2; i < 100; i++)
        {
            var candidate = $"{baseName}-{i}";
            if (!used.Contains(BotCatalog.NormalizeMcpServerName(candidate, fallback: "")))
            {
                return candidate;
            }
        }

        return $"{baseName}-{Guid.NewGuid().ToString("N")[..4]}";
    }

    /// <summary>Builds sorted agent injection choices with installed status and ACP/CLI capability tags.</summary>
    public static IReadOnlyList<McpAgentTargetOption> BuildAgentChoices(
        IAgentCatalog? catalog,
        IAgentScanner? scanner)
    {
        if (catalog is null)
        {
            return
            [
                new("claude", "Claude Code", false, true, true),
                new("codex", "Codex CLI", false, true, true),
                new("opencode", "OpenCode", false, true, true),
                new("gemini", "Gemini CLI", false, true, false),
                new("cursor", "Cursor Agent", false, true, false),
            ];
        }

        var installedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scanner is not null)
        {
            foreach (var inst in scanner.Current.Installations)
            {
                if (!string.IsNullOrWhiteSpace(inst.AgentId))
                {
                    installedIds.Add(inst.AgentId);
                }
            }
        }

        return
        [
            .. catalog.Definitions
                .Select(def => new McpAgentTargetOption(
                    Id: def.Id,
                    Name: def.Name,
                    IsInstalled: installedIds.Contains(def.Id),
                    SupportsAcp: def.Acp is not null,
                    SupportsCli: McpConfigInjector.SupportsCliInjection(def.Id)))
                .OrderByDescending(static a => a.IsInstalled)
                .ThenByDescending(static a => a.SupportsCli)
                .ThenBy(static a => a.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>Converts a string dictionary into editable KV rows.</summary>
    public static List<McpKvRow> ToKvRows(IReadOnlyDictionary<string, string>? dict)
    {
        if (dict is null || dict.Count == 0)
        {
            return [];
        }

        return
        [
            .. dict.Select(static kv => new McpKvRow(
                Guid.NewGuid().ToString("N")[..8],
                kv.Key,
                kv.Value,
                Revealed: !McpConfigImporter.IsSensitiveKey(kv.Key))),
        ];
    }

    /// <summary>Converts editable KV rows back into a clean string dictionary, dropping blank keys.</summary>
    public static Dictionary<string, string> FromKvRows(IReadOnlyList<McpKvRow> rows)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var key = row.Key?.Trim();
            if (!string.IsNullOrEmpty(key))
            {
                dict[key] = row.Value ?? "";
            }
        }

        return dict;
    }

    /// <summary>Localized description for built-in stdio templates.</summary>
    public static string TemplateDescription(string templateId, bool isZh, string fallbackEn) =>
        (templateId.ToLowerInvariant(), isZh) switch
        {
            ("filesystem", true) => "在授权目录内读写、搜索和检视本地文件。",
            ("fetch", true) => "抓取网页并将 HTML 转为清晰的 Markdown 内容。",
            ("git", true) => "查看仓库状态、差异、提交历史与分支信息。",
            ("memory", true) => "基于知识图谱的跨会话持久化记忆存储。",
            ("playwright", true) => "浏览器自动化、页面交互与视觉截图检查。",
            ("sequential-thinking", true) => "多步骤结构化推理与复杂问题拆解工具。",
            _ => fallbackEn,
        };

    /// <summary>Localized display badge for a remote connector's authentication mode.</summary>
    public static string AuthModeLabel(string? authMode, bool isZh) =>
        authMode?.Trim().ToLowerInvariant() switch
        {
            "none" => isZh ? "免认证" : "No Auth",
            "bearer" => "Bearer Token",
            "apikey" => "API Key",
            "oauth" => "OAuth",
            _ => "HTTP",
        };
}
