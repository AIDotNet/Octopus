using AwAUI;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Explorer;
using Octopus.App.Sidebar;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Entry points that were drawn but did nothing: each test drives one from the click or runtime call to its effect.</summary>
public sealed class RestoredEntryPointsTests
{
    [Fact]
    public async Task Quota_warning_stops_the_open_subagent_inspector_and_sidebar()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await StartAsync(factory, ct);
        var project = await host.AddGitProjectAsync("quota", ct);
        var pane = host.Runtime.OpenAgentTab("agy", project);
        Assert.NotNull(pane);
        var controller = await ConnectAsync(host, pane.Id, ct);
        var epoch = controller.Bridge.BeginUserTurn("Review");
        factory.Last.Emit(new AcpSubagentUpdatedEvent(new AcpSubagentUpdate { ChildSessionId = "audit", Title = "Auditor", State = "running" }));
        _ = WaitForRow(host, pane.Id, static r => r.Subagents is [{ Status: AwSubagentStatus.Running }]);
        Assert.True(host.Runtime.OpenSubagentInspector(pane.Id, "audit"));
        var inspector = host.Runtime.ExplorerState.Subagent;
        using var session = AwTestApp.Fresh();
        using var panel = session.MountNode(new AwSubagentPanelView { State = inspector }, new Size(340, 520));
        session.PumpFrames(2);
        Assert.Equal("running", panel.FindByAttribute("data-slot", "subagent-panel-view")?.GetAttribute("data-state"));
        Assert.NotNull(panel.FindByAttribute("data-action", "subagent-stop"));

