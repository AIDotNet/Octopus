using System.Text.Json.Serialization;

namespace Octopus.Core.Agents;

/// <summary>Wire protocol spoken by a managed model provider (design/20-模型提供商与模型托管.md §3.1).</summary>
public enum ProviderProtocol
{
    /// <summary>Anthropic Messages API (<c>/v1/messages</c>).</summary>
    Anthropic,
    /// <summary>OpenAI Responses API (<c>/v1/responses</c>, preferred by Codex CLI).</summary>
    OpenAIResponses,
    /// <summary>OpenAI Chat Completions API (<c>/v1/chat/completions</c>).</summary>
    OpenAIChat,
    /// <summary>Google Gemini API with custom base URL support.</summary>
    Gemini,
    /// <summary>Official Google <c>GEMINI_API_KEY</c> without a custom gateway URL (usable by Gemini CLI and Antigravity CLI).</summary>
    GeminiOfficialKey,
}

/// <summary>Optional role tier for a managed model, used to populate agent-internal model slots (e.g. Claude Opus/Sonnet/Haiku).</summary>
public enum ModelSlotTier
{
    None,
    Flagship,
    Balanced,
    Fast,
}

/// <summary>How a user gets an agent going with one API key, see <c>AgentKeySetupService</c>.</summary>
public sealed class AgentKeySetup
{
    /// <summary>The id of the built-in provider template the key is for.</summary>
    public string Preset { get; set; } = "";
    /// <summary>The variable the agent reads a key from by itself. When it is set, nothing is asked.</summary>
    public string? Env { get; set; }
    /// <summary>
    /// Files the agent keeps its own login or keys in. One that is not empty means the user has set the agent up outside
    /// Octopus. Only their size is looked at. <c>~</c>, <c>$VAR</c> and <c>%VAR%</c> are expanded.
    /// </summary>
    public List<string> OwnFiles { get; set; } = [];
}

/// <summary>
/// How an agent CLI consumes a managed model provider (design/20-模型提供商与模型托管.md §3.3).
/// Null on <see cref="AgentDefinition.ProviderSupport"/> means the agent does not expose managed provider switching.
/// </summary>
public sealed class AgentProviderCapability
{
    /// <summary>What to ask a user for who has installed the agent and has no model access for it yet; null asks nothing.</summary>
    public AgentKeySetup? KeySetup { get; set; }

    /// <summary>Protocols this agent can talk to directly: <c>anthropic</c>, <c>openAIResponses</c>, <c>openAIChat</c>, <c>gemini</c>, <c>geminiOfficialKey</c>.</summary>
    public List<string> Protocols { get; set; } = [];

    // Some CLI subcommands have a separate model stack that ignores terminal provider flags.
    public bool TerminalOnly { get; set; }

    /// <summary>How to apply a session-scoped provider to this client.</summary>
    public string Strategy { get; set; } = ProviderMaterializeStrategies.Env;

    /// <summary>For <c>env</c> strategy: environment variable holding the provider's base URL (e.g. <c>ANTHROPIC_BASE_URL</c>).</summary>
    public string? BaseUrlEnv { get; set; }

    /// <summary>For <c>env</c> strategy: primary environment variable holding the API key/token.</summary>
    public string? ApiKeyEnv { get; set; }

    /// <summary>For <c>env</c> strategy: optional alternate API key environment variable selectable per provider (e.g. <c>ANTHROPIC_API_KEY</c>).</summary>
    public string? AltApiKeyEnv { get; set; }

    /// <summary>Optional environment variable populated with the chosen model id.</summary>
    public string? ModelEnv { get; set; }

    /// <summary>Optional map from tier id (<c>flagship</c>, <c>balanced</c>, <c>fast</c>) to agent env var (e.g. <c>ANTHROPIC_DEFAULT_OPUS_MODEL</c>).</summary>
    public Dictionary<string, string>? TierModelEnvs { get; set; }

