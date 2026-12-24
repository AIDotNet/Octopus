using Octopus.App.Bots.Groups;
using Octopus.Core.Bots;

namespace Octopus.App.Bots.Live;

/// <summary>
/// Groups live on this computer and may include Bots from other devices. The group service names such a member by
/// device and Bot together, and has to be told which Bot that name stands for.
/// </summary>
public sealed partial class AwBotRuntimeBridge
{
    /// <summary>Every Bot as a group sees it: a remote one is a copy whose id is its group member id.</summary>
    public IReadOnlyList<BotDefinition> BuildGroupCandidates()
    {
        var local = _bots.Bots;
        return [.. local, .. RemoteOnlyBots().Select(AsGroupCandidate)];
    }

    /// <summary>
    /// The Bots behind a group's members. A remote member whose host has not been read yet is shown from what the group
    /// saved about it.
    /// </summary>
    public static IReadOnlyList<BotDefinition> ResolveGroupMembers(BotGroupDefinition group, IReadOnlyList<BotDefinition> candidates)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(candidates);
        var ids = group.Members.Select(static m => m.BotId).ToHashSet(StringComparer.Ordinal);
        List<BotDefinition> members = [.. candidates.Where(b => ids.Contains(b.Id))];
        foreach (var member in group.Members.DistinctBy(static m => m.BotId, StringComparer.Ordinal))
        {
            if (member.Source is { } source && !members.Any(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal)))
            {
                members.Add(BotGroupService.SnapshotBot(member.BotId, source));
            }
        }

        return members;
    }

    /// <summary>The Bots behind a group as listed in the sidebar and the shell.</summary>
    public IReadOnlyList<BotDefinition> ResolveGroupMembers(AwBotGroupEntry group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var candidates = BuildGroupCandidates();
        return GroupService?.FindGroup(group.Id) is { } live
            ? ResolveGroupMembers(live, candidates)
            : [.. candidates.Where(b => group.MemberBotIds.Contains(b.Id, StringComparer.Ordinal))];
    }

    private List<BotDefinition> RemoteOnlyBots()
    {
        var localIds = _bots.Bots.Select(static b => b.Id).ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            return [.. _remoteBotsByHost.Values.SelectMany(static bots => bots).Where(b => !localIds.Contains(b.Id))];
        }
    }

    private static BotGroupMemberReference ToMemberReference(BotDefinition remote) => new()
    {
        HostId = NormalizeRemoteHostId(remote.HostDeviceKey),
        BotId = remote.Id,
        BotName = remote.Name,
        BotColor = remote.Color,
        BotIcon = remote.Icon,
        BotImage = remote.Image,
        AgentId = remote.AgentId,
    };

    private static BotDefinition AsGroupCandidate(BotDefinition remote)
    {
        var source = ToMemberReference(remote);
        var candidate = BotGroupService.SnapshotBot(source.MemberId, source);
        candidate.IsPaused = remote.IsPaused;
        candidate.Chats = remote.Chats;
        candidate.Items = remote.Items;
        return candidate;
    }

    /// <summary>
    /// Replaces remote Bot ids with group member ids and describes them. The group service drops ids it cannot look up,
    /// so a remote Bot sent without this is silently left out.
    /// </summary>
    private (IReadOnlyList<string> Ids, IReadOnlyList<BotGroupMemberReference>? Members) NameRemoteMembers(IReadOnlyList<string> botIds)
    {
        var remotes = RemoteOnlyBots();
        List<string> ids = [];
        List<BotGroupMemberReference> members = [];
        foreach (var id in botIds)
        {
            var reference = remotes
                .Select(ToMemberReference)
                .FirstOrDefault(r => string.Equals(r.MemberId, id, StringComparison.Ordinal) || string.Equals(r.BotId, id, StringComparison.Ordinal));
            ids.Add(reference?.MemberId ?? id);
            if (reference is not null)
            {
                members.Add(reference);
            }
        }

        // Members already in a group keep the description saved with it.
        return (ids, members.Count == 0 ? null : members);
    }
}
