using Octopus.Agents.Sessions;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Headless;

public sealed partial class HeadlessHostWorkspace
{
    private readonly IAgentSessionService? _agentSessions;

    private Project SessionProjectLocked(string projectId) =>
        ActiveProjectsLocked().FirstOrDefault(p => p.Id == projectId && ProjectLocation.IsOnThisComputer(p))
            ?? throw new RemoteException(RemoteMethods.NotFound, "Project unavailable.");

    private static ProjectItem? FindSessionItem(Project project, string agentId, string? workspaceId, string sessionId) =>
        project.Items.FirstOrDefault(i => i.Kind == ProjectItemKind.Agent && i.AgentId == agentId
            && i.WorkspaceId == workspaceId && (i.AcpSessionId ?? i.Launch?.SessionId) == sessionId);

    public async Task<ProjectSessionsMessage> ListProjectSessionsAsync(string projectId, CancellationToken cancellationToken)
    {
        var roots = new List<(string? Id, string Path, string? Label)>();
        var rows = new Dictionary<(string Agent, string Session, string? Workspace), ProjectSessionMessage>();
        lock (_projectsGate)
        {
            var project = SessionProjectLocked(projectId);
            roots.Add((null, project.Path, null));
            foreach (var ws in project.Workspaces)
            {
                if (ws.Device is null && !string.IsNullOrWhiteSpace(ws.Path) && !PathsEqual(ws.Path, project.Path))
                {
                    roots.Add((ws.Id, ws.Path, ws.DisplayName));
                }
            }

            // Newly opened ACP conversations may not have flushed a transcript yet.
            foreach (var item in project.Items)
            {
                if (item.Kind != ProjectItemKind.Agent || item.AgentId is not { Length: > 0 } agentId
                    || (item.AcpSessionId ?? item.Launch?.SessionId) is not { Length: > 0 } id)
                {
                    continue;
                }
                rows[(agentId, id, item.WorkspaceId)] = new ProjectSessionMessage
                {
                    AgentId = agentId,
                    SessionId = id,
                    Title = item.DisplayTitle,
                    WorkspaceId = item.WorkspaceId,
                    UpdatedAt = item.CreatedAt,
                    Model = item.Launch?.Model,
                };
            }
        }

        if (_agentSessions is not null)
        {
            foreach (var agent in await ListAgentsAsync(false, cancellationToken).ConfigureAwait(false))
            {
                if (!_agentSessions.CanRead(agent.Id) || _catalog.Find(agent.Id) is not { } definition) continue;
                foreach (var root in roots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var group = await _agentSessions.ListAsync(definition, root.Path, cancellationToken).ConfigureAwait(false);
                    foreach (var info in group.Accounts.SelectMany(a => a.Sessions))
                    {
                        rows[(agent.Id, info.SessionId, root.Id)] = new ProjectSessionMessage
                        {
                            AgentId = agent.Id,
                            SessionId = info.SessionId,
                            Title = info.Title,
                            UpdatedAt = info.UpdatedAt,
                            WorkspaceId = root.Id,
                            WorkspaceLabel = root.Label,
                            Model = info.Model,
                        };
                    }
                }
            }
        }

        return new ProjectSessionsMessage { Sessions = [.. rows.Values.OrderByDescending(s => s.UpdatedAt)] };
    }

    public async Task<ItemMessage> ResumeProjectSessionAsync(ResumeProjectSessionRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId) || string.IsNullOrWhiteSpace(request.AgentId)
            || _catalog.Find(request.AgentId) is not { } agent)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Agent and session required.");
        }

        string path;
        lock (_projectsGate)
        {
            var project = SessionProjectLocked(request.ProjectId);
            if (FindSessionItem(project, request.AgentId, request.WorkspaceId, request.SessionId) is { } existing)
            {
                return ToItemMessage(project, existing);
            }
            path = request.WorkspaceId is null ? project.Path
                : project.Workspaces.FirstOrDefault(w => w.Id == request.WorkspaceId && w.Device is null)?.Path
                    ?? throw new RemoteException(RemoteMethods.NotFound, "Workspace unavailable.");
        }

        // Resolve the account directory on the host. The peer supplies only project-scoped identifiers.
        if (_agentSessions is null || !_agentSessions.CanRead(agent.Id) || string.IsNullOrWhiteSpace(path))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Session history unavailable.");
        }
        var group = await _agentSessions.ListAsync(agent, path, cancellationToken).ConfigureAwait(false);
        var saved = group.Accounts.SelectMany(a => a.Sessions).FirstOrDefault(s => s.SessionId == request.SessionId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "Saved session unavailable.");
        if (!agent.SupportsAcp && agent.Capabilities.Resume?.ById is not { Count: > 0 })
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Agent cannot resume by session ID.");
        }
        return await CreateItemCoreAsync(new CreateItemMessage
        {
            ProjectId = request.ProjectId,
            WorkspaceId = request.WorkspaceId,
            Kind = ItemKinds.Agent,
            AgentId = agent.Id,
            Title = saved.Title,
            BackendRef = request.BackendRef,
            Surface = agent.SupportsAcp ? ItemSurfaces.Gui : ItemSurfaces.Terminal,
        }, null, saved).ConfigureAwait(false);
    }
}
