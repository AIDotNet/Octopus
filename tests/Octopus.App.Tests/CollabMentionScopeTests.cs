using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The <c>@</c> picker searches sessions of every local project, while the collaboration tools stay project/group-scoped
/// until the user mentions one of those sessions. A mention then opens that peer in both directions.
/// </summary>
public sealed class CollabMentionScopeTests
{
    private static (Project Alpha, ProjectItem Caller, ProjectItem Sibling, Project Beta, ProjectItem Distant) SetUp(
        IProjectService projects,
        string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "alpha"));
        Directory.CreateDirectory(Path.Combine(root, "beta"));
        var alpha = projects.AddProject(Path.Combine(root, "alpha"), "Alpha");
        var beta = projects.AddProject(Path.Combine(root, "beta"), "Beta");

        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Alpha Chat", Surface = AgentSurface.Gui };
        projects.AddItem(alpha, caller);
        var sibling = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Alpha Review", Surface = AgentSurface.Gui };
        projects.AddItem(alpha, sibling, activate: false);
        var distant = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Beta Deploy", Surface = AgentSurface.Gui };
        projects.AddItem(beta, distant, activate: false);
        return (alpha, caller, sibling, beta, distant);
    }

    [AvaloniaFact, FreshApp]
    public void Global_scope_lists_sessions_of_every_project_with_their_project_name()
    {
        var root = Directory.CreateTempSubdirectory("octopus-mention-peers-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var setup = SetUp(projects, root);
            var coordinator = AppHost.Get<ICollabCoordinator>();

            var all = coordinator.ListPeers(setup.Caller.Id, "global");
            Assert.Equal(setup.Alpha.Id, all.First().ProjectId);
            var distant = Assert.Single(all, p => p.ItemId == setup.Distant.Id);
            Assert.Equal("Beta", distant.ProjectName);
            Assert.Equal(setup.Beta.Id, distant.ProjectId);

            // When the caller belongs to Beta (added second), Beta sessions still come before Alpha sessions.
            var fromSecond = coordinator.ListPeers(setup.Distant.Id, "global");
            Assert.Equal(setup.Beta.Id, fromSecond.First().ProjectId);
            Assert.Contains(fromSecond, p => p.ItemId == setup.Caller.Id);

            // Synthetic Bot backing projects stay excluded from cross-project global mention search.
            var bot = AppHost.Get<IBotService>().CreateBot(new NewBotRequest("SecretBot", "claude", "#6366f1", "blank", null));
            Assert.NotNull(bot.HomeChatId);
            Assert.DoesNotContain(coordinator.ListPeers(setup.Caller.Id, "global"), p => p.ItemId == bot.HomeChatId);

            // Ordinary discovery still stays inside the caller's project/group.
            var group = coordinator.ListPeers(setup.Caller.Id, "group");
            Assert.Contains(group, p => p.ItemId == setup.Sibling.Id);
            Assert.DoesNotContain(group, p => p.ItemId == setup.Distant.Id);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task A_mention_opens_the_cross_project_peer_in_both_directions_only_after_the_user_mentions_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("octopus-mention-link-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var setup = SetUp(projects, root);
            var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();

            async Task<JsonObject> ReadSessionAsync(string callerId, string targetId) =>
                await coordinator.CallToolAsync(
                    callerId,
                    "read_session",
                    new JsonObject { ["target_session_id"] = targetId },
                    ct);

            // Without a mention the other project's session is invisible to the collaboration tools.
            var blocked = await ReadSessionAsync(setup.Caller.Id, setup.Distant.Id);
            Assert.True(blocked["isError"]?.GetValue<bool>());

            coordinator.LinkMentionedSessions(
                setup.Caller.Id,
                [new CollabMentionReference(CollabMentionKinds.Session, setup.Distant.Id, "@Beta Deploy")]);

            var reached = await ReadSessionAsync(setup.Caller.Id, setup.Distant.Id);
            Assert.NotEqual(true, reached["isError"]?.GetValue<bool>());

            // The mentioned session can answer with its own collaboration tools.
            var reciprocal = await ReadSessionAsync(setup.Distant.Id, setup.Caller.Id);
            Assert.NotEqual(true, reciprocal["isError"]?.GetValue<bool>());

            // A stale mention never widens visibility to an unknown id.
            coordinator.LinkMentionedSessions(
                setup.Caller.Id,
                [new CollabMentionReference(CollabMentionKinds.Session, "item_gone", "@Gone")]);
            var unknown = await ReadSessionAsync(setup.Caller.Id, "item_gone");
            Assert.True(unknown["isError"]?.GetValue<bool>());

            // Closing/unregistering a session clears its bidirectional mention link.
            coordinator.UnregisterGuiSession(setup.Distant.Id);
            var afterClose = await ReadSessionAsync(setup.Caller.Id, setup.Distant.Id);
            Assert.True(afterClose["isError"]?.GetValue<bool>());
            var reverseAfterClose = await ReadSessionAsync(setup.Distant.Id, setup.Caller.Id);
            Assert.True(reverseAfterClose["isError"]?.GetValue<bool>());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Mention_picker_searches_sessions_of_every_project_and_labels_cross_project_peers()
    {
        var root = Directory.CreateTempSubdirectory("octopus-mention-picker-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var setup = SetUp(projects, root);
            var coordinator = AppHost.Get<ICollabCoordinator>();
            coordinator.Server.Start();

            var view = AppHost.Get<ITabContentRegistry>().GetOrCreate(setup.Alpha, setup.Caller);
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            Frames.Pump();

            var browse = vm.ListCollabMentionSuggestions("");
            Assert.Contains(browse, s => s.Kind == "session" && s.TargetId == setup.Sibling.Id);
            Assert.Contains(browse, s => s.Kind == "session" && s.TargetId == setup.Distant.Id);
            Assert.DoesNotContain(browse, s => s.Kind == "session" && s.TargetId == setup.Caller.Id);

            var byTitle = vm.ListCollabMentionSuggestions("Deploy");
            var distant = Assert.Single(byTitle, s => s.Kind == "session" && s.TargetId == setup.Distant.Id);
            Assert.Contains("Beta", distant.Subtitle, StringComparison.Ordinal);

            // The project name is searchable too, so a session of a project the user cannot see is still reachable.
            var byProject = vm.ListCollabMentionSuggestions("Beta");
            Assert.Contains(byProject, s => s.Kind == "session" && s.TargetId == setup.Distant.Id);

            var sameProject = vm.ListCollabMentionSuggestions("Review");
            var sibling = Assert.Single(sameProject, s => s.Kind == "session" && s.TargetId == setup.Sibling.Id);
            Assert.DoesNotContain("Alpha", sibling.Subtitle, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
