using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Signals;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeCodexHome(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey,
        bool? officialOpenAi)
    {
        var isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        EnsurePrivateDirectory(isolatedDir);

        var catalogPath = Path.Combine(isolatedDir, "catalog.json");
        var configPath = Path.Combine(isolatedDir, "config.toml");

        var effectiveModels = ResolveEffectiveModels(provider, selectedModelId);
        string? effectiveCatalogPath = null;
        if (effectiveModels.Count > 0)
        {
            WriteCodexCatalog(catalogPath, effectiveModels);
            effectiveCatalogPath = catalogPath;
        }
        else if (File.Exists(catalogPath))
        {
            try { File.Delete(catalogPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        WriteCodexConfig(configPath, provider, selectedModelId, effectiveBaseUrl, effectiveCatalogPath, officialOpenAi);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CODEX_HOME"] = isolatedDir,
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            env[ProviderKeyEnvName] = apiKey;
        }

        var unsets = cap.UnsetEnv.Where(k => !env.ContainsKey(k)).ToList();
        return new ProviderMaterialization(env, unsets, cap.ModelPrefix, isolatedDir);
    }

    private const string CodexCatalogBaseInstructions =
        "You are Codex, a coding agent running in the Codex CLI. Work in the user's workspace, use the available tools to read, edit and run code, and report results concisely.";

    private void WriteCodexCatalog(string catalogPath, IReadOnlyList<ManagedModelSpec> effectiveModels)
    {
        var modelsArr = new JsonArray();
        var priority = 1;
        foreach (var m in effectiveModels)
        {
            var levels = new JsonArray();
            var efforts = ModelEffortInference.ResolveEffectiveEfforts(m.Id, m.SupportedEfforts, ProviderProtocol.OpenAIResponses);
            var contextWindow = ModelEffortInference.ResolveEffectiveContextWindow(m.Id, m.ContextWindow, ProviderProtocol.OpenAIResponses);
            foreach (var ef in efforts)
            {
                levels.Add((JsonNode)new JsonObject { ["effort"] = ef, ["description"] = ef });
            }

            var entry = new JsonObject
            {
                ["slug"] = m.Id,
                ["display_name"] = m.EffectiveLabel,
                ["visibility"] = "list",
                ["priority"] = priority++,
                ["default_reasoning_level"] = ModelEffortInference.InferDefaultEffort(m.Id, efforts),
                ["supported_reasoning_levels"] = levels,
                // Always emit context_window so Codex populates model_context_window and codex-acp emits live usage_update events.
                ["context_window"] = contextWindow,
                ["effective_context_window_percent"] = 95,
                // Codex >= 0.1xx deserializes ModelInfo strictly: these fields have no serde default, and a missing
                // one fails startup with "failed to parse model_catalog_json ... missing field `shell_type`".
                // Older Codex builds ignore unknown fields, so writing them is safe for every version.
                ["shell_type"] = "shell_command",
                ["supported_in_api"] = true,
                ["support_verbosity"] = false,
                ["truncation_policy"] = new JsonObject { ["mode"] = "bytes", ["limit"] = 10000 },
                ["experimental_supported_tools"] = new JsonArray(),
                // Must be non-empty: Codex rejects a model with neither base_instructions nor model_messages.
                ["base_instructions"] = CodexCatalogBaseInstructions,
            };

            // Codex defaults an omitted input_modalities to text and image, dropping audio before it reaches the provider.
            // Match the full model name after any gateway prefix and preserve the original routing slug.
            var modelName = m.Id.AsSpan(m.Id.LastIndexOf('/') + 1);
            if (modelName.Equals("gpt-6.3-astra", StringComparison.OrdinalIgnoreCase))
            {
                entry["input_modalities"] = new JsonArray("text", "image", "audio");
            }
            modelsArr.Add((JsonNode)entry);
        }

        var root = new JsonObject { ["models"] = modelsArr };
        AtomicFile.WriteAllText(catalogPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private void WriteCodexConfig(string configPath, ModelProviderRecord provider, string? selectedModelId, string baseUrl, string? catalogPath, bool? officialOpenAi)
    {
        // Current Codex CLI removed `wire_api = "chat"` and rejects the entire config.toml with
        // "Invalid configuration; using defaults.", silently falling back to the built-in OpenAI provider
        // (which forces interactive OpenAI/ChatGPT login in codex-acp). Always emit `wire_api = "responses"`.
        const string wireApi = "responses";
        var sb = new StringBuilder();
        sb.AppendLine("# Managed by Octopus (provider overlay — native ~/.codex/config.toml is untouched)");
        sb.AppendLine("cli_auth_credentials_store = \"file\"");
        sb.AppendLine("model_provider = \"octopus\"");
        if (!string.IsNullOrWhiteSpace(catalogPath))
        {
            sb.AppendLine($"model_catalog_json = \"{EscapeToml(catalogPath)}\"");
        }
        var defaultModel = ResolveCodexDefaultModel(provider, selectedModelId);
        if (!string.IsNullOrWhiteSpace(defaultModel))
        {
            sb.AppendLine($"model = \"{EscapeToml(defaultModel)}\"");
        }
        var nativeConfig = Path.Combine(_home, ".codex", "config.toml");
        var webSearchMode = ResolveCodexWebSearchMode(nativeConfig, officialOpenAi ?? IsOfficialOpenAiEndpoint(baseUrl));
        if (!string.IsNullOrWhiteSpace(webSearchMode))
        {
            sb.AppendLine($"web_search = \"{EscapeToml(webSearchMode)}\"");
        }
        sb.AppendLine();
        sb.AppendLine("[model_providers.octopus]");
        sb.AppendLine($"name = \"{EscapeToml(provider.Name)}\"");
        sb.AppendLine($"base_url = \"{EscapeToml(baseUrl)}\"");
        sb.AppendLine($"env_key = \"{ProviderKeyEnvName}\"");
        sb.AppendLine($"wire_api = \"{wireApi}\"");
        sb.AppendLine("requires_openai_auth = false");
        if (provider.Headers.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[model_providers.octopus.http_headers]");
            foreach (var (k, v) in provider.Headers)
            {
                if (!string.IsNullOrWhiteSpace(k))
                {
                    sb.AppendLine($"\"{EscapeToml(k)}\" = \"{EscapeToml(v)}\"");
                }
            }
        }

        // Preserve non-credential sections ([mcp_servers.*], [projects.*]) from the user's native ~/.codex/config.toml.
        var preserved = ExtractCodexSafeSections(nativeConfig);
        if (!string.IsNullOrWhiteSpace(preserved))
        {
            sb.AppendLine();
            sb.Append(preserved);
        }

        AtomicFile.WriteAllText(configPath, sb.ToString());
    }

    private static string? ResolveCodexWebSearchMode(string nativeConfigPath, bool officialOpenAi)
    {
        // Honor an explicit web_search setting in the user's native ~/.codex/config.toml first.
        var explicitMode = TryReadNativeCodexWebSearchMode(nativeConfigPath);
        if (explicitMode is not null)
        {
            return explicitMode;
        }

        // Most third-party OpenAI-compatible relays reject Codex's built-in Responses `web_search` tool
        // (or fail with missing search pricing), so default it to "disabled" unless talking directly to
        // official OpenAI endpoints (#336).
        return officialOpenAi ? null : "disabled";
    }

    private static string? TryReadNativeCodexWebSearchMode(string nativeConfigPath)
    {
        if (!File.Exists(nativeConfigPath)) return null;
        try
        {
            var values = MiniToml.Parse(File.ReadAllText(nativeConfigPath));
            if (values.TryGetValue("web_search", out var topLevel)
                && TryNormalizeCodexWebSearchValue(topLevel, out var mode))
            {
                return mode;
            }
            if (values.TryGetValue("features.web_search", out var featureMode)
                && TryNormalizeCodexWebSearchValue(featureMode, out mode))
            {
                return mode;
            }
            if (values.TryGetValue("features.web_search_request", out var legacyFlag)
                && TryNormalizeCodexWebSearchValue(legacyFlag, out mode))
            {
                return mode;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryNormalizeCodexWebSearchValue(object? raw, out string mode)
    {
        if (raw is string str)
        {
            var normalized = str.Trim().ToLowerInvariant();
            if (normalized is "disabled" or "cached" or "live")
            {
                mode = normalized;
                return true;
            }
        }
        else if (raw is MiniToml.Raw scalar)
        {
            if (string.Equals(scalar.Text, "false", StringComparison.OrdinalIgnoreCase))
            {
                mode = "disabled";
                return true;
            }
            if (string.Equals(scalar.Text, "true", StringComparison.OrdinalIgnoreCase))
            {
                mode = "live";
                return true;
            }
        }

        mode = "";
        return false;
    }

    internal static bool IsOfficialOpenAiEndpoint(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }
        return string.Equals(uri.Host, "api.openai.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "chatgpt.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveCodexDefaultModel(ModelProviderRecord provider, string? selectedModelId)
    {
        if (!string.IsNullOrWhiteSpace(selectedModelId))
        {
            return selectedModelId.Trim();
        }

        var enabled = provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();
        if (enabled.Count == 0)
        {
            return null;
        }

        if (CoWorkProviderIds.IsCoWorkProvider(provider.Id))
        {
            var nativeOpenAi = enabled.FirstOrDefault(m => IsNativeOpenAiModel(m.Id));
            if (nativeOpenAi is not null)
            {
                return nativeOpenAi.Id;
            }
        }

        return enabled[0].Id;
    }

    private static bool IsNativeOpenAiModel(string id) =>
        id.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("o4", StringComparison.OrdinalIgnoreCase)
        || id.Contains("codex", StringComparison.OrdinalIgnoreCase);

    private static string ExtractCodexSafeSections(string nativeConfigPath)
    {
        if (!File.Exists(nativeConfigPath)) return "";
        try
        {
            var sb = new StringBuilder();
            var keep = false;
            foreach (var rawLine in File.ReadLines(nativeConfigPath))
            {
                var header = StripTomlComment(rawLine).Trim();
                if (header.StartsWith('[') && header.EndsWith(']'))
                {
                    keep = header.StartsWith("[mcp_servers", StringComparison.Ordinal)
                        || header.StartsWith("[projects", StringComparison.Ordinal);
                }
                if (keep)
                {
                    sb.AppendLine(rawLine);
                }
            }
            return sb.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static string StripTomlComment(string line)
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
}