    /// <summary>Optional config-directory env var isolated per provider so OAuth subscription state does not collide (e.g. <c>CLAUDE_CONFIG_DIR</c> or <c>RPI_CODING_AGENT_DIR</c> for the Pi agent-dir overlay).</summary>
    public string? IsolateConfigDirEnv { get; set; }

    /// <summary>Optional prefix prepended to model ids passed on the CLI (e.g. <c>octopus/</c> for OpenCode or <c>openai/</c> for Aider).</summary>
    public string? ModelPrefix { get; set; }

    /// <summary>Optional protocol-keyed model prefix overrides (e.g. Aider: <c>anthropic</c> -> <c>anthropic/</c>, <c>openAIChat</c> -> <c>openai/</c>).</summary>
    public Dictionary<string, string>? ProtocolModelPrefixes { get; set; }

    /// <summary>Optional protocol-keyed base URL env overrides (for multi-protocol <c>env</c> agents like Aider/Goose).</summary>
    public Dictionary<string, string>? ProtocolBaseUrlEnvs { get; set; }

    /// <summary>Optional protocol-keyed API key env overrides.</summary>
    public Dictionary<string, string>? ProtocolApiKeyEnvs { get; set; }

    /// <summary>Optional protocol-keyed static env vars injected when using that protocol (e.g. Goose <c>GOOSE_PROVIDER=openai</c>).</summary>
    public Dictionary<string, Dictionary<string, string>>? ProtocolExtraEnv { get; set; }

    /// <summary>Host/shell env vars unset when launching with a managed provider so stale credentials do not override.</summary>
    public List<string> UnsetEnv { get; set; } = [];

    /// <summary>Optional CLI arguments appended when launching with a managed provider (e.g. OpenHands <c>--override-with-envs</c>).</summary>
    public List<string> ExtraArgs { get; set; } = [];

    /// <summary>When true, <see cref="ModelEnv"/> also receives the resolved <see cref="ProtocolModelPrefixes"/> / <see cref="ModelPrefix"/> (e.g. LiteLLM <c>openai/model</c>).</summary>
    public bool ApplyModelPrefixToModelEnv { get; set; }

    public bool SupportsProtocol(ProviderProtocol protocol)
    {
        var token = ProviderProtocolNames.ToConfigName(protocol);
        return Protocols.Any(p => string.Equals(p, token, StringComparison.OrdinalIgnoreCase));
    }
}

public static class ProviderMaterializeStrategies
{
    public const string Env = "env";
    public const string CodexHomeOverlay = "codexHomeOverlay";
    public const string OpenCodeConfigOverlay = "opencodeConfigOverlay";
    public const string KimiHomeOverlay = "kimiHomeOverlay";
    public const string PiAgentDirOverlay = "piAgentDirOverlay";
    public const string VibeHomeOverlay = "vibeHomeOverlay";
    public const string CrushConfigOverlay = "crushConfigOverlay";
    public const string GrokHomeOverlay = "grokHomeOverlay";
    public const string NanocoderEnvOverlay = "nanocoderEnvOverlay";
    public const string ContinueConfigOverlay = "continueConfigOverlay";
    public const string VtCodeConfigOverlay = "vtcodeConfigOverlay";
    public const string MinimaxDataDirOverlay = "minimaxDataDirOverlay";
    public const string DeepSeekHarnessHomeOverlay = "deepseekHarnessHomeOverlay";
    public const string MiMoConfigOverlay = "mimoConfigOverlay";
    public const string MuseConfigOverlay = "museConfigOverlay";
    public const string DroidConfigOverlay = "droidConfigOverlay";
    public const string KiloConfigOverlay = "kiloConfigOverlay";
    public const string JunieHomeOverlay = "junieHomeOverlay";
    public const string KimchiAgentDirOverlay = "kimchiAgentDirOverlay";
    public const string StakpakConfigOverlay = "stakpakConfigOverlay";
    public const string HarnConfigOverlay = "harnConfigOverlay";
    public const string CrowConfigOverlay = "crowConfigOverlay";
    public const string MinionConfigOverlay = "minionConfigOverlay";
    public const string DevinModelsOverlay = "devinModelsOverlay";
    public const string DimConfigOverlay = "dimConfigOverlay";
    public const string FastAgentConfigOverlay = "fastAgentConfigOverlay";
}

