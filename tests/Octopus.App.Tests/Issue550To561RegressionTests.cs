using AwAUI;
using AwAUI.Desktop;
using AwAUI.UI;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.App.Updates;
using Octopus.App.Windows;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Issue550To561RegressionTests
{
    [Fact]
    public async Task Local_acp_controller_forwards_custom_config_option_changes_to_transport_551()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new CustomOptionRecordingTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            itemId: "item-551",
            state: state,
            transportFactory: new SingleTransportFactory(transport),
            dispatcher: null);

        await controller.StartAsync(cancellationToken: ct);

        var modeOption = Assert.Single(state.Composer.CustomConfigOptions, static o => o.Id == "collaboration_mode");
        Assert.Equal("default", modeOption.SelectedChoiceId);

        // Selecting Plan in the Options picker updates SelectedChoiceId and must forward session/set_config_option.
        modeOption.SelectedChoiceId = "plan";
        await WaitUntilAsync(
            () => transport.ConfigCalls.Any(static c => c.ConfigId == "collaboration_mode" && c.Value == "plan"),
            ct);

        var toggleOption = Assert.Single(state.Composer.CustomConfigOptions, static o => o.Id == "strict_plan");
        toggleOption.BoolValue = true;
        await WaitUntilAsync(
            () => transport.BooleanCalls.Any(static c => c.ConfigId == "strict_plan" && c.Value),
            ct);
    }

    [Fact]
    public async Task Detached_window_host_close_reattaches_and_reopens_closed_placeholder_tab_559()
    {
        using var session = AwTestApp.Fresh();

        var registry = new AwTabContentRegistry((_, item) =>
            new AwTabContentHandle(item.Id, item.Kind, new Div { Attributes = { ["data-item"] = item.Id } }));
        var project = new Project { Id = "proj-559", Name = "Octopus", Path = session.Paths.Root };
        using var dock = new AwProjectDockController(project, registry);
        var itemA = new ProjectItem { Id = "item-a", Kind = ProjectItemKind.Agent, Title = "Session A", AgentId = "codex" };
        var itemB = new ProjectItem { Id = "item-b", Kind = ProjectItemKind.Agent, Title = "Session B", AgentId = "claude" };
        dock.OpenItem(itemA, activate: true);
        dock.OpenItem(itemB, activate: true);

        // 1. Reattach when placeholder tab exists makes it the active tab again.
        var placeholder = new DetachedSessionPlaceholderView { SessionTitle = "Session A" };
        var live = dock.DetachToWindow(itemA.Id, placeholder);
        Assert.NotNull(live);
        Assert.Equal(itemB.Id, project.ActiveItemId);

        dock.ReattachFromWindow(itemA.Id, live);
        Assert.Equal(itemA.Id, project.ActiveItemId);
        Assert.DoesNotContain("detached-placeholder", dock.Workspace.FindPane(itemA.Id)?.Content?.ToString() ?? string.Empty, StringComparison.Ordinal);

        // 2. Reattach when the placeholder tab was closed (hidden while the session still exists) reopens the tab.
        var live2 = dock.DetachToWindow(itemA.Id, placeholder);
        Assert.NotNull(live2);
        var closed = await dock.CloseTabAsync(itemA.Id, force: false);
        Assert.True(closed);
        Assert.Null(dock.Workspace.FindPane(itemA.Id));

        dock.ReattachFromWindow(itemA.Id, live2);
        Assert.NotNull(dock.Workspace.FindPane(itemA.Id));
        Assert.Equal(itemA.Id, project.ActiveItemId);
    }

    [Fact]
    public void Detached_session_window_manager_os_close_does_not_throw_and_reattaches_559()
    {
        using var session = AwTestApp.Fresh();

        var registry = new AwTabContentRegistry((_, item) =>
            new AwTabContentHandle(item.Id, item.Kind, new Div { Attributes = { ["data-item"] = item.Id } }));
        var project = new Project { Id = "proj-559-win", Name = "Octopus", Path = session.Paths.Root };
        using var dock = new AwProjectDockController(project, registry);
        var item = new ProjectItem { Id = "item-close-559", Kind = ProjectItemKind.Agent, Title = "Session", AgentId = "codex" };
        dock.OpenItem(item, activate: true);

        var application = new OctopusAwApplication(
            settings: session.Settings,
            platform: session.Platform,
            shellFactory: _ => new AwWorkspaceView
            {
                ProjectDock = dock,
                HasProject = true,
            },
            shutdownMode: ShutdownMode.OnExplicitShutdown);

        var reattached = false;
        var started = false;
        Exception? captured = null;
        var model = new DetachedSessionWindowModel(item.Id, DetachedSessionKind.ProjectAgent, item.Title, "Octopus", item.AgentId);

        using var builder = AwAppBuilder.Create()
            .UsePlatform(session.Platform)
            .UseRenderer(session.Renderer)
            .UseTextEngine(session.TextEngine)
            .UseShutdownMode(ShutdownMode.OnExplicitShutdown)
            .ConfigureHost(_ =>
            {
                if (started)
                {
                    return;
                }

                started = true;
                session.Platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        var manager = application.DetachedWindows!;
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var detached = manager.Detach(
                            model,
                            placeholder => dock.DetachToWindow(item.Id, placeholder),
                            content =>
                            {
                                dock.ReattachFromWindow(item.Id, content);
                                reattached = true;
                            },
                            owner: desktop.MainWindow);
                        Assert.True(detached);

                        var detachedWindow = manager.FindWindow(item.Id);
                        Assert.NotNull(detachedWindow);
                        // Trigger OS-host window close path (Window.OnHostClosed -> Closed with IsClosed == true, IsShown == false).
                        detachedWindow!.Close();
                        Assert.True(detachedWindow.IsClosed);
                        Assert.False(manager.IsDetached(item.Id));
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        application.Lifetime?.Shutdown(0);
                    }
                });
            });

        var exitCode = builder.RunApplication(application);

        Assert.Null(captured);
        Assert.Equal(0, exitCode);
        Assert.True(reattached);
    }

    [Fact]
    public void Detached_placeholder_buttons_and_update_notes_heading_use_clear_copy_561_556()
    {
        using var session = AwTestApp.Fresh();
        var prevLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using (var h = session.MountNode(
                new DetachedSessionPlaceholderView
                {
                    SessionTitle = "Demo",
                    OnFocusWindow = static () => { },
                    OnReattach = static () => { },
                },
                new Size(480, 320)))
            {
                var allText = CollectText(h.Root.RootElement);
                Assert.Contains("聚焦独立窗口", allText, StringComparison.Ordinal);
                Assert.Contains("移回主窗口", allText, StringComparison.Ordinal);
                Assert.DoesNotContain("独立窗 ", allText, StringComparison.Ordinal);
                Assert.DoesNotContain("展开窗口", allText, StringComparison.Ordinal);
            }

            using (var hNotes = session.MountNode(
                new AwUpdateNotesDialogView { Version = "2.0.7", NotesMarkdown = "- Fix" },
                new Size(640, 480)))
            {
                var allText = CollectText(hNotes.Root.RootElement);
                Assert.Contains("更新内容", allText, StringComparison.Ordinal);
                Assert.Contains("v2.0.7", allText, StringComparison.Ordinal);
                Assert.DoesNotContain("{0}", allText, StringComparison.Ordinal);
            }
        }
        finally
        {
            AppLangResources.SetLanguage(prevLang);
        }
    }

    [Fact]
    public void Sidebar_popout_and_detached_toolbar_buttons_render_arc_tooltips_560()
    {
        using var session = AwTestApp.Fresh();
        var prevLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            var rowItem = new AwSessionRowItem(
                Id: "s-560",
                ProjectId: "p-1",
                Title: "Codex",
                Kind: ProjectItemKind.Agent,
                AgentId: "codex");
            using (var hRow = session.MountNode(new AwItemRowView { Item = rowItem }, new Size(280, 40)))
            {
                var popout = FindFirstByAttr(hRow.Root.RootElement, "data-slot", "session-row-popout");
                Assert.NotNull(popout);
                Assert.Equal("在独立窗口中打开", popout!.GetAttribute("title"));
                Assert.Equal("在独立窗口中打开", popout.GetAttribute("aria-label"));
            }

            var model = new DetachedSessionWindowModel("s-560", DetachedSessionKind.ProjectAgent, "Codex", "Octopus", "codex");
            using (var hHost = session.MountNode(new DetachedSessionWindowHost { Model = model, SessionContent = new Div() }, new Size(640, 480)))
            {
                var pinBtn = FindFirstByAttr(hHost.Root.RootElement, "data-action", "detached-toggle-pin");
                var capsuleBtn = FindFirstByAttr(hHost.Root.RootElement, "data-action", "detached-toggle-capsule");
                Assert.NotNull(pinBtn);
                Assert.NotNull(capsuleBtn);
                Assert.Equal("窗口置顶", pinBtn!.GetAttribute("title"));
                Assert.Equal("收起为悬浮迷你胶囊", capsuleBtn!.GetAttribute("title"));

                model.TogglePin();
                session.PumpFrames(2);
                pinBtn = FindFirstByAttr(hHost.Root.RootElement, "data-action", "detached-toggle-pin");
                Assert.Equal("取消置顶", pinBtn!.GetAttribute("title"));
            }
        }
        finally
        {
            AppLangResources.SetLanguage(prevLang);
        }
    }

    [Fact]
    public void Narrow_explorer_panel_keeps_pinned_plugin_inline_553()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwExplorerPanelState("/workspace/demo")
        {
            AvailableTabBarWidth = 220.0,
            ShowTunnelsTab = true,
        };
        state.GitRepositories.Add(new AwGitRepositoryGroup("r1", "demo", "/workspace/demo", "main"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-todo", "待办", "check-square"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-monitor", "监控", "activity"));

        // Before pinning, narrow width pushes both plugins to overflow.
        var (inlineBefore, overflowBefore) = state.SplitPluginPanels();
        Assert.Empty(inlineBefore);
        Assert.Equal(2, overflowBefore.Count);

        // Pinning "待办" to index 0 keeps it visible in the inline tab strip even at 220px.
        state.MovePluginPanel("p-todo", 0);
        var (inlineAfter, overflowAfter) = state.SplitPluginPanels();
        Assert.Single(inlineAfter);
        Assert.Equal("p-todo", inlineAfter[0].Id);
        Assert.Single(overflowAfter);
        Assert.Equal("p-monitor", overflowAfter[0].Id);

        using var handle = session.MountNode(new AwExplorerPanelView { State = state }, new Size(240, 500));
        var inlineTabs = FindAllWithAttr(handle.Root.RootElement, "data-plugin-panel-id");
        Assert.Single(inlineTabs);
        Assert.Equal("p-todo", inlineTabs[0].GetAttribute("data-plugin-panel-id"));
        Assert.Equal("待办", inlineTabs[0].GetAttribute("title"));
    }

    [Fact]
    public void Git_branch_graph_load_cancels_superseded_load_and_highlight_tracks_previous_line_550()
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = new AwGitRepositoryGroup("r1", "demo", "/workspace/demo", "main");
        var (firstLoad, firstToken) = repo.BeginBranchGraphLoad(ct);
        Assert.False(firstToken.IsCancellationRequested);
        Assert.True(repo.IsCurrentBranchGraphLoad(firstLoad));

        var (secondLoad, secondToken) = repo.BeginBranchGraphLoad(ct);
        Assert.True(firstToken.IsCancellationRequested);
        Assert.False(secondToken.IsCancellationRequested);
        Assert.False(repo.IsCurrentBranchGraphLoad(firstLoad));
        Assert.True(repo.IsCurrentBranchGraphLoad(secondLoad));

        var highlight = new AwGitGraphHighlight();
        var transitions = new List<(int? Previous, int? Current)>();
        highlight.Changed += (prev, curr) => transitions.Add((prev, curr));
        highlight.Set(1);
        highlight.Set(1);
        highlight.Set(2);
        highlight.Set(null);

        Assert.Equal([(null, 1), (1, 2), (2, null)], transitions);
    }

    private static Element? FindFirstByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (child is Element el && FindFirstByAttr(el, attr, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllWithAttr(Element root, string attr)
    {
        var results = new List<Element>();
        Walk(root, attr, results);
        return results;

        static void Walk(Element el, string attrName, List<Element> acc)
        {
            if (el.GetAttribute(attrName) is not null)
            {
                acc.Add(el);
            }

            foreach (var child in el.Children)
            {
                if (child is Element childEl)
                {
                    Walk(childEl, attrName, acc);
                }
            }
        }
    }

    private static string CollectText(Element root) =>
        (root.TextContent ?? string.Empty).Trim();

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Timed out waiting for condition.");
            await Task.Delay(15, ct).ConfigureAwait(false);
        }
    }

    private sealed class SingleTransportFactory(IAwAgentTransport transport) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => transport;
    }

    private sealed class CustomOptionRecordingTransport : IAwAgentTransport
    {
        private readonly List<AcpSessionConfigOption> _configOptions =
        [
            new AcpSessionConfigOption
            {
                Id = "collaboration_mode",
                Name = "Collaboration mode",
                Description = "Switch between Default and Plan",
                Type = "select",
                CurrentValue = "default",
                Options =
                [
                    new AcpConfigSelectOption { Value = "default", Name = "Default" },
                    new AcpConfigSelectOption { Value = "plan", Name = "Plan" },
                ],
            },
            new AcpSessionConfigOption
            {
                Id = "strict_plan",
                Name = "Strict Plan",
                Type = "boolean",
                CurrentValue = "false",
                CurrentBoolValue = false,
            },
        ];

        public bool IsConnected { get; private set; }
        public string? SessionId => "sess-551";
        public string? AgentVersion => "2.13.0";
        public int ProtocolVersion => 2;
        public string SourceLabel => "codex-acp";
        public AcpSessionModeState? Modes => null;
        public AcpSessionModelState? Models => null;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _configOptions;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];
        public List<(string ConfigId, string Value)> ConfigCalls { get; } = [];
        public List<(string ConfigId, bool Value)> BooleanCalls { get; } = [];

        public event Action<AcpRuntimeEvent>? EventReceived;

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            var result = new AcpSessionStartResult
            {
                SessionId = "sess-551",
                ConfigOptions = _configOptions,
            };
            return Task.FromResult(result);
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
        {
            ConfigCalls.Add((configId, value));
            EventReceived?.Invoke(new AcpDiagnosticEvent($"set:{configId}={value}"));
            return Task.CompletedTask;
        }

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default)
        {
            BooleanCalls.Add((configId, value));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
