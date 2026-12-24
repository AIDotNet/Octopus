using Octopus.Mobile.Teams;

namespace Octopus.Mobile.Workspace;

public partial interface IRemoteWorkspace
{
    /// <summary>The team spaces of the account as they were last listed.</summary>
    IReadOnlyList<MobileTeamSpace> Teams => [];

    /// <summary>The team space that is chosen; null is the personal space.</summary>
    string? ActiveTeamId => null;

    Task<IReadOnlyList<MobileTeamSpace>> ListTeamsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamSpace>>([]);

    /// <summary>The cloud and self-hosted computers of a team.</summary>
    Task<IReadOnlyList<MobileTeamMachine>> ListTeamMachinesAsync(string teamId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamMachine>>([]);

    /// <summary>The sessions members of a team share.</summary>
    Task<IReadOnlyList<MobileTeamSession>> ListTeamSessionsAsync(string teamId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamSession>>([]);

    /// <summary>Chooses a team space, or the personal space when <paramref name="teamId"/> is null.</summary>
    void SetActiveTeam(string? teamId)
    {
    }

    /// <summary>
    /// The computer of a team as one of <see cref="Hosts"/>, connected when it is a cloud computer. It can come back
    /// not paired: a self-hosted computer lets this phone in like any other one.
    /// </summary>
    Task<RemoteHost?> OpenTeamMachineAsync(MobileTeamMachine machine, CancellationToken cancellationToken = default) =>
        Task.FromResult<RemoteHost?>(null);
}
