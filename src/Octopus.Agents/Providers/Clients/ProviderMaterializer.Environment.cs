using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeEnv(
        AgentDefinition definition,
        AgentProviderCapability cap,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId,
        string effectiveBaseUrl,
        string dirKey)
    {
        Dictionary<string, string> env = [with(StringComparer.Ordinal)];
        var unsets = new List<string>(cap.UnsetEnv);
        var protoKey = ProviderProtocolNames.ToConfigName(provider.Protocol);

        if (cap.ProtocolExtraEnv is not null)
        {
            foreach (var (k, v) in cap.ProtocolExtraEnv)
            {
                if (string.Equals(k, protoKey, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var (ek, ev) in v) env[ek] = ev;
                }
            }
        }

        // Base URL (never set custom URL for GeminiOfficialKey unless explicitly overridden by a tunnel).
        var baseUrlEnv = LookupProtocolMap(cap.ProtocolBaseUrlEnvs, protoKey) ?? cap.BaseUrlEnv;
        if (!string.IsNullOrWhiteSpace(baseUrlEnv)
            && !string.IsNullOrWhiteSpace(effectiveBaseUrl)
            && (provider.Protocol != ProviderProtocol.GeminiOfficialKey || effectiveBaseUrl.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)))
        {
            // Poolside's standalone client appends /v1 itself. Preserve any tunnel prefix.
            env[baseUrlEnv] = definition.Id == "poolside" && effectiveBaseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? effectiveBaseUrl[..^3] : effectiveBaseUrl;
        }

        // API key env var selection (respect provider.AuthEnvPreference when the agent supports AltApiKeyEnv, e.g. Claude).
        var apiKeyEnv = LookupProtocolMap(cap.ProtocolApiKeyEnvs, protoKey) ?? cap.ApiKeyEnv;
        if (!string.IsNullOrWhiteSpace(provider.AuthEnvPreference)
            && (string.Equals(provider.AuthEnvPreference, cap.ApiKeyEnv, StringComparison.Ordinal)
                || string.Equals(provider.AuthEnvPreference, cap.AltApiKeyEnv, StringComparison.Ordinal)))
        {
            apiKeyEnv = provider.AuthEnvPreference;
        }

        if (!string.IsNullOrWhiteSpace(apiKeyEnv) && !string.IsNullOrEmpty(apiKey))
        {
            env[apiKeyEnv] = apiKey;
        }

        // Model env & tier slot mappings (e.g. Claude ANTHROPIC_DEFAULT_{OPUS,SONNET,HAIKU}_MODEL).
        var modelPrefix = LookupProtocolMap(cap.ProtocolModelPrefixes, protoKey) ?? cap.ModelPrefix;
        var enabledModels = provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();
        var trimmedSelected = string.IsNullOrWhiteSpace(selectedModelId) ? null : selectedModelId.Trim();
        var selectedMatchesConfigured = trimmedSelected is not null
            && enabledModels.Any(m => string.Equals(m.Id, trimmedSelected, StringComparison.OrdinalIgnoreCase));
        var selectedSlotAlias = !selectedMatchesConfigured && cap.TierModelEnvs is { Count: > 0 }
            ? NormalizeBuiltInSlotAlias(trimmedSelected)
            : null;

        string? flagship = null;
        string? balanced = null;
        string? fast = null;
        if (cap.TierModelEnvs is { Count: > 0 } && enabledModels.Count > 0)
        {
            // Never leak a built-in Claude slot alias (e.g. "opus"/"sonnet"/"haiku"/"default") into tier env vars
            // when the managed provider declares concrete model ids.
            var tierFallback = trimmedSelected is not null && selectedSlotAlias is null
                ? trimmedSelected
                : enabledModels[0].Id;

            flagship = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Flagship)?.Id ?? tierFallback;
            balanced = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Balanced)?.Id ?? flagship;
            fast = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Fast)?.Id ?? balanced;

            foreach (var (tierKey, envName) in cap.TierModelEnvs)
            {
                if (string.IsNullOrWhiteSpace(envName)) continue;
                var modelForTier = tierKey.ToLowerInvariant() switch
                {
                    "flagship" => flagship,
                    "balanced" => balanced,
                    "fast" => fast,
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(modelForTier))
                {
                    env[envName] = modelForTier;
                }
            }
        }

        string? fallbackModel;
        if (selectedSlotAlias is not null && enabledModels.Count > 0)
        {
            fallbackModel = selectedSlotAlias switch
            {
                "opus" => flagship,
                "sonnet" => balanced,
                "haiku" => fast,
                "fable" => enabledModels.FirstOrDefault(m => m.Id.Contains("fable", StringComparison.OrdinalIgnoreCase))?.Id ?? flagship,
                _ => flagship ?? enabledModels[0].Id,
            };
        }
        else if (trimmedSelected is not null && !string.Equals(trimmedSelected, "default", StringComparison.OrdinalIgnoreCase))
        {
            fallbackModel = trimmedSelected;
        }
        else
        {
            fallbackModel = flagship ?? enabledModels.FirstOrDefault()?.Id;
        }

        if (!string.IsNullOrWhiteSpace(cap.ModelEnv) && !string.IsNullOrWhiteSpace(fallbackModel))
        {
            var envModel = cap.ApplyModelPrefixToModelEnv
                && !string.IsNullOrWhiteSpace(modelPrefix)
                && !fallbackModel.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase)
                    ? modelPrefix + fallbackModel
                    : fallbackModel;
            env[cap.ModelEnv] = envModel;
            if (string.Equals(definition.Id, "claude", StringComparison.OrdinalIgnoreCase)
                && string.Equals(cap.ModelEnv, "ANTHROPIC_MODEL", StringComparison.OrdinalIgnoreCase))
            {
                // Newer Claude Code builds consult ANTHROPIC_DEFAULT_MODEL when resolving "/model default"
                // rather than ANTHROPIC_MODEL; keep both aligned so default never falls back to Opus (#403).
                env["ANTHROPIC_DEFAULT_MODEL"] = envModel;
            }
        }

        // Isolate config dir (e.g. CLAUDE_CONFIG_DIR) so official OAuth sessions never conflict with API provider launches.
        string? isolatedDir = null;
        if (provider.IsolateConfigDir && !string.IsNullOrWhiteSpace(cap.IsolateConfigDirEnv))
        {
            isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
            EnsurePrivateDirectory(isolatedDir);
            if (string.Equals(definition.Id, "claude", StringComparison.OrdinalIgnoreCase))
            {
                SyncClaudeNonSecretFiles(isolatedDir);
            }
            env[cap.IsolateConfigDirEnv] = isolatedDir;
        }

        if (definition.Id == "gemini" && env.ContainsKey("GOOGLE_GEMINI_BASE_URL"))
        {
            // Gemini validates the configured auth method even when GEMINI_API_KEY is present. Do not depend
            // on a native takeover to select API-key auth, or restoring OAuth breaks other sessions.
            isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
            var settings = Path.Combine(isolatedDir, ".gemini", "settings.json");
            AtomicFile.WriteAllText(settings, """{"security":{"auth":{"selectedType":"gemini-api-key"}},"advanced":{"ignoreLocalEnv":true}}""");
            env["GEMINI_CLI_HOME"] = isolatedDir;
            // Consult existing trust decisions rather than copying them or granting workspace trust.
            var trusted = Path.Combine(_home, ".gemini", "trustedFolders.json");
            if (File.Exists(trusted)) env["GEMINI_CLI_TRUSTED_FOLDERS_PATH"] = trusted;
        }

        // Disable Claude Code server-side Auto Mode classifier by default for managed providers unless explicitly opted in.
        if (string.Equals(definition.Id, "claude", StringComparison.OrdinalIgnoreCase) && !provider.EnableAutoModeServer)
        {
            env[ClaudeAutoModeServerEnvName] = "0";
        }

        // Never unset keys we explicitly injected.
        unsets.RemoveAll(k => env.ContainsKey(k));
        var extraArgs = cap.ExtraArgs is { Count: > 0 } ? cap.ExtraArgs.ToList() : null;
        if (definition.Id == "agy" && env.ContainsKey("GOOGLE_GEMINI_BASE_URL"))
        {
            if (string.IsNullOrEmpty(fallbackModel)) throw new InvalidOperationException("Select a Gemini model for Antigravity CLI.");
            isolatedDir = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
            EnsurePrivateDirectory(isolatedDir);
            var settingsPath = Path.Combine(isolatedDir, "settings.json");
            var models = new JsonObject();
            foreach (var spec in ResolveEffectiveModels(provider, fallbackModel))
            {
                models["octopus/" + spec.Id] = new JsonObject { ["apiProvider"] = "API_PROVIDER_GOOGLE_GEMINI", ["modelName"] = spec.Id };
            }
            var settings = new JsonObject
            {
                ["modelProvider"] = "gemini",
                ["model"] = "octopus/" + fallbackModel,
                ["customModelsConfig"] = new JsonObject { ["customModels"] = models },
            };
            File.WriteAllText(settingsPath, settings.ToJsonString(), Utf8NoBom);
            extraArgs = ["--settings", settingsPath];
            modelPrefix = "octopus/";
            if (string.IsNullOrEmpty(selectedModelId)) extraArgs.AddRange(["--model", modelPrefix + fallbackModel]);
        }
        return new ProviderMaterialization(env, unsets, modelPrefix, isolatedDir, extraArgs);
    }

    private void SyncClaudeNonSecretFiles(string targetDir)
    {
        var nativeDir = Path.Combine(_home, ".claude");
        if (!Directory.Exists(nativeDir)) return;

        // Copy lightweight non-secret user guidance / skills / commands if absent; never touch credentials or oauthAccount.
        try
        {
            var claudeMd = Path.Combine(nativeDir, "CLAUDE.md");
            var destClaudeMd = Path.Combine(targetDir, "CLAUDE.md");
            if (File.Exists(claudeMd) && !File.Exists(destClaudeMd))
            {
                File.Copy(claudeMd, destClaudeMd, overwrite: false);
            }

            foreach (var subDirName in new[] { "skills", "commands" })
            {
                var src = Path.Combine(nativeDir, subDirName);
                var dst = Path.Combine(targetDir, subDirName);
                if (Directory.Exists(src) && !Directory.Exists(dst) && !File.Exists(dst))
                {
                    try
                    {
                        Directory.CreateSymbolicLink(dst, src);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                    {
                        // Symbolic links may require elevated permissions on Windows; safe to skip.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string? NormalizeBuiltInSlotAlias(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        var trimmed = modelId.Trim();
        var baseAlias = trimmed.IndexOf('[') is var idx and > 0 ? trimmed[..idx] : trimmed;
        if (baseAlias.Equals("default", StringComparison.OrdinalIgnoreCase)) return "default";
        if (baseAlias.Equals("opus", StringComparison.OrdinalIgnoreCase)) return "opus";
        if (baseAlias.Equals("sonnet", StringComparison.OrdinalIgnoreCase)) return "sonnet";
        if (baseAlias.Equals("haiku", StringComparison.OrdinalIgnoreCase)) return "haiku";
        if (baseAlias.Equals("fable", StringComparison.OrdinalIgnoreCase)) return "fable";
        return null;
    }

    private static string? LookupProtocolMap(Dictionary<string, string>? map, string protocolKey)
    {
        if (map is null || map.Count == 0) return null;
        foreach (var (k, v) in map)
        {
            if (string.Equals(k, protocolKey, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }
        return null;
    }
}
