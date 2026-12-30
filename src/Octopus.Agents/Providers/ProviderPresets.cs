using Octopus.Agents.Providers.Subscription;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>Built-in multi-protocol provider templates for the Add Provider gallery.</summary>
public static class ProviderPresets
{
    private static readonly Dictionary<string, string> LegacyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["deepseek"] = "deepseek-anthropic",
        ["deepseek-openai"] = "deepseek-anthropic",
        ["zhipu"] = "zhipu-anthropic",
        ["kimi"] = "kimi-anthropic",
        ["minimax"] = "minimax-anthropic",
        ["custom"] = "custom-gateway",
        ["custom-anthropic"] = "custom-gateway",
        ["custom-openai-responses"] = "custom-gateway",
        ["openai-subscription"] = "openai-codex-subscription",
        ["codex-subscription"] = "openai-codex-subscription",
    };

    public static IReadOnlyList<ProviderPreset> All { get; } =
    [
        new(
            Id: "openai-codex-subscription",
            Name: "ChatGPT Subscription (Codex)",
            NameZh: "ChatGPT 订阅（Codex）",
            Protocol: ProviderProtocol.OpenAIResponses,
            BaseUrl: CodexSubscriptionProtocol.BackendBaseUrl,
            AuthEnvPreference: null,
            DefaultModels:
            [
                new ManagedModelSpec { Id = "gpt-6.3-astra", DisplayName = "GPT-6.3 Astra", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"], ContextWindow = 272_000 },
                new ManagedModelSpec { Id = "gpt-6.2-astra", DisplayName = "GPT-6.2 Astra", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra"], ContextWindow = 272_000 },
                new ManagedModelSpec { Id = "gpt-6.2-sol", DisplayName = "GPT-6.2 Sol", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra"], ContextWindow = 500_000 },
                new ManagedModelSpec { Id = "gpt-6.1-terra", DisplayName = "GPT-6.1 Terra", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra"], ContextWindow = 500_000 },
                new ManagedModelSpec { Id = "gpt-6.1-sol", DisplayName = "GPT-6.1 Sol", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra"], ContextWindow = 500_000 },
                new ManagedModelSpec { Id = "gpt-6-astra", DisplayName = "GPT-6 Astra", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra"], ContextWindow = 272_000 },
                new ManagedModelSpec { Id = "gpt-6-sol", DisplayName = "GPT-6 Sol", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra"], ContextWindow = 272_000 },
                new ManagedModelSpec { Id = "gpt-6-luna", DisplayName = "GPT-6 Luna", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"], ContextWindow = 272_000 },
                new ManagedModelSpec { Id = "gpt-5.6-luna", DisplayName = "GPT-5.6 Luna", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"], ContextWindow = 272_000 },
            ],
            Category: ProviderPresetCategory.Subscription,
            Badge: "CX",
            AccentHex: "#10a37f",
            Description: "Sign in with one or more ChatGPT Plus/Pro/Team subscriptions via Codex OAuth with automatic token refresh, multi-account failover, and quota scheduling.",
            DescriptionZh: "通过 Codex OAuth 登录一个或多个 ChatGPT Plus/Pro/Team 订阅账号，支持自动刷新令牌、多号故障转移、额度感知调度与重置卡。",
            IsFeatured: true,
            RequiresApiKey: false,
            KeyPlaceholder: "",
            DocsUrl: "https://chatgpt.com/codex",
            Endpoints:
            [
                new(ProviderProtocol.OpenAIResponses, CodexSubscriptionProtocol.BackendBaseUrl),
            ],
            AuthKind: ProviderAuthKind.OAuthSubscription,
            SubscriptionKind: ProviderSubscriptionKinds.OpenAICodex,
            ModelVendor: "openai"),
        new(
            Id: "deepseek-anthropic",
            Name: "DeepSeek",
            NameZh: "DeepSeek",
            Protocol: ProviderProtocol.Anthropic,
            BaseUrl: "https://api.deepseek.com/anthropic",
            AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
            DefaultModels:
            [
                new ManagedModelSpec { Id = "deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "deepseek-flash", DisplayName = "DeepSeek Flash", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
            ],
            Category: ProviderPresetCategory.Domestic,
            Badge: "DS",
            AccentHex: "#3b82f6",
            Description: "Official DeepSeek API supporting both Anthropic Messages and OpenAI Chat endpoints with one key.",
            DescriptionZh: "DeepSeek 官方接口，一个 API Key 同时启用 Anthropic 与 OpenAI Chat 双协议。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-xxxxxxxxxxxxxxxx",
            DocsUrl: "https://platform.deepseek.com/api_keys",
            Endpoints:
            [
                new(ProviderProtocol.Anthropic, "https://api.deepseek.com/anthropic", "ANTHROPIC_AUTH_TOKEN"),
                new(ProviderProtocol.OpenAIChat, "https://api.deepseek.com/v1"),
            ]),
        new(
            Id: "anthropic-official",
            Name: "Anthropic Official",
            NameZh: "Anthropic 官方",
            Protocol: ProviderProtocol.Anthropic,
            BaseUrl: "https://api.anthropic.com",
            AuthEnvPreference: "ANTHROPIC_API_KEY",
            DefaultModels:
            [
                new ManagedModelSpec { Id = "claude-fable-5-2", DisplayName = "Claude Fable 5.2", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "claude-opus-5-6", DisplayName = "Claude Opus 5.6", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "claude-sonnet-5-6", DisplayName = "Claude Sonnet 5.6", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high", "xhigh"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "claude-opus-5-5", DisplayName = "Claude Opus 5.5", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"] },
                new ManagedModelSpec { Id = "claude-sonnet-5-5", DisplayName = "Claude Sonnet 5.5", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh"] },
                new ManagedModelSpec { Id = "claude-haiku-5-5", DisplayName = "Claude Haiku 5.5", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high"] },
            ],
            Category: ProviderPresetCategory.Official,
            Badge: "CL",
            AccentHex: "#d97757",
            Description: "Direct Anthropic API key access with full Claude family models and Opus/Sonnet/Haiku slot mapping.",
            DescriptionZh: "Anthropic 官方直连 API Key，支持完整 Claude 家族与三档模型槽位映射。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-ant-api03-...",
            DocsUrl: "https://console.anthropic.com/settings/keys",
            Endpoints:
            [
                new(ProviderProtocol.Anthropic, "https://api.anthropic.com", "ANTHROPIC_API_KEY"),
            ]),
        new(
            Id: "openai-official",
            Name: "OpenAI Official",
            NameZh: "OpenAI 官方",
            Protocol: ProviderProtocol.OpenAIResponses,
            BaseUrl: "https://api.openai.com/v1",
            AuthEnvPreference: null,
            DefaultModels:
            [
                new ManagedModelSpec { Id = "gpt-6.3-astra", DisplayName = "GPT-6.3 Astra", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"] },
                new ManagedModelSpec { Id = "gpt-6.2-sol", DisplayName = "GPT-6.2 Sol", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra"] },
                new ManagedModelSpec { Id = "gpt-6-luna", DisplayName = "GPT-6 Luna", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"] },
            ],
            Category: ProviderPresetCategory.Official,
            Badge: "OA",
            AccentHex: "#10a37f",
            Description: "Official OpenAI API supporting both Responses (preferred by Codex CLI) and Chat Completions.",
            DescriptionZh: "OpenAI 官方接口，同时支持 Responses（Codex CLI 首选）与 Chat Completions 协议。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-proj-...",
            DocsUrl: "https://platform.openai.com/api-keys",
            Endpoints:
            [
                new(ProviderProtocol.OpenAIResponses, "https://api.openai.com/v1"),
                new(ProviderProtocol.OpenAIChat, "https://api.openai.com/v1"),
            ]),
        new(
            Id: "zhipu-anthropic",
            Name: "Zhipu GLM Coding Plan",
            NameZh: "智谱 GLM Coding Plan",
            Protocol: ProviderProtocol.Anthropic,
            BaseUrl: "https://open.bigmodel.cn/api/anthropic",
            AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
            DefaultModels:
            [
                new ManagedModelSpec { Id = "glm-5.4", DisplayName = "GLM-5.4", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "glm-5.3", DisplayName = "GLM-5.3", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "glm-5.3-flash", DisplayName = "GLM-5.3 Flash", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
            ],
            Category: ProviderPresetCategory.Domestic,
            Badge: "ZP",
            AccentHex: "#4f46e5",
            Description: "Official Zhipu endpoints supporting Anthropic Messages and OpenAI Chat for GLM Coding Plan.",
            DescriptionZh: "智谱官方接口，一个 Key 同时支持 Anthropic 与 OpenAI Chat，适配 GLM Coding Plan 套餐。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "xxxxxxxx.xxxxxxxx",
            DocsUrl: "https://open.bigmodel.cn/usercenter/apikeys",
            Endpoints:
            [
                new(ProviderProtocol.Anthropic, "https://open.bigmodel.cn/api/anthropic", "ANTHROPIC_AUTH_TOKEN"),
                new(ProviderProtocol.OpenAIChat, "https://open.bigmodel.cn/api/paas/v4"),
            ]),
        new(
            Id: "openrouter",
            Name: "OpenRouter",
            NameZh: "OpenRouter 聚合网关",
            Protocol: ProviderProtocol.OpenAIChat,
            BaseUrl: "https://openrouter.ai/api/v1",
            AuthEnvPreference: null,
            DefaultModels:
            [
                new ManagedModelSpec { Id = "anthropic/claude-opus-5.6", DisplayName = "Claude Opus 5.6", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "anthropic/claude-sonnet-5.6", DisplayName = "Claude Sonnet 5.6", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high", "xhigh"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "openai/gpt-6.3-astra", DisplayName = "GPT-6.3 Astra", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"] },
                new ManagedModelSpec { Id = "google/gemini-4-carbon", DisplayName = "Gemini 4 Carbon", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh"], ContextWindow = 1_048_576 },
                new ManagedModelSpec { Id = "deepseek/deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "qwen/qwen4-max", DisplayName = "Qwen4 Max", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
            ],
            Category: ProviderPresetCategory.Gateway,
            Badge: "OR",
            AccentHex: "#8b5cf6",
            Description: "Unified API gateway for 300+ models supporting OpenAI Chat, OpenAI Responses, and Anthropic Messages.",
            DescriptionZh: "一个 API Key 聚合全球 300+ 模型，支持 OpenAI Chat / Responses 与 Anthropic 多协议。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-or-v1-...",
            DocsUrl: "https://openrouter.ai/keys",
            Endpoints:
            [
                new(ProviderProtocol.OpenAIChat, "https://openrouter.ai/api/v1"),
                new(ProviderProtocol.Anthropic, "https://openrouter.ai/api", "ANTHROPIC_AUTH_TOKEN"),
                new(ProviderProtocol.OpenAIResponses, "https://openrouter.ai/api/v1", EnabledByDefault: false),
            ]),
        new(
            Id: "nextco-work",
            Name: "NextCo.Work",
            NameZh: "NextCo.Work 渠道商",
            Protocol: ProviderProtocol.Anthropic,
            BaseUrl: "https://nextco.work",
            AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
            DefaultModels:
            [
                new ManagedModelSpec { Id = "claude-opus-5-6", DisplayName = "Claude Opus 5.6", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "claude-sonnet-5-6", DisplayName = "Claude Sonnet 5.6", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high", "xhigh"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "gpt-6.3-astra", DisplayName = "GPT-6.3 Astra", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"] },
                new ManagedModelSpec { Id = "deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high", "max"], ContextWindow = 1_000_000 },
            ],
            Category: ProviderPresetCategory.Gateway,
            Badge: "NC",
            AccentHex: "#0ea5e9",
            Description: "NextCo.Work multi-protocol gateway supporting Anthropic, OpenAI Responses, and OpenAI Chat.",
            DescriptionZh: "NextCo.Work 聚合渠道商，一站支持 Anthropic、OpenAI Responses 与 Chat 多协议直连。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-...",
            DocsUrl: "https://nextco.work",
            Endpoints:
            [
                new(ProviderProtocol.Anthropic, "https://nextco.work", "ANTHROPIC_AUTH_TOKEN"),
                new(ProviderProtocol.OpenAIResponses, "https://nextco.work/v1"),
                new(ProviderProtocol.OpenAIChat, "https://nextco.work/v1"),
            ]),
        new(
            Id: "routin-ai",
            Name: "Routin.ai",
            NameZh: "Routin.ai 聚合网关",
            Protocol: ProviderProtocol.Anthropic,
            BaseUrl: "https://api.routin.ai",
            AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
            DefaultModels:
            [
                new ManagedModelSpec { Id = "claude-opus-5-6", DisplayName = "Claude Opus 5.6", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "xhigh", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "claude-sonnet-5-6", DisplayName = "Claude Sonnet 5.6", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high", "xhigh"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "gpt-6.3-astra", DisplayName = "GPT-6.3 Astra", Enabled = true, Tier = ModelSlotTier.None, SupportedEfforts = ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"] },
                new ManagedModelSpec { Id = "deepseek-flash", DisplayName = "DeepSeek Flash", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
            ],
            Category: ProviderPresetCategory.Gateway,
            Badge: "RT",
            AccentHex: "#6366f1",
            Description: "Routin.ai intelligent model routing gateway with Anthropic, OpenAI Responses, and Chat endpoints.",
            DescriptionZh: "Routin.ai 智能模型路由聚合网关，支持 Anthropic、OpenAI Responses 与 Chat 协议。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-...",
            DocsUrl: "https://routin.ai",
            Endpoints:
            [
                new(ProviderProtocol.Anthropic, "https://api.routin.ai", "ANTHROPIC_AUTH_TOKEN"),
                new(ProviderProtocol.OpenAIResponses, "https://api.routin.ai/v1"),
                new(ProviderProtocol.OpenAIChat, "https://api.routin.ai/v1"),
            ]),
        new(
            Id: "kimi-anthropic",
            Name: "Moonshot Kimi",
            NameZh: "Moonshot Kimi",
            Protocol: ProviderProtocol.Anthropic,
            BaseUrl: "https://api.moonshot.cn/anthropic",
            AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
            DefaultModels:
            [
                new ManagedModelSpec { Id = "kimi-k3.1-pro", DisplayName = "Kimi K3.1 Pro", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "kimi-k3.1-pro-highspeed", DisplayName = "Kimi K3.1 Pro Highspeed", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "kimi-k3", DisplayName = "Kimi K3", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
            ],
            Category: ProviderPresetCategory.Domestic,
            Badge: "KM",
            AccentHex: "#0ea5e9",
            Description: "Moonshot Kimi API supporting both Anthropic Messages and OpenAI Chat protocols.",
            DescriptionZh: "月之暗面 Kimi 接口，支持 Anthropic 与 OpenAI Chat 双协议，擅长超长上下文代码理解。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-xxxxxxxxxxxxxxxx",
            DocsUrl: "https://platform.moonshot.cn/console/api-keys",
            Endpoints:
            [
                new(ProviderProtocol.Anthropic, "https://api.moonshot.cn/anthropic", "ANTHROPIC_AUTH_TOKEN"),
                new(ProviderProtocol.OpenAIChat, "https://api.moonshot.cn/v1"),
            ]),
        new(
            Id: "google-ai-studio",
            Name: "Google AI Studio",
            NameZh: "Google AI Studio",
            Protocol: ProviderProtocol.GeminiOfficialKey,
            BaseUrl: "https://generativelanguage.googleapis.com",
            AuthEnvPreference: null,
            DefaultModels:
            [
                new ManagedModelSpec { Id = "gemini-4-carbon", DisplayName = "Gemini 4 Carbon", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "xhigh"], ContextWindow = 1_048_576 },
                new ManagedModelSpec { Id = "gemini-4-neon", DisplayName = "Gemini 4 Neon", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high", "xhigh"], ContextWindow = 1_048_576 },
                new ManagedModelSpec { Id = "gemini-helium", DisplayName = "Gemini Helium", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high", "xhigh"], ContextWindow = 1_048_576 },
            ],
            Category: ProviderPresetCategory.Official,
            Badge: "GM",
            AccentHex: "#1a73e8",
            Description: "Official GEMINI_API_KEY supporting Gemini CLI, Antigravity CLI (agy), and OpenAI-compatible clients.",
            DescriptionZh: "官方 GEMINI_API_KEY，同时支持 Gemini 官方协议、Gemini 自定义网关与 OpenAI Chat 兼容端点。",
            IsFeatured: true,
            RequiresApiKey: true,
            KeyPlaceholder: "AIzaSy...",
            DocsUrl: "https://aistudio.google.com/apikey",
            Endpoints:
            [
                new(ProviderProtocol.GeminiOfficialKey, "https://generativelanguage.googleapis.com"),
                new(ProviderProtocol.Gemini, "https://generativelanguage.googleapis.com"),
                new(ProviderProtocol.OpenAIChat, "https://generativelanguage.googleapis.com/v1beta/openai", EnabledByDefault: false),
            ]),
        new(
            Id: "ollama-local",
            Name: "Local Ollama",
            NameZh: "本地 Ollama",
            Protocol: ProviderProtocol.OpenAIChat,
            BaseUrl: "http://127.0.0.1:11434/v1",
            AuthEnvPreference: null,
            DefaultModels:
            [
                new ManagedModelSpec { Id = "qwen3-coder:32b", DisplayName = "Qwen3 Coder 32B", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium"] },
                new ManagedModelSpec { Id = "deepseek-r1:32b", DisplayName = "DeepSeek R1 32B", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["medium", "high"] },
            ],
            Category: ProviderPresetCategory.Local,
            Badge: "OL",
            AccentHex: "#71717a",
            Description: "Private offline inference on localhost with OpenAI Chat and Anthropic Messages API support.",
            DescriptionZh: "本机离线隐私推理，无需 API Key，支持 OpenAI Chat 与 Ollama Anthropic 兼容接口。",
            IsFeatured: true,
            RequiresApiKey: false,
            KeyPlaceholder: "Optional for local Ollama",
            DocsUrl: "https://ollama.com",
            Endpoints:
            [
                new(ProviderProtocol.OpenAIChat, "http://127.0.0.1:11434/v1"),
                new(ProviderProtocol.Anthropic, "http://127.0.0.1:11434", "ANTHROPIC_AUTH_TOKEN"),
            ]),
        new(
            Id: "minimax-anthropic",
            Name: "MiniMax",
            NameZh: "MiniMax",
            Protocol: ProviderProtocol.Anthropic,
            BaseUrl: "https://api.minimaxi.com/anthropic",
            AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
            DefaultModels:
            [
                new ManagedModelSpec { Id = "MiniMax-M4", DisplayName = "MiniMax M4", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high"] },
                new ManagedModelSpec { Id = "MiniMax-M3", DisplayName = "MiniMax M3", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high"] },
                new ManagedModelSpec { Id = "MiniMax-M3.1-Flash", DisplayName = "MiniMax M3.1 Flash", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
            ],
            Category: ProviderPresetCategory.Domestic,
            Badge: "MM",
            AccentHex: "#ec4899",
            Description: "MiniMax M4 / M3 coding endpoints with both Anthropic Messages and OpenAI Chat protocols.",
            DescriptionZh: "MiniMax M4 / M3 编程增强接口，支持 Anthropic 与 OpenAI Chat 双协议。",
            IsFeatured: false,
            RequiresApiKey: true,
            KeyPlaceholder: "eyJhbGciOi...",
            DocsUrl: "https://platform.minimaxi.com",
            Endpoints:
            [
                new(ProviderProtocol.Anthropic, "https://api.minimaxi.com/anthropic", "ANTHROPIC_AUTH_TOKEN"),
                new(ProviderProtocol.OpenAIChat, "https://api.minimaxi.com/v1"),
            ]),
        new(
            Id: "dashscope-qwen",
            Name: "Alibaba DashScope (Qwen)",
            NameZh: "阿里百炼 · 通义千问",
            Protocol: ProviderProtocol.OpenAIChat,
            BaseUrl: "https://dashscope.aliyuncs.com/compatible-mode/v1",
            AuthEnvPreference: null,
            DefaultModels:
            [
                new ManagedModelSpec { Id = "qwen4-max", DisplayName = "Qwen4 Max", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "qwen3.6-plus", DisplayName = "Qwen3.6 Plus", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "qwen3-coder-plus", DisplayName = "Qwen3 Coder Plus", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium", "high"] },
            ],
            Category: ProviderPresetCategory.Domestic,
            Badge: "QW",
            AccentHex: "#7c3aed",
            Description: "Alibaba Cloud DashScope with OpenAI Chat and Anthropic-compatible endpoints for Qwen models.",
            DescriptionZh: "阿里云百炼接口，同时支持 OpenAI Chat 与 Anthropic 兼容接入点。",
            IsFeatured: false,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-xxxxxxxxxxxxxxxx",
            DocsUrl: "https://bailian.console.aliyun.com",
            Endpoints:
            [
                new(ProviderProtocol.OpenAIChat, "https://dashscope.aliyuncs.com/compatible-mode/v1"),
                new(ProviderProtocol.Anthropic, "https://dashscope.aliyuncs.com/apps/anthropic", "ANTHROPIC_AUTH_TOKEN"),
            ]),
        new(
            Id: "volcengine-ark",
            Name: "Volcengine Ark (Doubao)",
            NameZh: "火山方舟 · Doubao Coding",
            Protocol: ProviderProtocol.Anthropic,
            BaseUrl: "https://ark.cn-beijing.volces.com/api/coding",
            AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
            DefaultModels:
            [
                new ManagedModelSpec { Id = "doubao-seed-2.0-code", DisplayName = "Doubao Seed 2.0 Code", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high"] },
                new ManagedModelSpec { Id = "doubao-seed-code", DisplayName = "Doubao Seed Code", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high"] },
                new ManagedModelSpec { Id = "ark-code-latest", DisplayName = "Ark Code Auto", Enabled = true, Tier = ModelSlotTier.Fast, SupportedEfforts = ["low", "medium"] },
            ],
            Category: ProviderPresetCategory.Domestic,
            Badge: "VE",
            AccentHex: "#0284c7",
            Description: "ByteDance Volcengine Ark dedicated coding endpoints supporting Anthropic and OpenAI protocols.",
            DescriptionZh: "字节火山方舟 Coding 专属端点，支持 Anthropic、OpenAI Responses 与 OpenAI Chat。",
            IsFeatured: false,
            RequiresApiKey: true,
            KeyPlaceholder: "ark-xxxxxxxx-xxxx",
            DocsUrl: "https://console.volcengine.com/ark",
            Endpoints:
            [
                new(ProviderProtocol.Anthropic, "https://ark.cn-beijing.volces.com/api/coding", "ANTHROPIC_AUTH_TOKEN"),
                new(ProviderProtocol.OpenAIResponses, "https://ark.cn-beijing.volces.com/api/v3"),
                new(ProviderProtocol.OpenAIChat, "https://ark.cn-beijing.volces.com/api/v3"),
            ]),
        new(
            Id: "siliconflow",
            Name: "SiliconFlow",
            NameZh: "硅基流动 SiliconFlow",
            Protocol: ProviderProtocol.OpenAIChat,
            BaseUrl: "https://api.siliconflow.cn/v1",
            AuthEnvPreference: null,
            DefaultModels:
            [
                new ManagedModelSpec { Id = "deepseek-ai/DeepSeek-V4-Pro", DisplayName = "DeepSeek V4 Pro", Enabled = true, Tier = ModelSlotTier.Flagship, SupportedEfforts = ["low", "medium", "high", "max"], ContextWindow = 1_000_000 },
                new ManagedModelSpec { Id = "Qwen/Qwen4-35B-A3B", DisplayName = "Qwen4 35B A3B", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium", "high"] },
            ],
            Category: ProviderPresetCategory.Gateway,
            Badge: "SF",
            AccentHex: "#14b8a6",
            Description: "High-speed open-weight inference cloud aggregating DeepSeek, Qwen, and GLM models.",
            DescriptionZh: "国内高速开源模型推理云，聚合 DeepSeek、Qwen、GLM 等主流开源模型。",
            IsFeatured: false,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-xxxxxxxxxxxxxxxx",
            DocsUrl: "https://cloud.siliconflow.cn/account/ak",
            Endpoints:
            [
                new(ProviderProtocol.OpenAIChat, "https://api.siliconflow.cn/v1"),
            ]),
        new(
            Id: "lmstudio-local",
            Name: "LM Studio Local",
            NameZh: "LM Studio 本地服务",
            Protocol: ProviderProtocol.OpenAIChat,
            BaseUrl: "http://127.0.0.1:1234/v1",
            AuthEnvPreference: null,
            DefaultModels:
            [
                new ManagedModelSpec { Id = "local-model", DisplayName = "Active Local Model", Enabled = true, Tier = ModelSlotTier.Balanced, SupportedEfforts = ["low", "medium"] },
            ],
            Category: ProviderPresetCategory.Local,
            Badge: "LM",
            AccentHex: "#64748b",
            Description: "Connect to LM Studio Local Server (port 1234) and fetch loaded GGUF or MLX models.",
            DescriptionZh: "连接本机 LM Studio Local Server（默认 1234 端口），支持一键拉取已加载的 GGUF/MLX 模型。",
            IsFeatured: false,
            RequiresApiKey: false,
            KeyPlaceholder: "Optional for LM Studio",
            DocsUrl: "https://lmstudio.ai",
            Endpoints:
            [
                new(ProviderProtocol.OpenAIChat, "http://127.0.0.1:1234/v1"),
                new(ProviderProtocol.Anthropic, "http://127.0.0.1:1234", "ANTHROPIC_AUTH_TOKEN", EnabledByDefault: false),
            ]),
        new(
            Id: "custom-gateway",
            Name: "Custom Gateway",
            NameZh: "自定义网关",
            Protocol: ProviderProtocol.OpenAIChat,
            BaseUrl: "",
            AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
            DefaultModels: [],
            Category: ProviderPresetCategory.Custom,
            Badge: "GW",
            AccentHex: "#6366f1",
            Description: "Connect internal gateways, NewAPI, OneAPI, or LiteLLM and enable any combination of protocols.",
            DescriptionZh: "适配公司内网网关、NewAPI / OneAPI / LiteLLM 等自建中转站，按需勾选多个协议。",
            IsFeatured: false,
            RequiresApiKey: true,
            KeyPlaceholder: "sk-...",
            DocsUrl: null,
            Endpoints:
            [
                new(ProviderProtocol.OpenAIChat, "", EnabledByDefault: true),
                new(ProviderProtocol.Anthropic, "", "ANTHROPIC_AUTH_TOKEN", EnabledByDefault: false),
                new(ProviderProtocol.OpenAIResponses, "", EnabledByDefault: false),
                new(ProviderProtocol.Gemini, "", EnabledByDefault: false),
            ]),
    ];

    public static ProviderPreset? FindByIdOrAlias(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var trimmed = id.Trim();
        var direct = All.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
        if (direct is not null) return direct;
        return LegacyAliases.TryGetValue(trimmed, out var canonical)
            ? All.FirstOrDefault(p => string.Equals(p.Id, canonical, StringComparison.OrdinalIgnoreCase))
            : null;
    }

    public static ModelProviderRecord CreateRecord(ProviderPreset preset, bool preferChinese = false)
    {
        var endpoints = preset.GetEffectiveEndpoints()
            .Select(static ep => new ProviderProtocolEndpoint
            {
                Protocol = ep.Protocol,
                BaseUrl = ep.BaseUrl,
                Enabled = ep.EnabledByDefault,
                AuthEnvPreference = ep.AuthEnvPreference,
            })
            .ToList();

        var record = new ModelProviderRecord
        {
            Id = "",
            Name = preferChinese ? preset.NameZh : preset.Name,
            ModelVendor = preset.ModelVendor,
            AuthKind = preset.AuthKind,
            Subscription = preset.AuthKind == ProviderAuthKind.OAuthSubscription
                ? new ProviderSubscriptionConfig
                {
                    Kind = preset.SubscriptionKind ?? ProviderSubscriptionKinds.OpenAICodex,
                    SwitchMode = ProviderSubscriptionSwitchModes.Failover,
                }
                : null,
            Protocol = preset.Protocol,
            BaseUrl = preset.BaseUrl,
            Endpoints = endpoints,
            AuthEnvPreference = preset.AuthEnvPreference,
            Enabled = true,
            IsolateConfigDir = true,
            AllowRemoteTunnel = preset.Category != ProviderPresetCategory.Local,
            Models = preset.DefaultModels.Select(m => new ManagedModelSpec
            {
                Id = m.Id,
                DisplayName = m.DisplayName,
                Enabled = m.Enabled,
                Tier = m.Tier,
                SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                ContextWindow = m.ContextWindow,
                Protocols = m.Protocols is { Count: > 0 } ? [.. m.Protocols] : null,
            }).ToList(),
        };
        record.SyncLegacyFieldsFromEndpoints();
        return record;
    }
}
