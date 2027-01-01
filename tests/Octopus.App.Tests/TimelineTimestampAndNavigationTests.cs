using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for Issue #495 (always-visible message date &amp; time) and
/// Issue #524 (tab history Back/Forward navigation via Alt+Left/Right, Cmd+[/], and BrowserBack/Forward).
/// </summary>
public sealed class TimelineTimestampAndNavigationTests
{
    private sealed class FixedTimeProvider(DateTimeOffset utcNow, TimeZoneInfo localZone) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => localZone;
    }

    [Fact]
    public void Middle_scroll_uses_a_dead_zone_and_speed_increases_in_both_directions()
    {
        Assert.Equal(0, AwMiddleScroll.Speed(-8));
        Assert.Equal(0, AwMiddleScroll.Speed(8));
        Assert.True(AwMiddleScroll.Speed(60) > AwMiddleScroll.Speed(20));
        Assert.Equal(-AwMiddleScroll.Speed(60), AwMiddleScroll.Speed(-60));
        Assert.Equal(2400, AwMiddleScroll.Speed(5000));
    }

    [Fact]
    public void Middle_scroll_selects_the_nearest_scrollable_ancestor()
    {
        using var session = AwTestApp.Fresh();
        var scroll = new ScrollController();
        var child = new Ref<Element>();
        var view = new Div
        {
            Style = "height:100px;overflow-y:scroll;",
            ScrollController = scroll,
            Children = { new Div { Ref = child, Style = "height:600px;flex-shrink:0;" } },
        };
        using var mounted = session.MountNode(view, new Size(300, 100));
        session.PumpFrames(4);
        Assert.Same(scroll, AwMiddleScroll.FindTarget(child.Current));
        Assert.Null(AwMiddleScroll.FindTarget(mounted.Root.RootElement));
    }

    [Fact]
    public void Middle_scroll_keeps_moving_between_pointer_events_and_stops_on_click()
    {
        using var session = AwTestApp.Fresh();
        var scroll = new ScrollController();
        var closed = false;
        var overlay = new AwMiddleScroll
        {
            Controller = scroll,
            Origin = new Point(100, 40),
            Close = () => closed = true,
        };
        var view = new Div
        {
            Style = "position:relative;width:300px;height:200px;",
            Children =
            {
                new Div
                {
                    Style = "height:200px;overflow-y:scroll;",
                    ScrollController = scroll,
                    Children = { new Div { Style = "height:12000px;flex-shrink:0;" } },
                },
                overlay,
            },
        };
        using var mounted = session.MountNode(view, new Size(300, 200));
        session.PumpFrames(4);
        var point = new Point(100, 100);
        var move = new RawPointerEvent(RawPointerEventType.Move, PointerType.Mouse, 1, point,
            PointerButtons.None, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        mounted.Window.SendPointer(in move);

        void WaitForMovement(double previous)
        {
            // The coalesced UI clock can use wall time even when the platform pumps virtual frames.
            for (var i = 0; i < 30 && scroll.OffsetY <= previous; i++)
            {
                Thread.Sleep(16);
                session.PumpFrames(2);
            }
            Assert.True(scroll.OffsetY > previous, $"Offset {previous} -> {scroll.OffsetY}, max {scroll.MaxOffset.Y}, closed {closed}");
        }

        WaitForMovement(0);
        WaitForMovement(scroll.OffsetY);
        Assert.False(closed);
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, point,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(300));
        mounted.Window.SendPointer(in down);
        Assert.True(closed);
    }

    [Fact]
    public void Turn_bridge_formats_date_and_time_and_saved_timeline_preserves_per_entry_timestamps()
    {
        var zone = TimeZoneInfo.Utc;
        var fixedUtc = new DateTimeOffset(2026, 12, 24, 9, 35, 0, TimeSpan.Zero);
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = "/tmp",
        };
        using var bridge = new AwAgentTurnBridge(state, timeProvider: new FixedTimeProvider(fixedUtc, zone));

        var epoch = bridge.BeginUserTurn("Check deployment status");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("message", "All services healthy.", null));
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        Assert.Equal(2, state.Messages.Count);
        Assert.Equal("2026-12-24 09:35", state.Messages[0].TimestampText);
        Assert.Equal(fixedUtc, state.Messages[0].TimestampUtc);
        Assert.Equal("2026-12-24 09:35", state.Messages[1].TimestampText);
        Assert.Equal(fixedUtc, state.Messages[1].TimestampUtc);

        // Save and reload with distinct later SavedAt -> original per-entry timestamp must survive.
        var snapshot = AwMultiAgentTimelineLoader.Capture("item-ts-1", state.Messages);
        snapshot.SavedAt = fixedUtc.AddHours(12);

        var reloadedState = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = "/tmp",
        };
        using var reloadedBridge = new AwAgentTurnBridge(reloadedState, timeProvider: new FixedTimeProvider(fixedUtc.AddHours(12), zone));
        var hydrated = reloadedBridge.HydrateSavedTimeline(snapshot, replaceExisting: true);
        Assert.Equal(2, hydrated);
        Assert.Equal("2026-12-24 09:35", reloadedState.Messages[0].TimestampText);
        Assert.Equal("2026-12-24 09:35", reloadedState.Messages[1].TimestampText);
    }

    [Fact]
    public void Timeline_message_row_renders_always_visible_timestamps_for_user_and_assistant()
    {
        using var session = AwTestApp.Fresh();

        var userItem = new AwTimelineMessageItem
        {
            Id = "u-1",
            Kind = AwTimelineItemKind.User,
            AuthorName = "You",
            Text = "Ship the release",
            TimestampText = "2026-12-24 09:35",
        };
        var assistantItem = new AwTimelineMessageItem
        {
            Id = "a-1",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "codex",
            AuthorName = "Codex",
            MarkdownText = "Release shipped.",
            TimestampText = "2026-12-24 09:37",
            IsStreaming = false,
        };

        var rootNode = new Div
        {
            Style = "display: flex; flex-direction: column; width: 640px;",
            Children =
            {
                new AwAgentTimelineMessageRow { Item = userItem },
                new AwAgentTimelineMessageRow { Item = assistantItem },
            },
        };

        using var mounted = session.MountNode(rootNode, new Size(680, 480));
        session.PumpFrames(3);

        var root = mounted.Root.RootElement;
        var userTs = FindByAttribute(root, "data-slot", "timeline-user-timestamp");
        var assistantTs = FindByAttribute(root, "data-slot", "timeline-assistant-timestamp");
        Assert.NotNull(userTs);
        Assert.NotNull(assistantTs);
        Assert.Equal("2026-12-24 09:35", CollectText(userTs));
        Assert.Equal("2026-12-24 09:37", CollectText(assistantTs));
    }

    [Fact]
    public void Tab_navigation_history_walks_back_and_forward_and_skips_closed_tabs()
    {
        var history = new AwTabNavigationHistory();
        history.Record("p1", "tab-a");
        history.Record("p1", "tab-b");
        history.Record("p1", "tab-c");

        var open = new HashSet<string>(StringComparer.Ordinal) { "tab-a", "tab-c" };
        var active = "tab-c";

        Assert.True(history.TryNavigateBack(entry =>
        {
            if (!open.Contains(entry.PaneId))
            {
                return false;
            }

            active = entry.PaneId;
            return true;
        }));
        Assert.Equal("tab-a", active);

        Assert.True(history.TryNavigateForward(entry =>
        {
            if (!open.Contains(entry.PaneId))
            {
                return false;
            }

            active = entry.PaneId;
            return true;
        }));
        Assert.Equal("tab-c", active);

        // Recording a new tab after navigating back truncates forward history.
        Assert.True(history.TryNavigateBack(entry => open.Contains(entry.PaneId)));
        history.Record("p1", "tab-d");
        Assert.False(history.CanGoForward);
    }

    [Fact]
    public void Keyboard_dispatcher_resolves_back_and_forward_navigation_shortcuts()
    {
        // Windows / Linux: Alt+Left / Alt+Right
        Assert.Equal(
            AwShellShortcutCommand.NavigateBack,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.ArrowLeft, "ArrowLeft", KeyModifiers.Alt, useMacConventions: false));
        Assert.Equal(
            AwShellShortcutCommand.NavigateForward,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.ArrowRight, "ArrowRight", KeyModifiers.Alt, useMacConventions: false));

        // macOS: Cmd+[ / Cmd+] navigates history while Option+Left stays free for word navigation
        Assert.Equal(
            AwShellShortcutCommand.NavigateBack,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.BracketLeft, "[", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.NavigateForward,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.BracketRight, "]", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.None,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.ArrowLeft, "ArrowLeft", KeyModifiers.Alt, useMacConventions: true));

        // BrowserBack / BrowserForward key names work on all platforms
        Assert.Equal(
            AwShellShortcutCommand.NavigateBack,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Unknown, "BrowserBack", KeyModifiers.None, useMacConventions: false));
        Assert.Equal(
            AwShellShortcutCommand.NavigateForward,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Unknown, "BrowserForward", KeyModifiers.None, useMacConventions: true));
    }

    [Fact]
    public void Keyboard_dispatcher_resolves_global_ui_zoom_shortcuts()
    {
        // Windows / Linux: Ctrl+= / Ctrl+Shift+= / Ctrl+NumpadAdd, Ctrl+- / Ctrl+NumpadSubtract, Ctrl+0 / Ctrl+Numpad0
        Assert.Equal(
            AwShellShortcutCommand.ZoomIn,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Equal, "=", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(
            AwShellShortcutCommand.ZoomIn,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Equal, "+", KeyModifiers.Control | KeyModifiers.Shift, useMacConventions: false));
        Assert.Equal(
            AwShellShortcutCommand.ZoomIn,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.NumpadAdd, "+", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(
            AwShellShortcutCommand.ZoomOut,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Minus, "-", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(
            AwShellShortcutCommand.ZoomOut,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.NumpadSubtract, "-", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(
            AwShellShortcutCommand.ZoomReset,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Digit0, "0", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(
            AwShellShortcutCommand.ZoomReset,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Numpad0, "0", KeyModifiers.Control, useMacConventions: false));

        // macOS: Cmd+= / Cmd+- / Cmd+0
        Assert.Equal(
            AwShellShortcutCommand.ZoomIn,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Equal, "=", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.ZoomOut,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Minus, "-", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(
            AwShellShortcutCommand.ZoomReset,
            AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Digit0, "0", KeyModifiers.Meta, useMacConventions: true));
    }

    [Fact]
    public void ThemeService_steps_persists_clamps_and_applies_ui_scale_to_attached_root()
    {
        using var session = AwTestApp.Fresh();
        using var theme = new Octopus.App.Appearance.AwThemeService(session.Settings);
        using var mounted = session.MountNode(new Div(), new Size(640, 480));
        theme.Attach(mounted.Root);

        Assert.Equal(1.0, theme.UiScale, 2);
        Assert.Equal(1.0, mounted.Root.Host!.ContentScale, 2);

        Assert.Equal(1.1, theme.StepUiScale(+1), 2);
        Assert.Equal(1.1, session.Settings.Current.Appearance.UiScale, 2);
        Assert.Equal(1.1, mounted.Root.Host.ContentScale, 2);

        Assert.Equal(1.0, theme.StepUiScale(-1), 2);
        Assert.Equal(0.9, theme.StepUiScale(-1), 2);
        Assert.Equal(0.9, mounted.Root.Host.ContentScale, 2);

        Assert.Equal(Octopus.Core.Settings.AppearanceSettings.MaxUiScale, theme.SetUiScale(5.0), 2);
        Assert.Equal(Octopus.Core.Settings.AppearanceSettings.MinUiScale, theme.SetUiScale(0.1), 2);

        Assert.Equal(1.0, theme.ResetUiScale(), 2);
        Assert.Equal(1.0, session.Settings.Current.Appearance.UiScale, 2);
        Assert.Equal(1.0, mounted.Root.Host.ContentScale, 2);
    }

    [Fact]
    public async Task Workbench_runtime_navigates_back_and_forward_across_open_tabs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectDir = Path.Combine(session.Paths.Root, "nav-project");
        Directory.CreateDirectory(projectDir);
        var fileA = Path.Combine(projectDir, "a.txt");
        var fileB = Path.Combine(projectDir, "b.txt");
        await File.WriteAllTextAsync(fileA, "A", ct);
        await File.WriteAllTextAsync(fileB, "B", ct);

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var project = await runtime.AddProjectAsync(projectDir, cancellationToken: ct);
            Assert.NotNull(project);

            var paneA = runtime.OpenFileTab(fileA);
            var paneB = runtime.OpenFileTab(fileB);
            Assert.NotNull(paneA);
            Assert.NotNull(paneB);
            Assert.Equal(paneB.Id, runtime.ActiveProjectDock?.ActivePane?.Id);

            Assert.True(runtime.NavigateBackTab());
            Assert.Equal(paneA.Id, runtime.ActiveProjectDock?.ActivePane?.Id);

            Assert.True(runtime.NavigateForwardTab());
            Assert.Equal(paneB.Id, runtime.ActiveProjectDock?.ActivePane?.Id);
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
        }
    }

    private static Element? FindByAttribute(Element root, string name, string expected)
    {
        for (var i = 0; i < root.Attributes.Count; i++)
        {
            var kv = root.Attributes[i];
            if (string.Equals(kv.Key, name, StringComparison.Ordinal)
                && string.Equals(kv.Value, expected, StringComparison.Ordinal))
            {
                return root;
            }
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expected) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new System.Text.StringBuilder();
        Visit(root);
        return sb.ToString();

        void Visit(Element el)
        {
            if (el is TextElement textEl && !string.IsNullOrEmpty(textEl.Content))
            {
                sb.Append(textEl.Content);
            }
            else if (el.Children.Count == 0 && !string.IsNullOrEmpty(el.TextContent))
            {
                sb.Append(el.TextContent);
            }

            foreach (var child in el.Children)
            {
                Visit(child);
            }
        }
    }
}
