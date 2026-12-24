using Octopus.Mobile.Teams;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Demo;

public sealed partial class DemoWorkspace
{
    private static readonly DateTimeOffset DemoTeamsSeen = DateTimeOffset.UtcNow;

    private readonly Dictionary<string, MobileTeamMachine[]> _teamMachines = new(StringComparer.Ordinal)
    {
        ["team-eng"] =
        [
            new("tcm-build-01", "team-eng", "构建机", MobileTeamMachineKind.Cloud, "station", "running", IsOnline: true, "operator", "hk-01", ["ci", "hk-01"], DemoTeamsSeen.AddMinutes(-1)),
            new("tsh-gpu-01", "team-eng", "GPU 训练节点", MobileTeamMachineKind.SelfHosted, "team-gpu-01", "offline", IsOnline: false, "viewer", "Linux x64", ["gpu", "a100"], DemoTeamsSeen.AddHours(-4)),
        ],
        ["team-mobile"] =
        [
            new("tsh-mac-01", "team-mobile", "iOS 打包机", MobileTeamMachineKind.SelfHosted, "mac", "online", IsOnline: true, "maintainer", "macOS arm64", ["ios"], DemoTeamsSeen),
        ],
    };

    private readonly Dictionary<string, MobileTeamSession[]> _teamSessions = new(StringComparer.Ordinal)
    {
        ["team-eng"] =
        [
            new("ts-1", "team-eng", "tcm-build-01", "station", "shared-1", "发布前的回归测试", "web-console", "codex", "running", PendingApprovalCount: 1, DemoTeamsSeen.AddMinutes(-3)),
            new("ts-2", "team-eng", "tcm-build-01", "station", "shared-2", "升级数据库迁移", "web-console", "codex", "idle", PendingApprovalCount: 0, DemoTeamsSeen.AddMinutes(-25)),
        ],
    };

    public IReadOnlyList<MobileTeamSpace> Teams { get; private set; } = [];

    public string? ActiveTeamId { get; private set; }

    public Task<IReadOnlyList<MobileTeamSpace>> ListTeamsAsync(CancellationToken cancellationToken = default)
    {
        Teams =
        [
            new("team-eng", "Octopus Core", "octopus-core", "admin", "Team", MemberCount: 6, MachineCount: 2, DemoTeamsSeen.AddDays(-90)),
            new("team-mobile", "移动端小组", "mobile", "member", "Pro", MemberCount: 4, MachineCount: 1, DemoTeamsSeen.AddDays(-30)),
        ];
        return Task.FromResult(Teams);
    }

    public Task<IReadOnlyList<MobileTeamMachine>> ListTeamMachinesAsync(string teamId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamMachine>>(_teamMachines.GetValueOrDefault(teamId) ?? []);

    public Task<IReadOnlyList<MobileTeamSession>> ListTeamSessionsAsync(string teamId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamSession>>(_teamSessions.GetValueOrDefault(teamId) ?? []);

    public void SetActiveTeam(string? teamId) => ActiveTeamId = string.IsNullOrWhiteSpace(teamId) ? null : teamId;

    public Task<RemoteHost?> OpenTeamMachineAsync(MobileTeamMachine machine, CancellationToken cancellationToken = default)
    {
        var known = Hosts.FirstOrDefault(host => host.Id == machine.DeviceId);
        if (known is null)
        {
            known = new RemoteHost(machine.DeviceId ?? machine.Id, machine.Name, machine.IsOnline ? HostLink.Relay : HostLink.Offline, isPaired: false)
            {
                Platform = machine.RegionOrOs,
                LastSeen = machine.LastSeenAt,
            };
            Hosts.Add(known);
        }
        return Task.FromResult<RemoteHost?>(known);
    }

    public Task RemoveHostAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        Hosts.Remove(host);
        return Task.CompletedTask;
    }
}
