using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

public sealed partial class ProviderMaterializer
{
    private ProviderMaterialization MaterializeDevinModels(
        AgentDefinition definition, AgentProviderCapability cap, ModelProviderRecord provider,
        string? apiKey, string? selectedModelId, string effectiveBaseUrl, string dirKey)
    {
        var models = ResolveEffectiveModels(provider, selectedModelId);
        if (models.Count == 0) throw new InvalidOperationException("Devin requires a model.");
        var api = provider.Protocol == ProviderProtocol.OpenAIResponses ? "responses" : "chat_completions";
        var entries = new JsonArray();
        foreach (var model in models)
        {
            entries.Add((JsonNode)new JsonObject
            {
                ["name"] = model.Id,
                ["base_url"] = effectiveBaseUrl,
                ["api"] = api,
                ["api_key"] = new JsonObject { ["env"] = ProviderKeyEnvName },
                // Schema v0 requires a positive window even for gateways without model metadata.
                ["max_context_tokens"] = model.ContextWindow is > 0 ? model.ContextWindow.Value : 32768,
                ["default"] = entries.Count == 0,
            });
        }
        var content = new JsonObject { ["schema_version"] = 0, ["models"] = entries }.ToJsonString();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        var home = Path.Combine(_paths.DataDirectory, "provider-homes", definition.Id, dirKey);
        var path = Path.Combine(home, $"models-{Convert.ToHexStringLower(digest.AsSpan(0, 12))}.json");
        EnsurePrivateDirectory(home);
        AtomicFile.WriteAllText(path, content);
        EnsurePrivateFile(path);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DEVIN_MODELS_FILE"] = path,
            ["DEVIN_MODEL"] = models[0].Id,
            [ProviderKeyEnvName] = apiKey ?? "",
        };
        return new ProviderMaterialization(env, cap.UnsetEnv, IsolatedConfigDir: home);
    }
}

// The public and Air-Gapped distributions have the same executable name. Validate offline on the executing
// device, never on the device sharing a provider. Don't pass the gateway credential to the validation process.
public sealed class DevinModelValidator(IProcessRunner runner, IAgentScanner? scanner = null)
{
    internal const string Unavailable = "This gateway requires Devin Air-Gapped with a valid models file. Check the installed CLI and selected models.";

    internal async Task<string> ValidateAsync(AgentProfile profile, ManagedClientEnvironment env, CancellationToken cancellationToken)
    {
        var executable = string.IsNullOrWhiteSpace(profile.Command)
            ? scanner?.Find("devin")?.Path : profile.Command.Trim().Trim('"');
        if (executable is null || !Path.IsPathFullyQualified(executable) || !env.TryGetValue("DEVIN_MODELS_FILE", out var path))
        {
            throw new InvalidOperationException(Unavailable);
        }

        var result = await runner.RunAsync(executable, ["models", "validate", "--file", path, "--format", "json"],
            timeout: TimeSpan.FromSeconds(10), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) throw new InvalidOperationException(Unavailable);
        try
        {
            using var output = JsonDocument.Parse(result.StandardOutput);
            if (output.RootElement.ValueKind == JsonValueKind.Object && output.RootElement.TryGetProperty("valid", out var valid)
                && valid.ValueKind == JsonValueKind.True)
            {
                return executable;
            }
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException(Unavailable, e);
        }
        throw new InvalidOperationException(Unavailable);
    }
}
