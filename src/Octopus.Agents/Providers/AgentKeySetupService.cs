using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Providers;

/// <summary>
/// An agent that has no model access yet. <see cref="Existing"/> is a provider of the same vendor that already has a key,
/// so that one click is enough.
/// </summary>
public sealed record AgentKeySetupRequest(ProviderPreset Preset, ModelProviderRecord? Existing);

public enum AgentKeySetupStatus
{
    Saved,
    /// <summary>The vendor refused the key, or it cannot be one.</summary>
    Rejected,
    /// <summary>The vendor could not be asked. Nothing was saved.</summary>
    Unreachable,
    /// <summary>The system has no working secret store.</summary>
    NotStored,
}

/// <param name="BackendRef">The backend to make the agent's default; set when <paramref name="Status"/> is Saved.</param>
public sealed record AgentKeySetupResult(AgentKeySetupStatus Status, string? BackendRef = null);

/// <summary>
/// The last step after installing an agent: one API key, checked with the vendor, kept in the secret store as an ordinary
/// provider that every other agent can use as well.
/// </summary>
public sealed class AgentKeySetupService(IModelProviderService providers, IAgentBackendResolver backends, ILoginEnvironment environment)
{
    /// <summary>What to ask for, or null when the agent has a backend, a key of its own, or no such step.</summary>
    public async Task<AgentKeySetupRequest?> CheckAsync(
        AgentDefinition definition, AgentProfile profile, CancellationToken cancellationToken = default)
    {
        if (definition.ProviderSupport is not { KeySetup: { } setup } support || PresetOf(setup) is not { } preset) return null;
        if (AgentBackendRefs.TryParseProvider(backends.ResolvePreferredBackendRef(definition, profile), out _)) return null;

        var login = await environment.GetAsync(cancellationToken).ConfigureAwait(false);
        if (setup.Env is { Length: > 0 } name
            && (!string.IsNullOrWhiteSpace(profile.Env.GetValueOrDefault(name)) || !string.IsNullOrWhiteSpace(login.GetValueOrDefault(name))))
        {
            return null;
        }
        if (setup.OwnFiles.Any(file => HasContent(file, profile.Env, login))) return null;

        foreach (var provider in SameVendor(preset, support))
        {
            if (await providers.HasSecretAsync(provider.Id, cancellationToken).ConfigureAwait(false)) return new AgentKeySetupRequest(preset, provider);
        }
        return new AgentKeySetupRequest(preset, null);
    }

    /// <summary>Checks <paramref name="key"/> with the vendor and saves it with the models the vendor lists.</summary>
    /// <param name="providerName">The name of a provider that has to be created.</param>
    public async Task<AgentKeySetupResult> SaveAsync(
        AgentDefinition definition, string key, string providerName, CancellationToken cancellationToken = default)
    {
        if (definition.ProviderSupport is not { KeySetup: { } setup } support || PresetOf(setup) is not { } preset)
        {
            throw new ArgumentException("The agent has no key setup.", nameof(definition));
        }
        key = key.Trim();
        // Anything else cannot travel in a header, and the exception for that would quote the key.
        if (key.Length == 0 || !key.All(static c => c is > ' ' and <= '~')) return new AgentKeySetupResult(AgentKeySetupStatus.Rejected);

        // A provider the user added without a key is completed rather than duplicated.
        ModelProviderRecord? record = null;
        foreach (var candidate in SameVendor(preset, support))
        {
            if (await providers.HasSecretAsync(candidate.Id, cancellationToken).ConfigureAwait(false)) continue;
            record = candidate;
            break;
        }
        if (record is null)
        {
            record = ProviderPresets.CreateRecord(preset);
            // An empty id makes the service choose one.
            record.Id = providers.Find(preset.Id) is null ? preset.Id : "";
            record.Name = providerName;
        }

        var test = await providers.TestConnectionAsync(record, key, cancellationToken).ConfigureAwait(false);
        if (!test.Succeeded)
        {
            var refused = test.ErrorMessage is { } error
                && (error.StartsWith("HTTP 401", StringComparison.Ordinal) || error.StartsWith("HTTP 403", StringComparison.Ordinal));
            return new AgentKeySetupResult(refused ? AgentKeySetupStatus.Rejected : AgentKeySetupStatus.Unreachable);
        }
        // The template's models age; what the vendor lists for this key is right.
        if (await providers.FetchRemoteModelsAsync(record, key, cancellationToken).ConfigureAwait(false) is { Count: > 0 } models)
        {
            record.Models = [.. models];
            record.ModelsSyncedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            var saved = await providers.SaveAsync(record, key, cancellationToken).ConfigureAwait(false);
            return new AgentKeySetupResult(AgentKeySetupStatus.Saved, AgentBackendRefs.Provider(saved.Id));
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new AgentKeySetupResult(AgentKeySetupStatus.NotStored);
        }
    }

    private static ProviderPreset? PresetOf(AgentKeySetup setup) => ProviderPresets.FindByIdOrAlias(setup.Preset);

    private IEnumerable<ModelProviderRecord> SameVendor(ProviderPreset preset, AgentProviderCapability support)
    {
        var presetHosts = preset.GetEffectiveEndpoints()
            .Select(static ep => Uri.TryCreate(ep.BaseUrl, UriKind.Absolute, out var u) ? u.Host : null)
            .Where(static h => !string.IsNullOrWhiteSpace(h))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return providers.ListProviders().Where(p => p.Enabled
            && p.GetEnabledEndpoints().Any(ep => support.SupportsProtocol(ep.Protocol)
                && Uri.TryCreate(ep.BaseUrl, UriKind.Absolute, out var address)
                && presetHosts.Contains(address.Host)));
    }

    private static bool HasContent(string file, IReadOnlyDictionary<string, string> profileEnv, IReadOnlyDictionary<string, string> login)
    {
        var home = login.GetValueOrDefault("HOME") ?? login.GetValueOrDefault("USERPROFILE")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var path = AgentSearchPaths.Expand(file, home, name => profileEnv.GetValueOrDefault(name) ?? login.GetValueOrDefault(name));
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