public static class ProviderProtocolNames
{
    public const string Anthropic = "anthropic";
    public const string OpenAIResponses = "openaiResponses";
    public const string OpenAIChat = "openaiChat";
    public const string Gemini = "gemini";
    public const string GeminiOfficialKey = "geminiOfficialKey";

    public static string ToConfigName(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.Anthropic => Anthropic,
        ProviderProtocol.OpenAIResponses => OpenAIResponses,
        ProviderProtocol.OpenAIChat => OpenAIChat,
        ProviderProtocol.Gemini => Gemini,
        ProviderProtocol.GeminiOfficialKey => GeminiOfficialKey,
        _ => Anthropic,
    };

    public static string DisplayLabel(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.Anthropic => "Anthropic",
        ProviderProtocol.OpenAIResponses => "OpenAI Responses",
        ProviderProtocol.OpenAIChat => "OpenAI Chat",
        ProviderProtocol.Gemini => "Gemini",
        ProviderProtocol.GeminiOfficialKey => "Gemini Official Key",
        _ => protocol.ToString(),
    };

    public static string ShortLabel(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.Anthropic => "Anthropic",
        ProviderProtocol.OpenAIResponses => "Responses",
        ProviderProtocol.OpenAIChat => "Chat",
        ProviderProtocol.Gemini => "Gemini",
        ProviderProtocol.GeminiOfficialKey => "Gemini Key",
        _ => protocol.ToString(),
    };

    public static bool TryParseConfigName(string? value, out ProviderProtocol protocol)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            protocol = ProviderProtocol.Anthropic;
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "anthropic":
                protocol = ProviderProtocol.Anthropic;
                return true;
            case "openairesponses" or "openai-responses" or "openai_responses":
                protocol = ProviderProtocol.OpenAIResponses;
                return true;
            case "openaichat" or "openai-chat" or "openai_chat":
                protocol = ProviderProtocol.OpenAIChat;
                return true;
            case "gemini":
                protocol = ProviderProtocol.Gemini;
                return true;
            case "geminiofficialkey" or "gemini-official-key" or "gemini_official_key":
                protocol = ProviderProtocol.GeminiOfficialKey;
                return true;
            default:
                protocol = ProviderProtocol.Anthropic;
                return false;
        }
    }
}

