using AwAUI;
using AwAUI.UI;
using Octopus.Acp.Protocol;
using Octopus.App.AwAUI.AgentGui;
using Octopus.App.AwAUI.Explorer;
using Octopus.App.AwAUI.Settings;
using Octopus.App.AwAUI.Sidebar;
using Octopus.Core.Projects;
using Octopus.Git;
using Xunit;

namespace Octopus.App.AwAUI.Tests;

public sealed class AgentGuiParityTests
{
    [Fact]
    public void Sidebar_defaults_to_project_mode_and_renders_polished_rail_and_panel()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwSidebarState();
        Assert.False(state.IsBotMode);

        state.SetDevices(
        [
            new AwDeviceEntry("local", "MacBook Pro", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, "#3B82F6", ProjectCount: 1),
            new AwDeviceEntry("cloud-1", "HK Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, "#0284C7", ProjectCount: 1, WaitingCount: 2),
        ], activeDeviceId: "local");

        state.SetProjects(
        [
            new AwProjectChipItem("proj-1", "Octopus", "/code/Octopus", "local", "#4F46E5", Activity: AwSessionActivity.Working, UnreadCount: 3),
        ]);

        state.SetProjectWorkspaces("proj-1",
        [
            new AwWorkspaceGroupItem("ws-main", "main", IsDefault: true, DirtyCount: 4),
            new AwWorkspaceGroupItem("ws-feat", "collab/agy-dded", IsDefault: false, TaskKey: "#3367", DirtyCount: 2),
        ]);

        state.SetProjectSessions("proj-1",
        [
            new AwSessionRowItem("s-1", "proj-1", "Claude Architect", ProjectItemKind.Agent, AgentId: "claude", WorkspaceId: "ws-feat", Activity: AwSessionActivity.Working),
        ]);

        var host = new Div
        {
            Style = "display:flex;flex-direction:row;width:300px;height:720px;",
            Children =
            [
                new AwProjectRailView { State = state },
                new AwProjectPanelView { State = state },
            ],
        };

        using var mounted = session.MountNode(host, new Size(340, 720));
        var root = mounted.Root.RootElement;

        // Rail parity slots
        Assert.NotNull(FindByAttr(root, "data-slot", "octopus-rail"));
        Assert.NotNull(FindByAttr(root, "data-project-chip", "proj-1"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-active-pill"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-new-project-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-bot-chip"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-marketplace-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-settings-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-device-badge"));

        // Panel parity slots: remote device selector, dirty pill, compact session row with hover close/popout
        Assert.NotNull(FindByAttr(root, "data-slot", "panel-device-echo"));
        Assert.NotNull(FindByAttr(root, "data-slot", "panel-new-session-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "workspace-dirty-pill"));
        Assert.NotNull(FindByAttr(root, "data-session-row", "s-1"));
        Assert.NotNull(FindByAttr(root, "data-slot", "session-row-close"));
        Assert.NotNull(FindByAttr(root, "data-slot", "session-row-popout"));

        // Switching to Bot mode highlights Bot chip; selecting project exits Bot mode
        state.EnterBotMode();
        session.PumpFrames(2);
        Assert.True(state.IsBotMode);
        Assert.Equal("true", FindByAttr(root, "data-slot", "rail-bot-chip")?.GetAttribute("data-active"));

        state.SelectProject("proj-1");
        session.PumpFrames(2);
        Assert.False(state.IsBotMode);

        // Clearing workspaces & sessions displays localized empty sessions state
        state.SetProjectWorkspaces("proj-1", []);
        state.SetProjectSessions("proj-1", []);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "panel-empty-sessions"));
    }

    [Fact]
    public void AgentGui_renders_header_empty_state_timeline_approval_docked_tray_and_composer()
    {
        using var session = AwTestApp.Fresh();

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = "/workspace/Octopus",
            StatusText = "Ready",
        };
        tabState.Composer.ContextUsageText = "24k / 200k";
        tabState.QuickPrompts.Add("Summarize current diff");
        tabState.ActivityTray.ApplyAsyncTask(new AcpAsyncTaskEvent("task-1", "Build", "dotnet build", "running", null));

        var view = new AwAgentGuiTabView
        {
            State = tabState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnNewSession = static () => { },
            OnContinueInTerminal = static () => { },
        };

        using var mounted = session.MountNode(view, new Size(1024, 760));
        var root = mounted.Root.RootElement;

        // Header + empty state + docked collapsed 1-line ActivityTray + Composer context ring
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-conversation-header"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-workdir"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-context-meter"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-capsule"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-conversation-empty"));
        Assert.NotNull(FindByAttr(root, "data-slot", "activity-tray"));
        Assert.Equal("false", FindByAttr(root, "data-slot", "activity-tray")?.GetAttribute("data-expanded"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-card"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-context-ring"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-send-btn"));

        // Add user message, assistant message with tool call, and ToolPermission approval banner
        tabState.Messages.Add(new AwTimelineMessageItem
        {
            Id = "u1",
            Kind = AwTimelineItemKind.User,
            AuthorName = "User",
            Text = "Check @src/Program.cs",
        });

        var assistant = new AwTimelineMessageItem
        {
            Id = "a1",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "claude",
            AuthorName = "Claude Code",
            ThinkingText = "Inspecting files",
            MarkdownText = "All checks look healthy.",
        };
        assistant.ToolCalls.Add(new AwToolCallStep
        {
            Id = "tc-1",
            Title = "Read",
            Target = "src/Program.cs",
            Status = "done",
        });
        tabState.Messages.Add(assistant);

        tabState.Messages.Add(new AwTimelineMessageItem
        {
            Id = "ap-1",
            Kind = AwTimelineItemKind.Approval,
            Approval = new AwApprovalCardState
            {
                Id = "perm-1",
                Kind = AwApprovalKind.ToolPermission,
                Title = "Run shell command",
                ToolName = "bash",
                ToolArguments = "dotnet test",
            },
        });

        session.PumpFrames(3);

        Assert.Null(FindByAttr(root, "data-slot", "agent-conversation-empty"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-timeline-view"));
        Assert.NotNull(FindByAttr(root, "data-slot", "timeline-approval-card"));
        Assert.NotNull(FindByAttr(root, "data-slot", "approval-allow-always"));
    }

    [Fact]
    public void Explorer_renders_localized_tabs_file_tree_collapse_git_sections_and_search_highlights()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwExplorerPanelState("/workspace/Octopus");
        var src = new AwFileTreeNode("/workspace/Octopus/src", "src", "src", isDirectory: true, depth: 0) { IsExpanded = true };
        src.Children.Add(new AwFileTreeNode("/workspace/Octopus/src/App.cs", "App.cs", "src/App.cs", isDirectory: false, depth: 1, gitStatusLetter: "M"));
        state.RootFiles.Add(src);

        var repo = new AwGitRepositoryGroup("r1", "Octopus", "/workspace/Octopus", "collab/agy-dded") { Ahead = 1, Behind = 0 };
        repo.StagedChanges.Add(new GitChange("README.md", "/workspace/Octopus/README.md", GitChangeKind.Modified, IsStaged: true));
        repo.UnstagedChanges.Add(new GitChange("src/App.cs", "/workspace/Octopus/src/App.cs", GitChangeKind.Modified, IsStaged: false));
        repo.UnstagedChanges.Add(new GitChange("notes.txt", "/workspace/Octopus/notes.txt", GitChangeKind.Untracked, IsStaged: false));
        state.GitRepositories.Add(repo);

        state.SearchQuery = "Explorer";
        state.SearchResults.Add(new AwSearchResultGroup(
            "/workspace/Octopus/src/App.cs",
            "src/App.cs",
            [new AwSearchResultMatch("/workspace/Octopus/src/App.cs", "src/App.cs", 42, 12, "    var panel = new AwExplorerPanelView();", 22, 8)]));

        var view = new AwExplorerPanelView { State = state };
        using var mounted = session.MountNode(view, new Size(300, 720));
        var root = mounted.Root.RootElement;

        // Files tab: filter, collapse-all, refresh, 24px rows
        Assert.NotNull(FindByAttr(root, "data-slot", "explorer-tab-bar"));
        Assert.NotNull(FindByAttr(root, "data-slot", "file-tree-collapse-all"));
        Assert.NotNull(FindByAttr(root, "data-slot", "file-tree-refresh"));
        Assert.Equal(2, FindAllByAttr(root, "data-slot", "file-tree-row").Count);

        state.CollapseAllFolders();
        session.PumpFrames(2);
        Assert.Single(FindAllByAttr(root, "data-slot", "file-tree-row"));

        // Git tab: Staged, Unstaged, Untracked sections + inline actions + discard
        state.SelectBuiltInTab(AwExplorerTabKind.Git);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "git-staged-section"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-unstaged-section"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-untracked-section"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-row-stage"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-row-discard"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-row-diff"));
        Assert.True(repo.DiscardChange("notes.txt"));

        // Search tab: toggles, line badge, match highlight
        state.SelectBuiltInTab(AwExplorerTabKind.Search);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "search-case-toggle"));
        Assert.NotNull(FindByAttr(root, "data-slot", "search-word-toggle"));
        Assert.NotNull(FindByAttr(root, "data-slot", "search-regex-toggle"));
        Assert.NotNull(FindByAttr(root, "data-slot", "search-line-badge"));
        Assert.NotNull(FindByAttr(root, "data-slot", "search-match-highlight"));
    }

    [Fact]
    public void Settings_renders_left_nav_rail_and_centered_content_cards_without_clipping()
    {
        using var session = AwTestApp.Fresh();

        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
        };

        using var mounted = session.MountNode(settingsView, new Size(1160, 760));
        var root = mounted.Root.RootElement;

        Assert.NotNull(FindByAttr(root, "data-slot", "settings-sidebar"));
        Assert.NotNull(FindByAttr(root, "data-slot", "settings-content"));
        Assert.NotNull(FindByAttr(root, "data-action", "settings-back"));
        Assert.NotNull(FindByAttr(root, "data-slot", "settings-group"));
        Assert.NotNull(FindByAttr(root, "data-slot", "settings-row"));

        foreach (var section in new[] { "appearance", "sandboxes", "plugins", "about" })
        {
            settingsView.SelectSection(section);
            session.PumpFrames(2);
            Assert.Equal(section, settingsView.ActiveSectionKey);
        }
    }

    private static Element? FindByAttr(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByAttr(Element root, string name, string value)
    {
        var results = new List<Element>();
        Collect(root, name, value, results);
        return results;

        static void Collect(Element node, string attrName, string attrVal, List<Element> list)
        {
            if (string.Equals(node.GetAttribute(attrName), attrVal, StringComparison.Ordinal))
            {
                list.Add(node);
            }

            foreach (var child in node.Children)
            {
                Collect(child, attrName, attrVal, list);
            }
        }
    }
}
