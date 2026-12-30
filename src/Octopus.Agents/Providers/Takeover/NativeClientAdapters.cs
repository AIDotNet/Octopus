using System.Globalization;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers.Takeover.Editing;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>Native file formats only. Paths come from known clients, never imported provider records.</summary>
internal sealed class NativeClientAdapters(
    ClientConfigPlan plan, IReadOnlyDictionary<string, string> environment, string home,
    string root, string token, ProviderProtocol protocol, List<ManagedModelSpec> models, string model, TimeProvider clock,
    IReadOnlyDictionary<string, string>? slotModels = null)
{
    private string Location(string variable, string fallback) => environment.TryGetValue(variable, out var path) && Path.IsPathFullyQualified(path)
        ? Path.GetFullPath(path) : Path.Combine(home, fallback);

    private string Api => protocol switch
    {
        ProviderProtocol.Anthropic => "anthropic-messages",
        ProviderProtocol.OpenAIResponses => "openai-responses",
        ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "google-generative-ai",
        _ => "openai-completions",
    };

    private string Versioned => root + (protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey ? "/v1beta" : "/v1");
    private string SdkUrl => protocol == ProviderProtocol.Anthropic ? root : Versioned;

    public void Apply(string agentId)
    {
        switch (agentId)
        {
            case "claude": Claude(); break;
            case "codex": Codex(); break;
            case "gemini": Gemini(); break;
            case "opencode": OpenCode(); break;
            case "cline": Cline(); break;
            case "codebuddy": CodeBuddy(); break;
            case "pi": Pi(); break;
            case "rpi": Rpi(); break;
            case "omp": Omp(); break;
            case "deepseek-harness": DeepSeek(); break;
            case "kimi": Kimi(); break;
            case "openclaw": OpenClaw(); break;
            default: throw new NotSupportedException();
        }
    }

    private void Claude()
    {
        var settings = plan.Edit(Path.Combine(Location("CLAUDE_CONFIG_DIR", ".claude"), "settings.json"));
        if (settings.Get("apiKeyHelper") is not null) throw new InvalidOperationException("Conflicting authentication helper.");
        settings.Set("env.ANTHROPIC_BASE_URL", root);
        settings.Set("env.ANTHROPIC_AUTH_TOKEN", token);
        // Claude treats an empty key as unset. Keep the original member's position and surrounding comments for restore.
        if (settings.Get("env.ANTHROPIC_API_KEY") is not null) settings.Set("env.ANTHROPIC_API_KEY", "");
        settings.Set("env.ANTHROPIC_MODEL", model);
        settings.Set("env.ANTHROPIC_DEFAULT_MODEL", model);
        settings.Set("env.ANTHROPIC_DEFAULT_OPUS_MODEL", Slot("flagship", ModelSlotTier.Flagship));
        settings.Set("env.ANTHROPIC_DEFAULT_SONNET_MODEL", Slot("balanced", ModelSlotTier.Balanced));
        settings.Set("env.ANTHROPIC_DEFAULT_HAIKU_MODEL", Slot("fast", ModelSlotTier.Fast));
        string Slot(string key, ModelSlotTier tier) =>
            slotModels is not null && slotModels.TryGetValue(key, out var explicitSlot) && !string.IsNullOrWhiteSpace(explicitSlot)
                ? explicitSlot.Trim()
                : models.Find(m => m.Tier == tier)?.Id ?? model;
    }

    private void Codex()
    {
        var config = plan.Edit(Path.Combine(Location("CODEX_HOME", ".codex"), "config.toml"));
        config.Set("model_provider", "octopus");
        config.Set("model", model);
        const string prefix = "model_providers.octopus.";
        config.Set(prefix + "name", "Octopus");
        config.Set(prefix + "base_url", Versioned);
        config.Set(prefix + "wire_api", "responses");
        config.SetRaw(prefix + "requires_openai_auth", "false");
        config.SetRaw(prefix + "env_key", null);
        config.Set(prefix + "experimental_bearer_token", token);
    }

    private void Gemini()
    {
        // GEMINI_CLI_HOME replaces the home directory, not the .gemini directory itself.
        var dir = Path.Combine(Location("GEMINI_CLI_HOME", home), ".gemini");
        var env = plan.Edit(Path.Combine(dir, ".env"));
        env.Set("GOOGLE_GEMINI_BASE_URL", root);
        env.Set("GEMINI_API_KEY", token);
        env.Set("GEMINI_MODEL", model);
        var settings = plan.Edit(Path.Combine(dir, "settings.json"));
        settings.Set("security.auth.selectedType", "gemini-api-key");
        // Gemini loads just the first .env it finds. A generic project .env would hide the entire managed profile.
        // This does not grant folder trust or override an explicit project .gemini/.env.
        settings.SetRaw("advanced.ignoreLocalEnv", "true");
    }

    private void OpenCode()
    {
        var path = Path.Combine(Location("XDG_CONFIG_HOME", ".config"), "opencode", "opencode.json");
        var config = plan.Edit(File.Exists(path + "c") ? path + "c" : path);
        // OpenCode otherwise adds the schema itself on first launch, leaving a file behind after restore.
        if (config.Get("$schema") is null) config.Set("$schema", "https://opencode.ai/config.json");
        var provider = new JsonObject
        {
            ["name"] = "Octopus",
            ["npm"] = ProviderMaterializer.OpenCodePackage(protocol),
            ["options"] = new JsonObject { ["baseURL"] = Versioned, ["apiKey"] = token },
            ["models"] = ProviderMaterializer.OpenCodeModels(models),
        };
        config.SetRaw("provider.octopus", provider.ToJsonString());
        config.Set("model", "octopus/" + model);
        config.Set("small_model", ProviderMaterializer.OpenCodeSmallModel(models, model));
    }

    private void Cline()
    {
        var dir = Path.Combine(Location("CLINE_DATA_DIR", Path.Combine(Location("CLINE_DIR", ".cline"), "data")), "settings");
        var config = plan.Edit(Path.Combine(dir, "providers.json"));
        var listing = plan.Edit(Path.Combine(dir, "models.json"));
        const string slot = "openai-compatible";
        if (config.Empty)
        {
            config.SetRaw("version", "1");
            config.SetRaw("modes", "{}");
        }
        if (listing.Empty) listing.SetRaw("version", "1");
        var entries = new JsonObject();
        foreach (var spec in models)
        {
            entries[spec.Id] = new JsonObject
            {
                ["id"] = spec.Id,
                ["name"] = spec.EffectiveLabel,
                ["capabilities"] = new JsonArray("streaming", "tools"),
            };
        }
        listing.SetRaw("providers." + slot, new JsonObject
        {
            ["provider"] = new JsonObject { ["name"] = "Octopus", ["baseUrl"] = Versioned, ["defaultModelId"] = model },
            ["models"] = entries,
        }.ToJsonString());
        config.SetRaw("providers." + slot, new JsonObject
        {
            ["settings"] = new JsonObject { ["provider"] = slot, ["apiKey"] = token, ["model"] = model, ["baseUrl"] = Versioned },
            // Cline 3.x discards the entire settings file if the entry has no UTC timestamp.
            ["updatedAt"] = clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["tokenSource"] = "manual",
        }.ToJsonString(), refreshedTimestamp: "updatedAt");
        config.Set("lastUsedProvider", slot);
    }

    private void CodeBuddy()
    {
        var dir = Location("CODEBUDDY_CONFIG_DIR", ".codebuddy");
        var catalog = plan.Edit(Path.Combine(dir, "models.json"));
        // CodeBuddy resolves by id, not by display name. Appending a duplicate leaves the old endpoint active.
        var existing = JsonNode.Parse(catalog.Get("models") ?? "[]") as JsonArray ?? throw new InvalidDataException();
        foreach (var spec in models)
        {
            var selector = JsoncEditor.Selector(("id", spec.Id));
            if (existing.Count(entry => JsoncEditor.ElementMatches(entry, selector)) > 1) throw new InvalidDataException();
            catalog.SetRaw("models." + selector, new JsonObject
            {
                ["name"] = "Octopus: " + spec.Id,
                ["id"] = spec.Id,
                ["vendor"] = "Octopus",
                ["url"] = Versioned + "/chat/completions",
                ["apiKey"] = token,
                ["supportsToolCall"] = true,
            }.ToJsonString());
        }
        plan.Edit(Path.Combine(dir, "settings.json")).Set("model", model);
    }

    private JsonObject PiProvider()
    {
        var entries = new JsonArray();
        foreach (var spec in models)
        {
            entries.Add((JsonNode)ModelEntry(spec));
        }
        return new JsonObject { ["api"] = Api, ["baseUrl"] = SdkUrl, ["apiKey"] = token, ["models"] = entries };
    }

    private static JsonObject ModelEntry(ManagedModelSpec spec)
    {
        var entry = new JsonObject { ["id"] = spec.Id, ["name"] = spec.EffectiveLabel };
        if (spec.ContextWindow is > 0) entry["contextWindow"] = spec.ContextWindow.Value;
        return entry;
    }

    private void Pi()
    {
        var dir = Location("PI_CODING_AGENT_DIR", ".pi/agent");
        plan.Edit(Path.Combine(dir, "models.json")).SetRaw("providers.octopus", PiProvider().ToJsonString());
        var settings = plan.Edit(Path.Combine(dir, "settings.json"));
        settings.Set("defaultProvider", "octopus");
        settings.Set("defaultModel", model);
    }

    private void Rpi()
    {
        var dir = Location("RPI_CODING_AGENT_DIR", ".rpi/agent");
        var entries = new JsonArray();
        foreach (var spec in models)
        {
            var entry = ModelEntry(spec);
            // rpi reads thinking levels from its models.json; without them the model has no reasoning control.
            ProviderMaterializer.AddRpiThinkingMetadata(entry, spec, protocol);
            entries.Add((JsonNode)entry);
        }
        var provider = new JsonObject
        {
            ["api"] = Api,
            ["baseUrl"] = SdkUrl,
            ["apiKey"] = token,
            ["models"] = entries,
        };
        plan.Edit(Path.Combine(dir, "models.json")).SetRaw("providers.octopus", provider.ToJsonString());
        var settings = plan.Edit(Path.Combine(dir, "settings.json"));
        settings.Set("defaultProvider", "octopus");
        settings.Set("defaultModel", model);
    }

    private void Omp()
    {
        var dir = Location("PI_CODING_AGENT_DIR", ".omp/agent");
        var provider = PiProvider();
        provider["auth"] = "apiKey";
        Yaml("models").SetRaw("providers.octopus", provider.ToJsonString());
        Yaml("config").Set("modelRoles.default", "octopus/" + model);
        ClientConfigFile Yaml(string name)
        {
            var path = Path.Combine(dir, name);
            return plan.Edit(!File.Exists(path + ".yml") && File.Exists(path + ".yaml") ? path + ".yaml" : path + ".yml");
        }
    }

    private void DeepSeek()
    {
        var dir = Location("DSH_HOME", ".dsh");
        const string key = "OCTOPUS_GATEWAY_API_KEY";
        plan.Edit(Path.Combine(dir, ".env")).Set(key, token);
        var provider = new JsonObject
        {
            ["displayName"] = "Octopus",
            ["apiKeyEnv"] = key,
            ["api"] = Api,
            ["baseURL"] = SdkUrl,
            ["models"] = PiProvider()["models"]?.DeepClone(),
        };
        // The home patch is applied after each profile, including newly initialized headless, web and desktop profiles.
        var config = plan.Edit(Path.Combine(dir, "cordis.patch.yml"));
        if (config.Get("[id=llm-pi-ai]") is null)
        {
            AddRow(config, "llm-pi-ai", new JsonObject { ["providers"] = new JsonObject { ["octopus"] = provider } });
        }
        else
        {
            config.SetRaw("[id=llm-pi-ai].config.providers.octopus", provider.ToJsonString());
        }
        SetModel(config, "agent-default-model");
        // ACP pins its own model; an ACP patch in the shared layer would target a missing plugin on headless runs.
        var acp = plan.Edit(Path.Combine(dir, "profiles", "acp", "cordis.patch.yml"));
        SetModel(acp, "acp");

        void SetModel(ClientConfigFile file, string id)
        {
            var row = JsoncEditor.Selector(("id", id));
            if (file.Get(row) is null)
            {
                AddRow(file, id, new JsonObject { ["provider"] = "octopus", ["model"] = model });
                return;
            }
            file.Set(row + ".config.provider", "octopus");
            file.Set(row + ".config.model", model);
            file.SetRaw(row + ".config.reasoningEffort", null);
        }

        static void AddRow(ClientConfigFile file, string id, JsonObject value) => file.SetRaw(JsoncEditor.Selector(("id", id)), new JsonObject
        {
            ["id"] = id,
            ["config"] = value,
        }.ToJsonString());
    }

    private void Kimi()
    {
        var config = plan.Edit(Path.Combine(Location("KIMI_CODE_HOME", ".kimi-code"), "config.toml"));
        config.Set("providers.octopus.type", "openai");
        config.Set("providers.octopus.base_url", SdkUrl);
        config.Set("providers.octopus.api_key", token);
        for (var index = 0; index < models.Count; index++)
        {
            var spec = models[index];
            var alias = "octopus-" + index.ToString(CultureInfo.InvariantCulture);
            var path = "models." + alias + ".";
            config.Set(path + "provider", "octopus");
            config.Set(path + "model", spec.Id);
            config.SetRaw(path + "max_context_size", (spec.ContextWindow ?? 131072).ToString(CultureInfo.InvariantCulture));
            config.SetRaw(path + "capabilities", "[\"tool_use\"]");
            if (protocol != ProviderProtocol.OpenAIChat) config.Set(path + "protocol", protocol == ProviderProtocol.Anthropic ? "anthropic" : "openai_responses");
            if (spec.Id == model) config.Set("default_model", alias);
        }
    }

    private void OpenClaw()
    {
        var directory = Location("OPENCLAW_STATE_DIR", ".openclaw");
        var config = plan.Edit(Location("OPENCLAW_CONFIG_PATH", Path.Combine(directory, "openclaw.json")));
        config.SetRaw("models.providers.octopus", PiProvider().ToJsonString());
        var path = "agents.defaults.model";
        if (config.Get(path)?.StartsWith('{') == true)
        {
            // OpenClaw retries a rejected model or key on the user's previous providers unless explicitly disabled.
            if (config.Get(path + ".fallbacks") is not null) config.SetRaw(path + ".fallbacks", "[]");
            path += ".primary";
        }
        config.Set(path, "octopus/" + model);
    }
}
