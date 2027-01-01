using System.Security.Cryptography;
using System.Text;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Providers;

/// <summary>
/// Compiles a <see cref="ModelProviderRecord"/> (or a remote tunnel loopback endpoint) into isolated per-agent
/// environment variables and overlay configuration files without mutating the user's native CLI directories
/// (design/20-模型提供商与模型托管.md §4.2).
/// </summary>
public sealed partial class ProviderMaterializer
{
    public const string ProviderKeyEnvName = "OCTOPUS_PROVIDER_KEY";
    public const string OpenCodeConfigContentEnv = "OPENCODE_CONFIG_CONTENT";
    public const string OpenCodeProviderId = "octopus";
    public const string RpiExtensionsDirEnv = "RPI_EXTENSIONS_DIR";
    public const string ClaudeAutoModeServerEnvName = "CLAUDE_CODE_AUTO_MODE_SERVER";
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lock[] OverlayLocks = [.. Enumerable.Range(0, 32).Select(static _ => new Lock())];

    private readonly IAppPaths _paths;
    private readonly string _home;

    internal string NativeHome => _home;

    public ProviderMaterializer(IAppPaths paths, string? home = null)
    {
        _paths = paths;
        _home = home ?? (paths is FixedAppPaths ? Path.Combine(paths.DataDirectory, "client-home")
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    public ProviderMaterialization Materialize(
        AgentDefinition definition,
        ModelProviderRecord provider,
        string? apiKey,
        string? selectedModelId = null,
        string? baseUrlOverride = null,
        string? dirKeyOverride = null) =>
        MaterializeClient(definition, provider, apiKey, selectedModelId, baseUrlOverride, dirKeyOverride, officialOpenAi: null);

    internal ProviderMaterialization MaterializeClient(
        AgentDefinition definition, ModelProviderRecord provider, string? apiKey, string? selectedModelId,
        string? baseUrlOverride, string? dirKeyOverride, bool? officialOpenAi)
    {
        var cap = definition.ProviderSupport
            ?? throw new InvalidOperationException($"Agent '{definition.Id}' does not declare providerSupport.");

        var effectiveBaseUrl = string.IsNullOrWhiteSpace(baseUrlOverride)
            ? provider.BaseUrl.Trim().TrimEnd('/')
            : baseUrlOverride.Trim().TrimEnd('/');
        var dirKey = SanitizeKey(dirKeyOverride ?? provider.Id);
        var scopedHome = cap.Strategy is ProviderMaterializeStrategies.JunieHomeOverlay or ProviderMaterializeStrategies.KimchiAgentDirOverlay
            or ProviderMaterializeStrategies.StakpakConfigOverlay or ProviderMaterializeStrategies.HarnConfigOverlay
            or ProviderMaterializeStrategies.CrowConfigOverlay or ProviderMaterializeStrategies.MinionConfigOverlay
            or ProviderMaterializeStrategies.FastAgentConfigOverlay;
        var modelHome = scopedHome || cap.Strategy is ProviderMaterializeStrategies.CodexHomeOverlay or ProviderMaterializeStrategies.KimiHomeOverlay
            or ProviderMaterializeStrategies.DeepSeekHarnessHomeOverlay or ProviderMaterializeStrategies.DroidConfigOverlay
            or ProviderMaterializeStrategies.DevinModelsOverlay or ProviderMaterializeStrategies.DimConfigOverlay;
        if (scopedHome)
        {
            // A reconnect may allocate a different loopback path for the same device and model.
            // Clients that reread their configuration must retain the route of the running process.
            var model = string.IsNullOrWhiteSpace(selectedModelId)
                ? provider.Models.FirstOrDefault(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id))?.Id
                : selectedModelId.Trim();
            dirKey += "." + ProviderGateway.Fingerprint($"{provider.Protocol}\n{effectiveBaseUrl}\n{model}")[..24];
        }
        else if (modelHome && dirKeyOverride is null && !string.IsNullOrWhiteSpace(selectedModelId))
        {
            // Keep the original home (including history) for the default model. These clients also read the
            // selection from disk after launch, so a different model must not replace a live session's config.
            var defaultModel = cap.Strategy switch
            {
                ProviderMaterializeStrategies.CodexHomeOverlay => ResolveCodexDefaultModel(provider, null),
                ProviderMaterializeStrategies.DeepSeekHarnessHomeOverlay => DefaultHarnessModel(EnabledHarnessModels(provider)),
                _ => provider.Models.FirstOrDefault(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id))?.Id,
            };
            if (selectedModelId.Trim() != defaultModel)
            {
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(selectedModelId.Trim()));
                dirKey += "." + Convert.ToHexStringLower(hash.AsSpan(0, 12));
            }
        }

        if (!modelHome) return MaterializeOverlay();

