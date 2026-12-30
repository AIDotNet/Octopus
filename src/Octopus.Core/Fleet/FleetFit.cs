namespace Octopus.Core.Fleet;

public enum FleetFitReason
{
    None,
    SameMachine,
    Offline,
    NotAllowed,
    CannotRunAgents,
    AgentMissing,
    QuotaUsedUp,
    ZonePaused,
}

/// <summary>What is known about a machine when work is about to go there. Unknown values are null and never block.</summary>
/// <param name="Agents">Installed agents; null while the machine has not reported them.</param>
/// <param name="QuotaLeft">Percent left by agent id.</param>
public sealed record FleetMachineFacts(
    string Key,
    bool IsOnline,
    bool CanRunAgents,
    bool IsAllowed,
    FleetZone Zone,
    IReadOnlyCollection<string>? Agents,
    IReadOnlyDictionary<string, double>? QuotaLeft,
    double? CpuPercent,
    int RunningTasks,
    bool HasProject,
    FleetZonePolicy? Policy = null)
{
    public FleetZonePolicy EffectivePolicy => Policy ?? Zone switch
    {
        FleetZone.Production => FleetZonePolicy.Production,
        FleetZone.Lab => FleetZonePolicy.Lab,
        _ => FleetZonePolicy.Default,
    };
}

public sealed record FleetFit(string Key, bool CanTake, FleetFitReason Reason, double Score, bool IsRecommended = false);

/// <summary>Decides which machines can take a piece of work, and which one to suggest.</summary>
public static class FleetMatcher
{
    /// <summary>Below this an agent usually stops in the middle of a task.</summary>
    public const double MinQuotaPercent = 5;

    /// <param name="fromKey">Where the work is now; null for new work, which can stay on this computer.</param>
    public static IReadOnlyList<FleetFit> Rank(IEnumerable<FleetMachineFacts> machines, string? agentId, string? fromKey)
    {
        ArgumentNullException.ThrowIfNull(machines);
        var facts = machines.ToList();
        var fits = facts.Select(m => Fit(m, agentId, fromKey)).ToList();
        // Never suggest machines in zones excluded from automatic recommendation (e.g. production).
        var best = fits.Zip(facts)
            .Where(static p => p.First.CanTake && !p.Second.EffectivePolicy.ExcludeFromRecommendation)
            .OrderByDescending(static p => p.First.Score)
            .Select(static p => p.First)
            .FirstOrDefault();
        return [.. fits.Select(f => f == best ? f with { IsRecommended = true } : f)
            .OrderByDescending(static f => f.CanTake).ThenByDescending(static f => f.Score)];
    }

    private static FleetFit Fit(FleetMachineFacts machine, string? agentId, string? fromKey)
    {
        var policy = machine.EffectivePolicy;
        var quota = agentId is not null && machine.QuotaLeft is { } left && left.TryGetValue(agentId, out var value) ? value : (double?)null;
        var reason = machine.Key == fromKey ? FleetFitReason.SameMachine
            : policy.DispatchPaused ? FleetFitReason.ZonePaused
            : !machine.CanRunAgents ? FleetFitReason.CannotRunAgents
            : !machine.IsOnline ? FleetFitReason.Offline
            : agentId is not null && machine.Agents is { } agents && !agents.Contains(agentId) ? FleetFitReason.AgentMissing
            : quota <= MinQuotaPercent ? FleetFitReason.QuotaUsedUp
            : !machine.IsAllowed ? FleetFitReason.NotAllowed
            : FleetFitReason.None;
        var score = 100 - ((machine.CpuPercent ?? 30) * .6) - (machine.RunningTasks * 8) + ((quota ?? 50) * .3) + (machine.HasProject ? 20 : 0);
        return new FleetFit(machine.Key, reason == FleetFitReason.None, reason, score);
    }
}