/// <summary>One protocol endpoint hosted under a multi-protocol <see cref="ModelProviderRecord"/>.</summary>
public sealed class ProviderProtocolEndpoint
{
    public ProviderProtocol Protocol { get; set; } = ProviderProtocol.Anthropic;
    public string BaseUrl { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Optional protocol-specific auth env var override (e.g. <c>ANTHROPIC_API_KEY</c> vs <c>ANTHROPIC_AUTH_TOKEN</c>).</summary>
    public string? AuthEnvPreference { get; set; }
    /// <summary>Optional non-secret custom HTTP headers applied in addition to provider-level headers.</summary>
    public Dictionary<string, string> Headers { get; set; } = [];
}

/// <summary>Non-secret metadata for one managed model provider in <c>providers.json</c>. API keys live exclusively in <c>ISecretStore</c>.</summary>
public sealed class ModelProviderRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Explicit upstream model vendor when the provider record itself declares one; a wire protocol alone is not vendor evidence.</summary>
    public string? ModelVendor { get; set; }
    /// <summary>Authentication scheme: static API key (default) or multi-account OAuth subscription.</summary>
    public ProviderAuthKind AuthKind { get; set; } = ProviderAuthKind.ApiKey;
    /// <summary>Non-secret subscription configuration and account pool metadata when <see cref="AuthKind"/> is <see cref="ProviderAuthKind.OAuthSubscription"/>.</summary>
    public ProviderSubscriptionConfig? Subscription { get; set; }
    public ProviderProtocol Protocol { get; set; } = ProviderProtocol.Anthropic;
    public string BaseUrl { get; set; } = "";
    /// <summary>
    /// Authoritative list of protocol endpoints supported by this provider (all sharing the same API key).
    /// When empty (legacy v1/v2 records), <see cref="Protocol"/> and <see cref="BaseUrl"/> act as the sole endpoint.
    /// </summary>
    public List<ProviderProtocolEndpoint> Endpoints { get; set; } = [];
    /// <summary>Optional override of which API key env var to inject for <c>env</c> agents (e.g. <c>ANTHROPIC_API_KEY</c> vs <c>ANTHROPIC_AUTH_TOKEN</c>).</summary>
    public string? AuthEnvPreference { get; set; }
    /// <summary>Non-secret custom HTTP headers forwarded alongside requests.</summary>
    public Dictionary<string, string> Headers { get; set; } = [];
    public bool Enabled { get; set; } = true;
    /// <summary>Isolates config directory per provider when supported by the CLI so official OAuth sessions do not conflict.</summary>
    public bool IsolateConfigDir { get; set; } = true;
    /// <summary>Allows sharing this provider over Octopus's end-to-end encrypted tunnel to remote hosts controlled from this machine.</summary>
    public bool AllowRemoteTunnel { get; set; } = true;
    /// <summary>When false (default), injects <c>CLAUDE_CODE_AUTO_MODE_SERVER=0</c> for Claude Code to suppress incompatible gateway warnings in Auto Mode; enable only if the provider supports Anthropic server-side safeguards pass-through.</summary>
    public bool EnableAutoModeServer { get; set; }
    /// <summary>Optional external identifier supplied by a third-party platform (e.g. New API) to match re-imports.</summary>
    public string? ExternalId { get; set; }
    /// <summary>Optional import source tag (e.g. <c>new-api</c>, <c>deep-link</c>) for display and conflict hints.</summary>
    public string? Source { get; set; }
    public List<ManagedModelSpec> Models { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ModelsSyncedAt { get; set; }

    [JsonIgnore]
    public bool IsOAuthSubscription => AuthKind == ProviderAuthKind.OAuthSubscription;

    [JsonIgnore]
    public bool IsCodexSubscription => IsOAuthSubscription && ProviderSubscriptionKinds.IsOpenAICodex(Subscription?.Kind);

    [JsonIgnore]
    public bool HasEnabledSubscriptionAccount => Subscription?.Accounts.Any(static a => a.Enabled) == true;

    public bool HasUsableSubscriptionAccount(DateTimeOffset now) =>
        Subscription?.Accounts.Any(a => a.IsUsable(now)) == true;

    /// <summary>Returns all configured endpoints, falling back to the legacy single <see cref="Protocol"/>/<see cref="BaseUrl"/> pair.</summary>
    public IReadOnlyList<ProviderProtocolEndpoint> GetEffectiveEndpoints()
    {
        if (Endpoints.Count == 0)
        {
            return
            [
                new ProviderProtocolEndpoint
                {
                    Protocol = Protocol,
                    BaseUrl = BaseUrl,
                    Enabled = true,
                    AuthEnvPreference = AuthEnvPreference,
                },
            ];
        }

        var result = new List<ProviderProtocolEndpoint>(Endpoints.Count);
        var seen = new HashSet<ProviderProtocol>();
        foreach (var ep in Endpoints)
        {
            if (seen.Add(ep.Protocol))
            {
                result.Add(ep);
            }
        }
        return result;
    }

    /// <summary>Returns enabled protocol endpoints for this provider.</summary>
    public IReadOnlyList<ProviderProtocolEndpoint> GetEnabledEndpoints()
    {
        var effective = GetEffectiveEndpoints();
        var result = new List<ProviderProtocolEndpoint>(effective.Count);
        foreach (var ep in effective)
        {
            if (ep.Enabled)
            {
                result.Add(ep);
            }
        }
        return result;
    }

    /// <summary>True when this provider has an enabled endpoint speaking <paramref name="protocol"/>.</summary>
    public bool SupportsProtocol(ProviderProtocol protocol)
    {
        foreach (var ep in GetEffectiveEndpoints())
        {
            if (ep.Enabled && ep.Protocol == protocol)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Looks up the endpoint matching <paramref name="protocol"/>.</summary>
    public bool TryGetEndpoint(ProviderProtocol protocol, out ProviderProtocolEndpoint? endpoint, bool enabledOnly = true)
    {
        foreach (var ep in GetEffectiveEndpoints())
        {
            if (ep.Protocol == protocol && (!enabledOnly || ep.Enabled))
            {
                endpoint = ep;
                return true;
            }
        }

        endpoint = null;
        return false;
    }

    /// <summary>Selects the highest-priority enabled endpoint supported by <paramref name="agentProtocolNames"/>.</summary>
    public bool TryResolveEndpointFor(IReadOnlyList<string>? agentProtocolNames, out ProviderProtocolEndpoint? endpoint)
    {
        if (agentProtocolNames is { Count: > 0 })
        {
            foreach (var raw in agentProtocolNames)
            {
                if (ProviderProtocolNames.TryParseConfigName(raw, out var proto)
                    && TryGetEndpoint(proto, out endpoint, enabledOnly: true))
                {
                    return true;
                }
            }
        }

        endpoint = null;
        return false;
    }

    /// <summary>
    /// Projects this provider onto a single <paramref name="protocol"/> view so single-protocol consumers
    /// (materializers, tunnel specs, inline clients) see the resolved endpoint URL, merged headers, and matching models.
    /// </summary>
    public ModelProviderRecord WithProtocolView(ProviderProtocol protocol)
    {
        TryGetEndpoint(protocol, out var ep, enabledOnly: false);
        var mergedHeaders = new Dictionary<string, string>(Headers, StringComparer.Ordinal);
        if (ep is { Headers.Count: > 0 })
        {
            foreach (var (k, v) in ep.Headers)
            {
                mergedHeaders[k] = v;
            }
        }

        var filteredModels = new List<ManagedModelSpec>(Models.Count);
        foreach (var model in Models)
        {
            if (model.SupportsProtocol(protocol))
            {
                filteredModels.Add(model);
            }
        }

        return new ModelProviderRecord
        {
            Id = Id,
            Name = Name,
            ModelVendor = ModelVendor,
            AuthKind = AuthKind,
            Subscription = Subscription?.Clone(),
            Protocol = protocol,
            BaseUrl = ep is not null ? ep.BaseUrl : BaseUrl,
            Endpoints = ep is not null
                ? [new ProviderProtocolEndpoint { Protocol = ep.Protocol, BaseUrl = ep.BaseUrl, Enabled = ep.Enabled, AuthEnvPreference = ep.AuthEnvPreference, Headers = new Dictionary<string, string>(ep.Headers, StringComparer.Ordinal) }]
                : [],
            AuthEnvPreference = !string.IsNullOrWhiteSpace(ep?.AuthEnvPreference) ? ep.AuthEnvPreference : AuthEnvPreference,
            Headers = mergedHeaders,
            Enabled = Enabled,
            IsolateConfigDir = IsolateConfigDir,
            AllowRemoteTunnel = AllowRemoteTunnel,
            EnableAutoModeServer = EnableAutoModeServer,
            ExternalId = ExternalId,
            Source = Source,
            Models = filteredModels,
            CreatedAt = CreatedAt,
            ModelsSyncedAt = ModelsSyncedAt,
        };
    }

    /// <summary>Mirrors the primary enabled endpoint onto legacy <see cref="Protocol"/> and <see cref="BaseUrl"/> fields.</summary>
    public void SyncLegacyFieldsFromEndpoints()
    {
        if (Endpoints.Count == 0)
        {
            return;
        }

        var primary = Endpoints.FirstOrDefault(static e => e.Enabled) ?? Endpoints[0];
        Protocol = primary.Protocol;
        BaseUrl = primary.BaseUrl;
        if (primary.Protocol == ProviderProtocol.Anthropic && !string.IsNullOrWhiteSpace(primary.AuthEnvPreference))
        {
            AuthEnvPreference = primary.AuthEnvPreference;
        }
    }

    /// <summary>Inserts or updates an endpoint for <paramref name="protocol"/> and keeps legacy fields synchronized.</summary>
    public void UpsertEndpoint(ProviderProtocol protocol, string baseUrl, bool enabled = true, string? authEnvPreference = null)
    {
        if (Endpoints.Count == 0)
        {
            Endpoints.Add(new ProviderProtocolEndpoint
            {
                Protocol = Protocol,
                BaseUrl = BaseUrl,
                Enabled = true,
                AuthEnvPreference = AuthEnvPreference,
            });
        }

        var existing = Endpoints.FirstOrDefault(e => e.Protocol == protocol);
        if (existing is not null)
        {
            existing.BaseUrl = baseUrl;
            existing.Enabled = enabled;
            if (authEnvPreference is not null)
            {
                existing.AuthEnvPreference = authEnvPreference;
            }
        }
        else
        {
            Endpoints.Add(new ProviderProtocolEndpoint
            {
                Protocol = protocol,
                BaseUrl = baseUrl,
                Enabled = enabled,
                AuthEnvPreference = authEnvPreference,
            });
        }

        SyncLegacyFieldsFromEndpoints();
    }
}

/// <summary>One model entry hosted under a <see cref="ModelProviderRecord"/>.</summary>
public sealed class ManagedModelSpec
{
    public string Id { get; set; } = "";
    public string? DisplayName { get; set; }
    public bool Enabled { get; set; } = true;
    public ModelSlotTier Tier { get; set; } = ModelSlotTier.None;
    /// <summary>Supported reasoning effort levels (e.g. <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>, <c>ultra</c>, <c>persistent</c>); null/empty allows all.</summary>
    public List<string>? SupportedEfforts { get; set; }
    public int? ContextWindow { get; set; }
    /// <summary>Optional protocol restriction for multi-protocol providers; null/empty means available across all enabled endpoints.</summary>
    public List<ProviderProtocol>? Protocols { get; set; }

    public bool SupportsProtocol(ProviderProtocol protocol) =>
        Protocols is not { Count: > 0 } || Protocols.Contains(protocol);

    [JsonIgnore]
    public string EffectiveLabel => string.IsNullOrWhiteSpace(DisplayName) ? Id : DisplayName!;
}

/// <summary>A pinned quick-launch combination shown at the top of the "+" menu (Workspace Scheme C).</summary>
public sealed class PinnedLaunchPreset
{
    public string Id { get; set; } = "";
    public string AgentId { get; set; } = "";
    /// <summary>Unified backend reference (<c>provider:&lt;id&gt;</c>, <c>account:&lt;id&gt;</c>, or <c>tunnel:&lt;id&gt;</c>).</summary>
    public string BackendRef { get; set; } = "";
    public string? ModelId { get; set; }
    public string? Effort { get; set; }
    public string? CustomLabel { get; set; }
}

/// <summary>The content of <c>&lt;DataDirectory&gt;/providers.json</c>. Contains zero API keys or secrets.</summary>
public sealed class ProvidersDocument
{
    public const int CurrentVersion = 4;

    public int Version { get; set; } = 1;
    public List<ModelProviderRecord> Providers { get; set; } = [];
    public List<PinnedLaunchPreset> PinnedPresets { get; set; } = [];
}

/// <summary>
/// Non-secret provider descriptor sent from controller to remote host when starting a remote session backed by
/// an encrypted controller API tunnel (design/20-模型提供商与模型托管.md §6.2). Never contains real API keys or upstream URLs.
/// </summary>
public sealed class RemoteTunnelProviderSpec
{
    public string GrantToken { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public ProviderProtocol Protocol { get; set; } = ProviderProtocol.Anthropic;
    public string? AuthEnvPreference { get; set; }
    public bool IsolateConfigDir { get; set; } = true;
    public bool EnableAutoModeServer { get; set; }
    public List<ManagedModelSpec> Models { get; set; } = [];
}

/// <summary>Helpers for constructing and parsing unified <c>BackendRef</c> strings (<c>account:*</c>, <c>provider:*</c>, <c>tunnel:*</c>, <c>pool:octopus</c>).</summary>
public static class AgentBackendRefs
{
    public const string AccountPrefix = "account:";
    public const string ProviderPrefix = "provider:";
    public const string TunnelPrefix = "tunnel:";
    public const string PoolBackendRef = "pool:octopus";

    public static string Account(string accountId) => AccountPrefix + accountId;
    public static string Provider(string providerId) => ProviderPrefix + providerId;
    public static string Tunnel(string providerId) => TunnelPrefix + providerId;

    public static bool IsPool(string? value) =>
        !string.IsNullOrWhiteSpace(value) && string.Equals(value.Trim(), PoolBackendRef, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseAccount(string? value, out string accountId) => TryStripPrefix(value, AccountPrefix, out accountId);
    public static bool TryParseProvider(string? value, out string providerId) => TryStripPrefix(value, ProviderPrefix, out providerId);
    public static bool TryParseTunnel(string? value, out string providerId) => TryStripPrefix(value, TunnelPrefix, out providerId);

    /// <summary>Formats a cross-provider model identifier routed through the unified local gateway (<c>providerId/modelId</c>).</summary>
    public static string FormatRoutedModel(string providerId, string modelId) => $"{providerId.Trim()}/{modelId.Trim()}";

    /// <summary>Splits a routed model identifier on its first <c>/</c> into candidate provider ID and upstream model ID.</summary>
    public static bool TrySplitRoutedModel(string? value, out string providerId, out string modelId)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var trimmed = value.Trim();
            var slash = trimmed.IndexOf('/');
            if (slash > 0 && slash < trimmed.Length - 1)
            {
                providerId = trimmed[..slash];
                modelId = trimmed[(slash + 1)..];
                return true;
            }
        }

        providerId = "";
        modelId = "";
        return false;
    }

    /// <summary>
    /// Strips a leading <c>{providerId}/</c> gateway routing prefix when targeting that single provider directly,
    /// leaving vendor-prefixed models (such as OpenRouter's <c>openai/gpt-5</c>) untouched.
    /// </summary>
    public static string? NormalizeModelForProvider(string? modelId, string? providerId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        if (!string.IsNullOrWhiteSpace(providerId)
            && TrySplitRoutedModel(trimmed, out var routedProviderId, out var bareModelId)
            && string.Equals(routedProviderId, providerId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return bareModelId;
        }

        return trimmed;
    }

    /// <summary>
    /// Normalizes <paramref name="modelId"/> when <paramref name="backendRef"/> targets a specific single provider
    /// (<c>provider:{id}</c>), stripping a redundant <c>{id}/</c> gateway routing prefix.
    /// </summary>
    public static string? NormalizeModelForBackend(string? modelId, string? backendRef)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        return TryParseProvider(backendRef, out var providerId)
            ? NormalizeModelForProvider(modelId, providerId)
            : modelId.Trim();
    }

    private static bool TryStripPrefix(string? value, string prefix, out string id)
    {
        if (!string.IsNullOrWhiteSpace(value) && value.StartsWith(prefix, StringComparison.Ordinal))
        {
            var rest = value[prefix.Length..].Trim();
            if (rest.Length > 0)
            {
                id = rest;
                return true;
            }
        }
        id = "";
        return false;
    }
}

public sealed class AgentTakeoverCapability
{
    public List<string> Protocols { get; set; } = [];
    // Some ACP servers require an interactive vendor login even when the CLI uses a native custom provider.
    public bool TerminalOnly { get; set; }
    public bool Supports(ProviderProtocol protocol) => Protocols.Contains(ProviderProtocolNames.ToConfigName(protocol), StringComparer.OrdinalIgnoreCase);
}