        // Concurrent launches share a model home. Windows can reject competing atomic replacements of the same file.
        // Keep multi-file writes together without retaining a lock for every model ever launched.
        var index = (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(dirKey) % (uint)OverlayLocks.Length;
        lock (OverlayLocks[index])
        {
            return MaterializeOverlay();
        }

        ProviderMaterialization MaterializeOverlay() => cap.Strategy switch
        {
            ProviderMaterializeStrategies.CodexHomeOverlay =>
                MaterializeCodexHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey, officialOpenAi),
            ProviderMaterializeStrategies.OpenCodeConfigOverlay =>
                MaterializeOpenCodeOverlay(cap, provider, apiKey, selectedModelId, effectiveBaseUrl),
            ProviderMaterializeStrategies.KimiHomeOverlay =>
                MaterializeKimiHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.PiAgentDirOverlay =>
                MaterializePiAgentDir(definition, cap, provider, apiKey, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.VibeHomeOverlay =>
                MaterializeVibeHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.CrushConfigOverlay =>
                MaterializeCrushConfig(definition, cap, provider, apiKey, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.GrokHomeOverlay =>
                MaterializeGrokHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.NanocoderEnvOverlay =>
                MaterializeNanocoderEnv(cap, provider, apiKey, effectiveBaseUrl),
            ProviderMaterializeStrategies.ContinueConfigOverlay =>
                MaterializeContinueConfig(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.VtCodeConfigOverlay =>
                MaterializeVtCodeConfig(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.MinimaxDataDirOverlay =>
                MaterializeMinimaxDataDir(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.DeepSeekHarnessHomeOverlay =>
                MaterializeDeepSeekHarnessHome(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.MiMoConfigOverlay =>
                MaterializeMiMoConfig(cap, provider, apiKey, selectedModelId, effectiveBaseUrl),
            ProviderMaterializeStrategies.MuseConfigOverlay =>
                MaterializeMuseConfig(cap, provider, apiKey, selectedModelId, effectiveBaseUrl),
            ProviderMaterializeStrategies.DroidConfigOverlay =>
                MaterializeDroidConfig(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.CrowConfigOverlay =>
                MaterializeCrowConfig(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.MinionConfigOverlay =>
                MaterializeMinionConfig(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.DevinModelsOverlay =>
                MaterializeDevinModels(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.DimConfigOverlay =>
                MaterializeDimConfig(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            ProviderMaterializeStrategies.KiloConfigOverlay or ProviderMaterializeStrategies.JunieHomeOverlay
                or ProviderMaterializeStrategies.KimchiAgentDirOverlay or ProviderMaterializeStrategies.StakpakConfigOverlay
                or ProviderMaterializeStrategies.HarnConfigOverlay or ProviderMaterializeStrategies.FastAgentConfigOverlay =>
                MaterializeCommunity(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
            _ =>
                MaterializeEnv(definition, cap, provider, apiKey, selectedModelId, effectiveBaseUrl, dirKey),
        };
    }

    /// <summary>Materializes a remote controller API tunnel descriptor pointing at the remote host's loopback proxy.</summary>
    public ProviderMaterialization MaterializeTunnel(
        AgentDefinition definition,
        RemoteTunnelProviderSpec spec,
        string loopbackBaseUrl,
        string? selectedModelId = null)
    {
        var synthetic = new ModelProviderRecord
        {
            Id = "tunnel_" + ProviderGateway.Fingerprint(spec.GrantToken),
            Name = spec.DisplayName,
            Protocol = spec.Protocol,
            BaseUrl = loopbackBaseUrl,
            AuthEnvPreference = spec.AuthEnvPreference,
            IsolateConfigDir = spec.IsolateConfigDir,
            EnableAutoModeServer = spec.EnableAutoModeServer,
            Models = spec.Models,
        };
        var fakeKey = "oct-tunnel-" + spec.GrantToken;
        return ManagedClientConfiguration.Create(this, definition, synthetic, loopbackBaseUrl, fakeKey, selectedModelId, false);
    }

    private static List<ManagedModelSpec> ResolveEffectiveModels(ModelProviderRecord provider, string? selectedModelId)
    {
        var enabled = provider.Models.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id)).ToList();
        var normalized = NormalizeSelectedModelForProvider(provider, enabled, selectedModelId);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            var existingIdx = enabled.FindIndex(m => string.Equals(m.Id, normalized, StringComparison.OrdinalIgnoreCase));
            if (existingIdx < 0)
            {
                enabled.Insert(0, new ManagedModelSpec { Id = normalized, DisplayName = normalized, Enabled = true });
            }
            else if (existingIdx > 0)
            {
                // Promote the explicitly selected model to index 0 so generated catalogs (such as Codex
                // catalog.json) assign it priority 1 instead of defaulting to the first configured model.
                var selected = enabled[existingIdx];
                enabled.RemoveAt(existingIdx);
                enabled.Insert(0, selected);
            }
        }
        return enabled;
    }

    private static string? NormalizeSelectedModelForProvider(
        ModelProviderRecord provider,
        List<ManagedModelSpec> enabled,
        string? selectedModelId)
    {
        if (string.IsNullOrWhiteSpace(selectedModelId))
        {
            return null;
        }

        var trimmed = selectedModelId.Trim();
        if (enabled.Any(m => string.Equals(m.Id, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return trimmed;
        }

        return AgentBackendRefs.NormalizeModelForProvider(trimmed, provider.Id);
    }

    /// <summary>Builds a human-readable, secret-free preview of local gateway and remote-tunnel materialization for Settings UI.</summary>
    public static string BuildPreviewText(ModelProviderRecord provider)
    {
        var sb = new StringBuilder();
        var baseUrl = "http://127.0.0.1:<port>" + (provider.Protocol is ProviderProtocol.OpenAIResponses or ProviderProtocol.OpenAIChat ? "/v1" : "");
        var enabledModels = provider.Models.Where(m => m.Enabled).ToList();
        var flagship = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Flagship)?.Id ?? enabledModels.FirstOrDefault()?.Id ?? "";
        var balanced = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Balanced)?.Id ?? flagship;
        var fast = enabledModels.FirstOrDefault(m => m.Tier == ModelSlotTier.Fast)?.Id ?? balanced;

        if (provider.Protocol == ProviderProtocol.Anthropic)
        {
            var keyVar = string.IsNullOrWhiteSpace(provider.AuthEnvPreference) ? "ANTHROPIC_AUTH_TOKEN" : provider.AuthEnvPreference;
            sb.AppendLine("# Claude Code (Octopus · Isolated Config Dir)");
            sb.AppendLine($"CLAUDE_CONFIG_DIR=\"<DataDirectory>/provider-homes/claude/{provider.Id}\"");
            sb.AppendLine($"ANTHROPIC_BASE_URL=\"{baseUrl}\"");
            sb.AppendLine($"{keyVar}=\"<local session credential>\"");
            if (!provider.EnableAutoModeServer) sb.AppendLine($"{ClaudeAutoModeServerEnvName}=\"0\"");
            if (!string.IsNullOrEmpty(flagship)) sb.AppendLine($"ANTHROPIC_DEFAULT_OPUS_MODEL=\"{flagship}\"");
            if (!string.IsNullOrEmpty(balanced)) sb.AppendLine($"ANTHROPIC_DEFAULT_SONNET_MODEL=\"{balanced}\"");
            if (!string.IsNullOrEmpty(fast)) sb.AppendLine($"ANTHROPIC_DEFAULT_HAIKU_MODEL=\"{fast}\"");
        }
        else if (provider.Protocol is ProviderProtocol.OpenAIResponses or ProviderProtocol.OpenAIChat)
        {
            sb.AppendLine("# 1) Codex CLI (Isolated CODEX_HOME, does not modify ~/.codex)");
            sb.AppendLine($"CODEX_HOME=\"<DataDirectory>/provider-homes/codex/{provider.Id}\"");
            sb.AppendLine($"{ProviderKeyEnvName}=\"<local session credential>\"");
            sb.AppendLine($"# config.toml -> model_provider = \"octopus\", wire_api = \"responses\", base_url = \"{baseUrl}\"");
            sb.AppendLine();
            sb.AppendLine("# 2) OpenCode (Deep-merged into OPENCODE_CONFIG_CONTENT)");
            sb.AppendLine($"# provider.octopus.options.baseURL = \"{baseUrl}\", model = \"octopus/<modelId>\"");
        }
        else
        {
            sb.AppendLine("# Gemini CLI / Antigravity CLI");
            sb.AppendLine("GEMINI_API_KEY=\"<local session credential>\"");
            sb.AppendLine($"GOOGLE_GEMINI_BASE_URL=\"{baseUrl}\"");
        }

        if (provider.AllowRemoteTunnel)
        {
            sb.AppendLine();
            sb.AppendLine("# Remote Host Encrypted API Tunnel (Remote CLI -> 127.0.0.1 -> SecureChannel -> Local -> Upstream)");
            sb.AppendLine("# Remote process receives ONLY a short-lived grant token; real API key never leaves this computer.");
            sb.AppendLine("BASE_URL=\"http://127.0.0.1:<ephemeral>/t/<grantToken>\"");
            sb.AppendLine("TOKEN=\"oct-tunnel-<grantToken>\"");
        }

        return sb.ToString().TrimEnd();
    }

    private static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }
    }

    private static void EnsurePrivateFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }
    }

    private static string EscapeYamlDoubleQuoted(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string EscapeToml(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string SanitizeKey(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.Length == 0 ? "default" : sb.ToString();
    }
}