        factory.Last.Emit(new AcpTextDeltaEvent("message", "Individual quota reached. Resets in 4h5m24s.", "warning"));
        controller.Bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });
        _ = WaitForRow(host, pane.Id, static r => r.Subagents is [{ Status: AwSubagentStatus.Interrupted }]);
        session.PumpFrames(3);
        Assert.Equal("interrupted", panel.FindByAttribute("data-slot", "subagent-panel-view")?.GetAttribute("data-state"));
        Assert.Null(panel.FindByAttribute("data-action", "subagent-stop"));
        Assert.DoesNotContain(inspector.Messages, static m => m.IsStreaming);
    }

    [Fact]
    public async Task Sidebar_lists_live_subagents_and_a_click_selects_the_subagent_in_its_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await StartAsync(factory, ct);
        var project = await host.AddGitProjectAsync("subagents", ct);
        var pane = host.Runtime.OpenAgentTab("claude", project);
        Assert.NotNull(pane);
        var controller = await ConnectAsync(host, pane.Id, ct);

        factory.Last.Emit(new AcpSubagentUpdatedEvent(new AcpSubagentUpdate { ChildSessionId = "child-1", Title = "Explore", State = "running" }));
        var row = WaitForRow(host, pane.Id, static r => r.Subagents is [{ Status: AwSubagentStatus.Running }]);
        Assert.Equal("Explore", row.Subagents?[0].Title);

        host.Runtime.SidebarState.ToggleSubagentsExpanded(pane.Id);
        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(new AwItemRowView { Item = row, State = host.Runtime.SidebarState }, new Size(260, 160));
        mounted.ClickAttribute("data-subagent", "child-1");
        Assert.Equal("child-1", controller.State.SelectedSubagentId);

        // A cancelled turn reports no end for its subagents; the row must not keep claiming they run.
        controller.Bridge.CancelUserTurn(0);
        _ = WaitForRow(host, pane.Id, static r => r.Subagents is [{ Status: AwSubagentStatus.Interrupted }]);
    }

    [Fact]
    public async Task History_scope_and_load_more_fetch_from_the_agent()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await StartAsync(factory, ct);
        var project = await host.AddGitProjectAsync("history", ct);
        var other = Path.Combine(host.Root, "elsewhere");
        var pane = host.Runtime.OpenAgentTab("claude", project);
        Assert.NotNull(pane);
        var state = (await ConnectAsync(host, pane.Id, ct)).State;
        var requests = new List<(string? Folder, string? Cursor)>();
        factory.Last.OnListSessions = (folder, cursor) =>
        {
            requests.Add((folder, cursor));
            return (folder, cursor) switch
            {
                (null, null) => Page("p2", ("here", project), ("there", other)),
                (null, "p2") => Page(null, ("older", other), ("here", project)),
                _ => Page(null, ("here", project)),
            };
        };

        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["here"], Ids());
        Assert.False(state.HasMoreHistory);
        Assert.Equal((project, null), requests[^1]);

        state.HistoryScope = "all";
        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["here", "there"], Ids().Order());
        Assert.True(state.HasMoreHistory);

        await host.Runtime.LoadMoreAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["here", "older", "there"], Ids().Order());
        Assert.False(state.HasMoreHistory);
        Assert.False(state.IsLoadingMoreHistory);

        state.HistoryScope = "project";
        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["here"], Ids());

        IEnumerable<string> Ids() => state.SessionHistoryEntries.Select(static e => e.SessionId);
    }

    [Fact]
    public async Task History_scope_workspace_includes_sessions_from_previous_project_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await StartAsync(factory, ct);
        var projectPath = await host.AddGitProjectAsync("moved-project", ct);
        var previousPath = Path.Combine(host.Root, "old-moved-project");
        var worktreePath = Path.Combine(host.Root, "wt-moved-project");
        var otherPath = Path.Combine(host.Root, "unrelated");
        var project = Assert.Single(host.Runtime.ProjectService.Projects, p => string.Equals(p.Path, projectPath, StringComparison.Ordinal));
        project.PreviousPaths.Add(previousPath);

        var pane = host.Runtime.OpenAgentTab("claude", projectPath);
        Assert.NotNull(pane);
        var controller = await ConnectAsync(host, pane.Id, ct);
        var state = controller.State;
        factory.Last.OnListSessions = (folder, _) => folder switch
        {
            null => Page(null, ("curr", projectPath), ("prev", previousPath), ("wt", worktreePath), ("other", otherPath)),
            _ when string.Equals(folder, projectPath, StringComparison.Ordinal) => Page(null, ("curr", projectPath)),
            _ when string.Equals(folder, previousPath, StringComparison.Ordinal) => Page(null, ("prev", previousPath)),
            _ when string.Equals(folder, worktreePath, StringComparison.Ordinal) => Page(null, ("wt", worktreePath)),
            _ => Page(null),
        };

        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["curr", "prev"], state.SessionHistoryEntries.Select(static e => e.SessionId).Order());
        Assert.All(state.SessionHistoryEntries, static e => Assert.True(e.InCurrentWorkspace));

        var quickJump = await host.Runtime.ListAgentHistorySessionsAsync(pane.Id, ct);
        Assert.Equal(["curr", "prev"], quickJump.Select(static e => e.SessionId).Order());

        // A worktree tab is not the main project path, so it must stay scoped to its own directory.
        state.WorkingDirectory = worktreePath;
        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["wt"], state.SessionHistoryEntries.Select(static e => e.SessionId));

        var worktreeQuickJump = await host.Runtime.ListAgentHistorySessionsAsync(pane.Id, ct);
        Assert.Equal(["wt"], worktreeQuickJump.Select(static e => e.SessionId));
    }

    [Fact]
    public async Task Real_agy_sqlite_index_shows_percent_encoded_previous_project_path_in_header_workspace_popover()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await LiveRuntimeTestHost.StartAsync(
            ct,
            services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(factory));
                services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(static sp =>
                    new AgentSessionService(
                        sp.GetRequiredService<IAgentAccountDiscovery>(),
                        [new AgySessionSource()],
                        [],
                        sp.GetRequiredService<UserHome>().Path)));
            });

        var projectPath = await host.AddGitProjectAsync("moved-agy", ct);
        var previousPath = Path.Combine(host.Root, "项目", "my", "Octopus");
        var nestedWorktreePath = Path.Combine(projectPath, ".worktrees", "nested-wt");
        var otherPath = Path.Combine(host.Root, "other-repo");
        var project = Assert.Single(host.Runtime.ProjectService.Projects, p => string.Equals(p.Path, projectPath, StringComparison.Ordinal));
        project.PreviousPaths.Add(previousPath);

        var agyHome = Path.Combine(Octopus.App.Composition.AwAppHost.Get<UserHome>().Path, ".gemini", "antigravity-cli");
        Directory.CreateDirectory(agyHome);
        var dbPath = Path.Combine(agyHome, "conversation_summaries.db");
        using (var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE conversation_summaries (
                    conversation_id TEXT PRIMARY KEY,
                    title TEXT,
                    preview TEXT,
                    step_count INTEGER,
                    last_modified_time TEXT,
                    workspace_uris TEXT,
                    last_user_input_time TEXT,
                    parent_conversation_id TEXT,
                    nesting_depth INTEGER,
                    killed INTEGER
                );
                """;
            cmd.ExecuteNonQuery();

            void Insert(string id, string title, string folder, string updatedAt)
            {
                using var ins = con.CreateCommand();
                ins.CommandText = """
                    INSERT INTO conversation_summaries
                    (conversation_id, title, preview, step_count, last_modified_time, workspace_uris, last_user_input_time, parent_conversation_id, nesting_depth, killed)
                    VALUES ($id, $title, '', 10, $updated, $uris, $updated, '', 0, 0);
                    """;
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$title", title);
                ins.Parameters.AddWithValue("$updated", updatedAt);
                ins.Parameters.AddWithValue("$uris", $"[\"{new Uri(folder).AbsoluteUri}\"]");
                ins.ExecuteNonQuery();
            }

            Insert("curr-id", "Current path session", projectPath, "2026-12-31 01:00:00+00:00");
            Insert("prev-id", "PR 601 previous path session", previousPath, "2026-12-30 08:32:34+00:00");
            Insert("nested-wt-id", "Nested worktree session", nestedWorktreePath, "2026-12-30 09:00:00+00:00");
            Insert("other-id", "Unrelated repo session", otherPath, "2026-12-30 10:00:00+00:00");
        }

        var pane = host.Runtime.OpenAgentTab("agy", projectPath);
        Assert.NotNull(pane);
        var controller = host.Runtime.FindAgentSession(pane.Id);
        Assert.NotNull(controller);

        // Refresh while disconnected so ListHistoryPageAsync reads directly from AgySessionSource + SQLite.
        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["curr-id", "prev-id"], controller.State.SessionHistoryEntries
            .Where(static e => e.InCurrentWorkspace)
            .Select(static e => e.SessionId)
            .Order());
        Assert.DoesNotContain(controller.State.SessionHistoryEntries, static e => e.SessionId == "other-id");
        Assert.DoesNotContain(controller.State.SessionHistoryEntries, static e => e.SessionId == "nested-wt-id");

        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(
            new AwAgentConversationHeaderView
            {
                State = controller.State,
                OnSelectHistorySession = _ => { },
                OnRefreshHistorySessions = () => { },
            },
            new Size(960, 720));
        session.PumpFrames(2);
        mounted.ClickAttribute("data-slot", "agent-header-history");
        session.PumpFrames(2);

        var renderedIds = new List<string>();
        CollectSessionIds(mounted.Root.RootElement, renderedIds);
        Assert.Equal(["curr-id", "prev-id"], renderedIds.Order());

        static void CollectSessionIds(AwAUI.UI.Element el, List<string> ids)
        {
            if (string.Equals(el.GetAttribute("data-slot"), "agent-session-history-row", StringComparison.Ordinal)
                && el.GetAttribute("data-session-id") is { Length: > 0 } id)
            {
                ids.Add(id);
            }

            foreach (var child in el.Children)
            {
                if (child is AwAUI.UI.Element childEl)
                {
                    CollectSessionIds(childEl, ids);
                }
            }
        }
    }

    [Fact]
    public async Task Logout_is_offered_only_when_supported_and_leaves_the_tab_signed_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await StartAsync(factory, ct);
        var project = await host.AddGitProjectAsync("logout", ct);
        var plain = host.Runtime.OpenAgentTab("claude", project);
        Assert.NotNull(plain);
        Assert.False((await ConnectAsync(host, plain.Id, ct)).State.CanLogout);

        factory.Initialized = new AcpInitializeResult
        {
            AgentCapabilities = new AcpAgentCapabilities { AuthCapabilities = new AcpAuthCapabilities { Logout = true } },
        };
        var pane = host.Runtime.OpenAgentTab("claude", project);
        Assert.NotNull(pane);
        var controller = await ConnectAsync(host, pane.Id, ct);
        Assert.True(controller.State.CanLogout);
        var transport = factory.Last;

        await controller.LogoutAsync(ct);

        Assert.Equal(1, transport.LogoutCalledCount);
        Assert.False(controller.IsConnected);
        Assert.True(controller.State.IsAuthRequired);
        Assert.False(controller.State.CanLogout);
    }

    [Fact]
    public async Task File_tree_diff_opens_the_working_tree_change()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(new FakeTransportFactory(), ct);
        _ = await host.AddGitProjectAsync("diff", ct);
        // Git reports the resolved folder, which differs from the opened one when the temp folder is a link.
        var file = Path.Combine(Assert.Single(host.Runtime.ExplorerState.GitRepositories).RootPath, "README.md");
        var node = new AwFileTreeNode(file, "README.md", "README.md", isDirectory: false);
        Assert.Null(await host.Runtime.OpenFileNodeDiffAsync(node, ct));

        await File.WriteAllTextAsync(file, "# Changed\n", ct);

        Assert.NotNull(await host.Runtime.OpenFileNodeDiffAsync(node, ct));
    }

    [Fact]
    public async Task Git_branch_graph_and_amend_prefill_load_from_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(new FakeTransportFactory(), ct);
        _ = await host.AddGitProjectAsync("git-graph", ct);
        var repo = Assert.Single(host.Runtime.ExplorerState.GitRepositories);

        repo.IsBranchGraphVisible = true;
        await host.Runtime.ToggleGitBranchGraphAsync(repo, ct);
        Assert.NotEmpty(repo.BranchGraphCommits);
        Assert.Contains(repo.BranchGraphCommits, static c => c.Subject == "Initial commit");
        Assert.False(string.IsNullOrWhiteSpace(repo.BranchGraphSummary));
        Assert.DoesNotContain("{0}", repo.BranchGraphSummary!, StringComparison.Ordinal);

        repo.CommitMessage = string.Empty;
        repo.IsAmendCommit = true;
        await host.Runtime.ToggleGitAmendAsync(repo, isAmend: true, ct);
        Assert.Equal("Initial commit", repo.CommitMessage.Trim());
    }

    [Fact]
    public void Fetch_back_button_is_shown_only_when_something_handles_it()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwExplorerPanelState { IsWorktreeWorkspace = true, WorkspaceBranchBanner = "feature/x" };
        using (var mounted = session.MountNode(new AwExplorerPanelView { State = state }, new Size(340, 600)))
        {
            Assert.Null(mounted.FindByAttribute("data-action", "explorer-fetch-back"));
        }

        var clicks = 0;
        using var handled = session.MountNode(new AwExplorerPanelView { State = state, OnFetchBackWorkspace = () => clicks++ }, new Size(340, 600));
        handled.ClickAttribute("data-action", "explorer-fetch-back");
        Assert.Equal(1, clicks);
    }

    private static Task<LiveRuntimeTestHost> StartAsync(FakeTransportFactory factory, CancellationToken cancellationToken) =>
        LiveRuntimeTestHost.StartAsync(
            cancellationToken,
            services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(factory));
                // CLAUDE_CONFIG_DIR and friends would point the real reader at the transcripts of whoever runs the tests.
                services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(static sp =>
                    new AgentSessionService(sp.GetRequiredService<IAgentAccountDiscovery>(), [], [], sp.GetRequiredService<UserHome>().Path)));
            });

    private static async Task<AwAcpSessionController> ConnectAsync(LiveRuntimeTestHost host, string itemId, CancellationToken cancellationToken)
    {
        var controller = host.Runtime.FindAgentSession(itemId);
        Assert.NotNull(controller);
        await controller.EnsureStartedAsync(cancellationToken: cancellationToken);
        Assert.True(controller.IsConnected);
        return controller;
    }

    private static AwSessionRowItem WaitForRow(LiveRuntimeTestHost host, string itemId, Predicate<AwSessionRowItem> ready)
    {
        AwSessionRowItem? row = null;
        Assert.True(SpinWait.SpinUntil(
            () =>
            {
                row = host.Runtime.ProjectService.Projects
                    .SelectMany(p => host.Runtime.SidebarState.GetFilteredSessions(p.Id))
                    .FirstOrDefault(s => s.Id == itemId);
                return row is not null && ready(row);
            },
            TimeSpan.FromSeconds(5)));
        return row ?? throw new InvalidOperationException("The session row is gone.");
    }

    private static AcpSessionListResult Page(string? nextCursor, params (string Id, string Folder)[] sessions) => new()
    {
        Sessions = [.. sessions.Select(static s => new AcpSessionInfo { SessionId = s.Id, Cwd = s.Folder, Title = s.Id })],
        NextCursor = nextCursor,
    };

    private sealed class FakeTransportFactory : IAwAgentTransportFactory
    {
        private LiveAcpSessionTests.InMemoryFakeAgentTransport? _last;

        public AcpInitializeResult? Initialized { get; set; }

        public LiveAcpSessionTests.InMemoryFakeAgentTransport Last => _last ?? throw new InvalidOperationException("No agent was started.");

        public IAwAgentTransport Create(string agentId) =>
            _last = new LiveAcpSessionTests.InMemoryFakeAgentTransport { Initialized = Initialized };
    }
}
