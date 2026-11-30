using Octopus.App.Bots.Remote;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

public sealed partial class HostWorkspace
{
    public bool SupportsCrossHostBotGroups => _botGroups is not null && _groupPeers is not null && _groupMemberRuntime is not null;

    public async Task<IReadOnlyList<BotGroupMemberDto>> ListBotGroupCandidatesAsync(CancellationToken cancellationToken = default)
    {
        var local = await OnUi(() => _bots?.Bots.Where(b => b.HostDeviceKey == "local").Select(b => new BotGroupMemberDto
        {
            BotId = b.Id,
            BotName = b.Name,
            BotColor = b.Color,
            BotIcon = b.Icon,
            AgentId = b.AgentId,
            IsPaused = b.IsPaused,
            HostName = _groupPeers?.Description.Name,
        }).ToList() ?? []).ConfigureAwait(false);
        if (_groupPeers is null) return local;
        var peers = await Task.WhenAll(_groupPeers.Hosts.Peers.Select(p => ListPeerMembersAsync(p.Id, cancellationToken))).ConfigureAwait(false);
        return [.. local, .. peers.SelectMany(p => p)];
    }

    private async Task<IReadOnlyList<BotGroupMemberDto>> ListPeerMembersAsync(string hostId, CancellationToken ct)
    {
        var client = _groupPeers?.ClientOf(hostId);
        if (client is not { SupportsBots: true, SupportsAcpGui: true }) return [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var agents = _groupPeers!.AgentsOf(hostId).Where(SharedBotsViewModel.IsGuiAgent).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            var bots = await client.ListBotsAsync(timeout.Token).ConfigureAwait(false);
            return bots.Where(b => agents.Contains(b.AgentId)).Select(b => new BotGroupMemberDto
            {
                BotId = BotGroupMemberIdentity.Create(hostId, b.Id),
                SourceHostId = hostId,
                SourceBotId = b.Id,
                HostName = _groupPeers.HostName(hostId),
                BotName = b.Name,
                BotColor = b.Color,
                BotIcon = b.Icon,
                AgentId = b.AgentId,
                IsPaused = b.IsPaused,
            }).ToArray();
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<BotGroupMemberReference>?> ResolveGroupMembersAsync(IReadOnlyList<string>? ids, string? groupId)
    {
        if (ids is null) return null;
        var foreign = ids.Where(id => !string.IsNullOrWhiteSpace(id) && BotGroupMemberIdentity.TryParse(id, out _, out _)).Distinct(StringComparer.Ordinal).ToArray();
        if (foreign.Length == 0) return null;
        var existing = await OnUi(() => groupId is null ? [] : _botGroups?.FindGroup(groupId)?.Members
            .Where(m => m.Source?.HostId is not null).ToDictionary(m => m.BotId, m => m.Source!.Clone(), StringComparer.Ordinal) ?? []).ConfigureAwait(false);
        var missing = foreign.Where(id => !existing.ContainsKey(id)).ToArray();
        if (missing.Length > 0)
        {
            if (!SupportsCrossHostBotGroups) throw new InvalidOperationException("群所在主机尚不支持跨主机成员。");
            var hostIds = missing.Select(id => BotGroupMemberIdentity.TryParse(id, out var host, out _) ? host : throw new InvalidOperationException("成员来源无效。")).Distinct(StringComparer.Ordinal);
            var snapshots = await Task.WhenAll(hostIds.Select(host => ListPeerMembersAsync(host, CancellationToken.None))).ConfigureAwait(false);
            foreach (var dto in snapshots.SelectMany(list => list))
            {
                existing[dto.BotId] = new BotGroupMemberReference
                {
                    HostId = dto.SourceHostId,
                    BotId = dto.SourceBotId!,
                    BotName = dto.BotName,
                    BotColor = dto.BotColor,
                    BotIcon = dto.BotIcon,
                    AgentId = dto.AgentId,
                };
            }
        }
        return foreign.Select(id => existing.TryGetValue(id, out var member) ? member
            : throw new InvalidOperationException("群所在主机无法使用所选 Bot。请检查成员主机的连接和 Harness，再重新选择。")).ToList();
    }
}
