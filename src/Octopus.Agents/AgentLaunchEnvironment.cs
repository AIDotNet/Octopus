using Octopus.Core.Agents;

namespace Octopus.Agents;

/// <summary>
/// Environment layers shared by the ACP and terminal launch compilers and by account-selection preflight, so a
/// predicted launch cannot disagree with the process one.
/// </summary>
public static class AgentLaunchEnvironment
{
    public static bool TryGetFeatureValue(AgentFeature feature, AgentProfile profile, out string value)
    {
        value = "";
        if (!profile.Features.TryGetValue(feature.Id, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        switch (feature.Type)
        {
            case "bool":
                if (!string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                value = string.IsNullOrEmpty(feature.EnvValue) ? "true" : feature.EnvValue;
                return true;
            case "list":
                var items = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (items.Length == 0)
                {
                    return false;
                }
                value = string.Join(',', items);
                return true;
            default:
                value = raw;
                return true;
        }
    }

    public static void ApplyFeatureEnvironment(
        IReadOnlyList<AgentFeature> features,
        AgentProfile profile,
        IDictionary<string, string> environment,
        ISet<string> protectedKeys)
    {
        foreach (var feature in features)
        {
            if (string.IsNullOrEmpty(feature.Env)
                || !TryGetFeatureValue(feature, profile, out var value))
            {
                continue;
            }
            environment[feature.Env] = value;
            protectedKeys.Add(feature.Env);
        }
    }
}
