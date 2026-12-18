using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AwAUI.Appearance;
using Octopus.App.AwAUI.Appearance.Overlays;
using Octopus.App.AwAUI.Dialogs;
using Octopus.App.AwAUI.Shell;
using Octopus.App.AwAUI.Sidebar;
using Octopus.App.AwAUI.Windows;
using Octopus.App.AwAUI.Workspace;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Xunit;

namespace Octopus.App.AwAUI.Tests;

public sealed class ShellWorkspaceTests
{
    [Fact]
    public void Full_shell_mounts_titlebar_rail_sidebar_workspace_and_toggles_layout_slots()
    {
        using var session = AwTestApp.Fresh();
        OctopusAwShell? shellRef = null;

        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-shell"));
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-topbar"));
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-rail"));
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-primary-sidebar"));
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-workspace"));
                Assert.Null(FindByAttr(root, "data-slot", "octopus-statusbar"));

                // Toggle status bar and Codex tree sidebar via LayoutCustomizerState
                Assert.NotNull(shellRef);
                shellRef!.LayoutState.ToggleStatusBar();
                shellRef.LayoutState.ApplyPreset(WorkbenchLayoutPresets.Codex);
                session.PumpFrames(2);

                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-codex-sidebar"));
                Assert.Null(FindByAttr(root, "data-slot", "octopus-rail"));

                // Switch back to Classic and open layout customizer modal
                shellRef.LayoutState.ResetToDefault();
                shellRef.LayoutState.ToggleStatusBar();
                shellRef.LayoutState.Open();
                session.PumpFrames(2);

                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-statusbar"));
                Assert.NotNull(FindByAttr(root, "data-slot", "layout-customizer"));
            },
            shellFactory: theme =>
            {
                shellRef = new OctopusAwShell { ThemeService = theme };
                return shellRef;
            });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Sidebar_collapse_project_switch_device_switch_worktrees_and_subagents_render()
    {
        using var session = AwTestApp.Fresh();
        var sidebar = new AwSidebarState();
        sidebar.SetDevices(
        [
            new AwDeviceEntry("local", "MacBook Pro", "Local machine", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, "#3B82F6", ProjectCount: 2),
            new AwDeviceEntry("cloud-1", "HK Cloud", "Octopus Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, "#0284C7", ProjectCount: 1),
            new AwDeviceEntry("ssh-1", "prod-web", "10.0.0.5", AwDeviceKind.Ssh, AwDeviceConnectionStatus.SshReady, "#6366F1", ProjectCount: 0),
        ], activeDeviceId: "local");

        sidebar.SetProjects(
            [
                new AwProjectChipItem("proj-a", "Octopus", "/code/Octopus", "local", "#4F46E5", GroupId: "grp-1", Activity: AwSessionActivity.Working),
                new AwProjectChipItem("proj-b", "OpenSandbox", "/code/OpenSandbox", "local", "#10B981", GroupId: "grp-1"),
                new AwProjectChipItem("proj-cloud", "CloudRepo", "/srv/app", "cloud-1", "#0284C7"),
            ],
            [
                new AwProjectGroupItem("grp-1", "Core", "#6366F1", IsExpanded: false),
            ]);

        var subagents = new[]
        {
            new AwSubagentItem("sub-1", "research", "Scan APIs", "Reading files...", AwSubagentStatus.Running, 4, "12s"),
            new AwSubagentItem("sub-2", "build", "Verify build", "0 errors", AwSubagentStatus.Done, 2, "5s"),
        };
        sidebar.SetProjectWorkspaces("proj-a",
        [
            new AwWorkspaceGroupItem("ws-default", "main", IsDefault: true),
            new AwWorkspaceGroupItem("ws-feat", "collab/agy-3aa6", IsDefault: false, TaskKey: "#3283", DeviceName: "HK Cloud", IsDeviceCloud: true),
        ]);
        sidebar.SetProjectSessions("proj-a",
        [
            new AwSessionRowItem("sess-1", "proj-a", "Claude Architect", ProjectItemKind.Agent, AgentId: "claude", WorkspaceId: "ws-feat", Activity: AwSessionActivity.Working, HostBadge: "HK Cloud", IsCloudHost: true, BranchLabel: "agy-3aa6", Subagents: subagents),
            new AwSessionRowItem("sess-2", "proj-a", "Terminal", ProjectItemKind.Terminal, WorkspaceId: "ws-default", Activity: AwSessionActivity.Done),
        ]);
        sidebar.SetTeamSpaces(
            [
                new AwTeamSpaceOption(null, "Personal"),
                new AwTeamSpaceOption("team-1", "Core Team", "Admin", "Pro"),
            ],
            [
                new AwTeamCloudMachine("vm-1", "hk-free-01", "Ready", AwDeviceConnectionStatus.Online),
            ],
            selectedTeamId: "team-1");

        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
            SidebarState = sidebar,
        };
        using var mounted = session.MountNode(shell, new Size(1280, 760));
        var root = mounted.Root.RootElement;

        // Verify TeamSpaceBar, ProjectGroup, WorkspaceGroup, and SessionRow mounted
        Assert.NotNull(FindByAttr(root, "data-slot", "team-space-bar"));
        Assert.NotNull(FindByAttr(root, "data-project-group", "grp-1"));
        Assert.NotNull(FindByAttr(root, "data-workspace-group", "ws-feat"));
        Assert.NotNull(FindByAttr(root, "data-session-row", "sess-1"));

        // Expand project group and subagent list
        sidebar.ToggleGroupExpanded("grp-1");
        sidebar.ToggleSubagentsExpanded("sess-1");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-project-chip", "proj-a"));
        Assert.NotNull(FindByAttr(root, "data-slot", "subagent-list"));
        Assert.NotNull(FindByAttr(root, "data-subagent", "sub-1"));

        // Status filter switches between Working and Completed
        sidebar.SetStatusFilter(SessionStatusFilter.Working);
        Assert.Single(sidebar.GetFilteredSessions("proj-a"));
        sidebar.SetStatusFilter(SessionStatusFilter.Completed);
        Assert.Single(sidebar.GetFilteredSessions("proj-a"));
        sidebar.SetStatusFilter(SessionStatusFilter.All);

        // Open device switcher popover and switch to cloud device
        sidebar.ToggleDeviceSwitcher();
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "device-switcher"));
        Assert.NotNull(FindByAttr(root, "data-device-row", "cloud-1"));

        sidebar.SelectDevice("cloud-1");
        session.PumpFrames(2);
        Assert.Equal("cloud-1", sidebar.ActiveDeviceId);
        Assert.Equal("proj-cloud", sidebar.CurrentProject?.Id);
        Assert.False(sidebar.IsDeviceSwitcherOpen);

        // Collapse sidebar -> hides rail and shows collapsed lead capsule
        sidebar.ToggleSidebarCollapsed();
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "octopus-rail"));
        Assert.NotNull(FindByAttr(root, "data-slot", "octopus-collapsed-lead"));
    }

    [Fact]
    public async Task Workspace_dock_supports_open_activate_split_close_and_warm_agent_preservation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var createdCount = 0;
        var registry = new AwTabContentRegistry((project, item) =>
        {
            createdCount++;
            var node = new Div
            {
                Children = [new Text($"{project.Name}:{item.Title}#{createdCount}")],
            };
            node.Attributes["data-live-instance"] = createdCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new AwTabContentHandle(item.Id, item.Kind, node);
        });

        var dialogs = new AwDialogCoordinator();
        var confirmation = new AwCloseConfirmation(registry, dialogs);
        var warmDocking = new AwWarmAgentDocking(maxWarmHiddenViews: 2);
        var project = new Project { Id = "p1", Name = "Octopus", Path = "/workspace/Octopus" };
        using var dock = new AwProjectDockController(
            project,
            registry,
            confirmation,
            newTerminalFactory: () => new ProjectItem { Id = "term-auto", Kind = ProjectItemKind.Terminal, Title = "Auto Terminal" },
            warmDocking: warmDocking);

        var agent1 = new ProjectItem { Id = "agent-1", Kind = ProjectItemKind.Agent, Title = "Claude 1", AgentId = "claude" };
        var agent2 = new ProjectItem { Id = "agent-2", Kind = ProjectItemKind.Agent, Title = "Codex 2", AgentId = "codex" };
        var term1 = new ProjectItem { Id = "term-1", Kind = ProjectItemKind.Terminal, Title = "Zsh" };

        var pane1 = dock.OpenItem(agent1, activate: true);
        var originalAgent1Node = pane1.Content;
        Assert.NotNull(originalAgent1Node);

        var pane2 = dock.OpenItem(agent2, activate: true);
        var pane3 = dock.OpenItem(term1, activate: true);

        // Mount AwWorkspaceView on HeadlessWindow
        var workspaceView = new AwWorkspaceView
        {
            ProjectDock = dock,
            HasProject = true,
        };
        using var mounted = session.MountNode(workspaceView, new Size(1000, 640));
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "octopus-workspace"));
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "strip-add-button"));

        // Switch back to agent-1 -> AwWarmAgentDocking returns the EXACT same Node instance (zero view reconstruction)
        Assert.True(dock.ActivateTab(agent1.Id));
        session.PumpFrames(2);
        Assert.Same(originalAgent1Node, pane1.Content);
        Assert.Equal(3, createdCount);

        // Split right creates a second DockGroup
        Assert.Equal(1, dock.GroupCount);
        Assert.True(dock.SplitRight(pane3.Id));
        session.PumpFrames(2);
        Assert.Equal(2, dock.GroupCount);

        // Close confirmation protects tabs with unsaved changes
        var handle2 = Assert.IsType<AwTabContentHandle>(registry.Find(agent2.Id));
        handle2.HasUnsavedChangesCallback = () => Task.FromResult(true);

        var closeTask = dock.CloseTabAsync(agent2.Id);
        Assert.True(dialogs.IsOpen);
        Assert.Equal(AwDialogKind.Confirm, dialogs.ActiveKind);
        dialogs.Cancel();
        Assert.False(await closeTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(3, dock.PaneCount);

        // Confirm close removes the pane cleanly
        var confirmTask = dock.CloseTabAsync(agent2.Id);
        dialogs.Complete(true);
        Assert.True(await confirmTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(2, dock.PaneCount);
        Assert.False(warmDocking.Contains(agent2.Id));

        // Verify LRU eviction when warm hidden views exceed MaxWarmHiddenViews (2)
        var warmTest = new AwWarmAgentDocking(maxWarmHiddenViews: 2);
        var evicted = new List<string>();
        warmTest.ViewEvicted += (_, id) => evicted.Add(id);
        warmTest.Register("a1", new Div());
        warmTest.Register("a2", new Div());
        warmTest.Register("a3", new Div());
        warmTest.MarkHidden("a1");
        warmTest.MarkHidden("a2");
        Assert.Empty(evicted);
        warmTest.MarkHidden("a3");
        Assert.Equal(["a1"], evicted);
        Assert.False(warmTest.Contains("a1"));
        Assert.True(warmTest.Contains("a2"));
        Assert.True(warmTest.Contains("a3"));
    }

    [Fact]
    public void QuickJumpPalette_searches_filters_command_mode_navigates_and_executes()
    {
        using var session = AwTestApp.Fresh();
        var state = new QuickJumpPaletteState();
        string? executedId = null;

        state.SetItems(
        [
            new QuickJumpItem("sess-1", "Refactor Shell Chrome", "Octopus", "Session", QuickJumpItemKind.Session, IsAttention: true, Execute: () => executedId = "sess-1"),
            new QuickJumpItem("proj-1", "OpenSandbox", "/code/OpenSandbox", "Project", QuickJumpItemKind.Project, Execute: () => executedId = "proj-1"),
            new QuickJumpItem("cmd-1", "Toggle Sidebar", "View", "Command", QuickJumpItemKind.Command, Keywords: "collapse panel", Execute: () => executedId = "cmd-1"),
            new QuickJumpItem("cmd-2", "Customize Layout", "View", "Command", QuickJumpItemKind.Command, Keywords: "preset codex", Execute: () => executedId = "cmd-2"),
        ]);

        state.Open();
        using var mounted = session.MountNode(new QuickJumpPalette { State = state }, new Size(900, 600));
        var root = mounted.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-slot", "quick-jump-palette"));
        Assert.NotNull(FindByAttr(root, "data-slot", "quick-jump-input"));

        // Default non-command mode excludes raw commands when query is empty and ranks attention session first
        Assert.Equal("sess-1", state.SelectedItem?.Id);

        // Fuzzy query matches OpenSandbox
        state.SetQuery("osbx");
        session.PumpFrames(2);
        Assert.Single(state.Results);
        Assert.Equal("proj-1", state.SelectedItem?.Id);
        Assert.NotNull(FindByAttr(root, "data-qj-item", "proj-1"));

        // Switch to '>' command mode and navigate with MoveSelection
        state.SetQuery(">");
        session.PumpFrames(2);
        Assert.True(state.IsCommandMode);
        Assert.Equal(2, state.Results.Count);

        var firstId = state.SelectedItem?.Id;
        state.MoveSelection(1);
        var secondId = state.SelectedItem?.Id;
        Assert.NotEqual(firstId, secondId);

        Assert.True(state.ExecuteSelected());
        Assert.Equal(secondId, executedId);
        Assert.False(state.IsOpen);
    }

    [Theory]
    [InlineData(WindowsMinimizeRestorePolicy.WmInitMenu, 0, true, WindowsMinimizeRestorePolicy.Action.RepairSystemMenuAndHandle, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmInitMenu, 0, false, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmInitMenuPopup, 0, true, WindowsMinimizeRestorePolicy.Action.RepairSystemMenuPassThrough, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeMinimized, true, WindowsMinimizeRestorePolicy.Action.RepairSystemMenuPassThrough, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeRestored, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeMaximized, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeRestored, true, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmShowWindow, 1, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmShowWindow, 0, false, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmActivate, WindowsMinimizeRestorePolicy.WaActive, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmActivate, WindowsMinimizeRestorePolicy.WaClickActive, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmActivate, (1 << 16) | WindowsMinimizeRestorePolicy.WaActive, false, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSysCommand, WindowsMinimizeRestorePolicy.ScRestore, true, WindowsMinimizeRestorePolicy.Action.RestoreIconicWindowAndHandle, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSysCommand, WindowsMinimizeRestorePolicy.ScRestore | 0x0002, true, WindowsMinimizeRestorePolicy.Action.RestoreIconicWindowAndHandle, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSysCommand, WindowsMinimizeRestorePolicy.ScRestore, false, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSysCommand, WindowsMinimizeRestorePolicy.ScMinimize, true, WindowsMinimizeRestorePolicy.Action.None, false)]
    public void WindowsMinimizeRestorePolicy_decision_matrix_matches_win32_rules(
        uint msg,
        long wParam,
        bool isIconic,
        WindowsMinimizeRestorePolicy.Action expectedAction,
        bool expectedRepairsMenu)
    {
        var action = WindowsMinimizeRestorePolicy.Decide(msg, (nint)wParam, isIconic);
        Assert.Equal(expectedAction, action);
        Assert.Equal(expectedRepairsMenu, WindowsMinimizeRestorePolicy.RepairsSystemMenu(action));
    }

    [Theory]
    [InlineData(true, false, false, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, false, true, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, true, false, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, true, true, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(false, true, false, WindowsMinimizeRestorePolicy.SwShow)]
    [InlineData(false, true, true, WindowsMinimizeRestorePolicy.SwShowMaximized)]
    [InlineData(false, false, false, null)]
    [InlineData(false, false, true, null)]
    public void WindowsMinimizeRestorePolicy_resolve_native_show_command_matrix(
        bool isIconic,
        bool isCloaked,
        bool isZoomed,
        int? expectedCommand)
    {
        Assert.Equal(expectedCommand, WindowsMinimizeRestorePolicy.ResolveNativeShowCommand(isIconic, isCloaked, isZoomed));
        Assert.Equal(isZoomed ? WindowState.Maximized : WindowState.Normal, WindowsMinimizeRestorePolicy.ResolveRestoredWindowState(isZoomed));
    }

    [Fact]
    public void All_six_theme_overlays_and_plugin_overlay_layer_mount_and_render_without_exception()
    {
        using var session = AwTestApp.Fresh();
        var effectsState = new AwThemeEffectsState();

        var fullEffects = new ThemeEffects(
            InputGlow: new InputGlowEffect(InputGlowStyle.Orbit, ["#22D3EE", "#38BDF8", "#818CF8"], 0.85, AccelerateOnAgentWorking: true),
            AmbientGrid: new AmbientGridEffect("grid", 0.14),
            HudCorners: true,
            Glass: new GlassEffect(
                Backdrop: GlassBackdropKind.Vibrancy,
                SpecularRim: new GlassSpecularRimEffect(Enabled: true, Intensity: 0.78, PointerFollow: true),
                FrostNoiseOpacity: 0.03,
                FallbackMesh: true,
                AgentIridescentShimmer: true),
            Mascot: new MascotEffect("mascot.json", Size: 42, Tint: "#FF7A38", IdleSpeed: 0.6, WorkingSpeed: 1.6, Opacity: 0.95),
            ComposerSnow: new ComposerSnowEffect(Enabled: true, Density: 0.7, FallSpeed: 1.0, DriftHeight: 7.0, SkyHeight: 80.0, FrostIntensity: 0.8, Wind: 0.25, Opacity: 0.95));

        effectsState.SetEffects(fullEffects, "#38BDF8");
        effectsState.SetPluginOverlays(
        [
            new PluginOverlaySpec(
                "plugin.winter",
                "composer-fx",
                OverlayAnchor.ComposerAbove,
                [
                    new ParticleLayerSpec(OverlayParticleShape.Snowflake, Count: 16, Speed: 1.0f),
                    new GradientBorderLayerSpec(["#38BDF8", "#818CF8"], Thickness: 1.5f, Glow: 0.6f, Animated: true),
                    new CanvasLayerSpec(OverlayCoordinateSpace.Relative,
                    [
                        new CanvasCircleOp(0.5f, 0.5f, 12f, Fill: "#38BDF888", Stroke: "#FFFFFFAA"),
                        new CanvasRectOp(0.1f, 0.1f, 0.2f, 0.2f, Radius: 4f, Fill: "#818CF866"),
                        new CanvasLineOp(0f, 0f, 1f, 1f, Color: "#38BDF8AA", StrokeWidth: 1.2f),
                        new CanvasPathOp("M 0.1 0.2 L 0.5 0.8 L 0.9 0.2 Z", Fill: "#22D3EE44", Stroke: "#FFFFFF88"),
                        new CanvasLinearGradientRectOp(0f, 0f, 1f, 0.3f, 6f, 0f, 0f, 1f, 0f, [new OverlayGradientStop("#38BDF888", 0f), new OverlayGradientStop("#818CF800", 1f)]),
                        new CanvasRadialGlowOp(0.5f, 0.5f, 40f, "#FF7A3888"),
                    ]),
                ]),
        ]);

        var stage = new Div
        {
            Style = "position:relative;width:640px;height:360px;",
            Children =
            [
                new AwThemeAmbientGridOverlay { EffectsState = effectsState },
                new AwThemeGlassBackdrop { CornerRadius = 16, BlurSigma = 12, SheenOpacity = 0.9, EffectsState = effectsState },
                new AwThemeGlassRimOverlay { CornerRadius = 16, IntensityScale = 0.9, EffectsState = effectsState },
                new AwThemeInputGlowOverlay { IsAgentWorking = true, IsTargetFocused = true, CornerRadius = 12, EffectsState = effectsState },
                new AwThemeMascotOverlay { IsAgentWorking = true, EffectsState = effectsState },
                new AwThemeSnowOverlay { IsAgentWorking = true, CornerRadius = 12, EffectsState = effectsState },
                new AwPluginOverlayLayer { IsComposerHost = true, IsAgentWorking = true, CornerRadius = 12, EffectsState = effectsState },
            ],
        };

        using var mounted = session.MountNode(stage, new Size(720, 420));
        session.PumpFrames(5);

        var root = mounted.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-overlay", "ambient-grid"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "glass-backdrop"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "glass-rim"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "input-glow"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "mascot"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "composer-snow"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "plugin-composer"));

        // Verify dots ambient grid + reduced motion + empty reset all render cleanly
        effectsState.SetEffects(fullEffects with { AmbientGrid = new AmbientGridEffect("dots", 0.2) }, "#FF7A38");
        effectsState.SetGlassRuntime(new AwWindowGlassRuntime(false, true, true, true));
        session.PumpFrames(2);

        effectsState.Reset();
        session.PumpFrames(2);
        Assert.True(mounted.Root.FrameNumber > 0);
    }

    [Fact]
    public async Task Detached_session_host_switches_capsule_mode_and_dialogs_resolve_async()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        // 1. Detached session window host toggles normal <-> mini capsule mode and Quick Approve
        var model = new DetachedSessionWindowModel("item-1", DetachedSessionKind.ProjectAgent, "Claude", "Octopus", agentId: "claude", hasRightPanel: true);
        var approved = false;
        model.QuickApproveRequested += (_, _) => approved = true;
        model.UpdateLiveStatus(isWorking: true, isWaitingApproval: true, hasPendingApproval: true, pendingApprovalSummary: "Run dotnet test");

        var host = new DetachedSessionWindowHost
        {
            Model = model,
            SessionContent = new Div { Children = [new Text("Live Agent View")] },
            RightDrawerContent = new Div { Children = [new Text("Inspector")] },
        };
        using var mountedDetached = session.MountNode(host, new Size(960, 680));
        Assert.NotNull(FindByAttr(mountedDetached.Root.RootElement, "data-slot", "detached-normal"));

        model.ToggleMiniCapsule();
        session.PumpFrames(2);
        Assert.True(model.IsMiniCapsule);
        Assert.NotNull(FindByAttr(mountedDetached.Root.RootElement, "data-slot", "detached-capsule"));

        model.RequestQuickApprove();
        Assert.True(approved);

        model.ExpandFromCapsule();
        session.PumpFrames(2);
        Assert.True(model.IsNormalMode);
        Assert.NotNull(FindByAttr(mountedDetached.Root.RootElement, "data-slot", "detached-normal"));

        // 2. Modal dialog host mounts and resolves each core dialog kind
        var dialogs = new AwDialogCoordinator();
        using var mountedDialog = session.MountNode(new AwModalDialogHost { Coordinator = dialogs }, new Size(800, 600));

        var nameTask = dialogs.PromptNameAsync(new AwNameInputDialogRequest("Rename", "Name", "Old"), ct);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mountedDialog.Root.RootElement, "data-dialog-kind", nameof(AwDialogKind.NameInput)));
        dialogs.Complete("Renamed");
        Assert.Equal("Renamed", await nameTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        var projTask = dialogs.ShowNewProjectAsync("/code/demo", ct);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mountedDialog.Root.RootElement, "data-dialog-kind", nameof(AwDialogKind.NewProject)));
        dialogs.Complete(new AwNewProjectDialogResult("/code/demo", "demo", "local", EnableSandbox: true));
        var projResult = await projTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(projResult);
        Assert.Equal("demo", projResult!.Name);

        var wsTask = dialogs.ShowCreateWorkspaceAsync("/code/demo", ["main", "develop"], ct);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mountedDialog.Root.RootElement, "data-dialog-kind", nameof(AwDialogKind.CreateWorkspace)));
        dialogs.Complete(new AwCreateWorkspaceDialogResult("feat/awaui", "main"));
        var wsResult = await wsTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("feat/awaui", wsResult?.BranchName);

        var sshTask = dialogs.ShowSshHostFormAsync(ct: ct);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mountedDialog.Root.RootElement, "data-dialog-kind", nameof(AwDialogKind.SshHost)));
        dialogs.Complete(new AwSshHostDialogResult("prod", "10.0.0.5", "ubuntu", 22));
        var sshResult = await sshTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("prod", sshResult?.Alias);
    }

    [Fact]
    public void Window_placement_tracker_captures_normal_and_maximized_placement()
    {
        using var session = AwTestApp.Fresh();
        // Pre-show frameless borderless window configuration
        var framelessWindow = new Window(new WindowOptions
        {
            Title = "Frameless Test",
            Size = new Size(900, 600),
            Decorations = WindowDecorations.System,
        });
        var preShowChrome = new AwWindowChromeController();
        preShowChrome.Attach(framelessWindow, borderless: true);
        Assert.Equal(WindowDecorations.None, framelessWindow.Decorations);
        Assert.True(preShowChrome.IsFrameless);

        var exitCode = session.RunDesktop(ctx =>
        {
            var window = ctx.Lifetime.MainWindow!;
            var chrome = new AwWindowChromeController(window);
            chrome.Attach(window, borderless: true);

            window.Resize(new Size(1100, 700));
            var normal = AwWindowPlacementTracker.Capture(window, session.Settings);
            Assert.False(normal.IsMaximized);
            Assert.Equal(1100, normal.Width, precision: 0);
            Assert.Equal(700, normal.Height, precision: 0);

            window.WindowState = WindowState.Maximized;
            var maximized = AwWindowPlacementTracker.Capture(window, session.Settings);
            Assert.True(maximized.IsMaximized);
            Assert.Equal(1100, maximized.Width, precision: 0);
            Assert.Equal(700, maximized.Height, precision: 0);

            // Restoring from minimized keeps managed WindowState consistent
            window.WindowState = WindowState.Minimized;
            chrome.RestoreForeground();
            Assert.NotEqual(WindowState.Minimized, window.WindowState);
        });

        Assert.Equal(0, exitCode);
    }

    private static Element? FindByAttr(Element root, string name, string expected)
    {
        if (string.Equals(root.GetAttribute(name), expected, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, expected) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
