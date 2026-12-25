using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Fleet;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;
using Octopus.Platform;
using Xunit;
using static Octopus.App.Tests.CollabHeadlessAttachRegressionTests;

namespace Octopus.App.Tests;

/// <summary>Verifies compact live conversation embedding inside the Fleet task panel.</summary>
public sealed class FleetTaskSessionCardTests
{
    [Fact]
    public void Task_panel_embeds_compact_agent_view_and_detaches_on_close()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("en-US");
        ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Off));

        try
        {
            var host = new FakeFleetHost();
            var tabState = new AwAgentGuiTabState
            {
                AgentId = "claude",
                AgentName = "Claude Code",
                WorkingDirectory = "/tmp/octopus",
            };
            tabState.Messages.Add(new AwTimelineMessageItem
            {
                Id = "m-user",
                Kind = AwTimelineItemKind.User,
                Text = "Optimize top tab drag animation",
            });
            tabState.Messages.Add(new AwTimelineMessageItem
            {
                Id = "m-assistant",
                Kind = AwTimelineItemKind.Assistant,
                Text = "Updated drag spring styles and ran tests.",
            });

            var sent = new List<string>();
            var disposed = 0;
            host.TaskSessionViewFactory = task =>
            {
                var view = new AwAgentGuiTabView
                {
                    State = tabState,
                    IsCompactCard = true,
                    ItemId = task.Id,
                    OnSend = payload => sent.Add(payload.Text),
                };
                return new FleetTaskSessionHandle(view, () => disposed++);
            };

            using var state = new FleetWorkbenchState(
                host,
                session.Settings,
                new FleetAssetCatalog(session.Paths.DataDirectory),
                new AwHostDispatcherAdapter(session.PlatformServices.Dispatcher));
            using var mounted = session.MountNode(new AwFleetWorkbenchView { State = state }, new Size(1440, 860));
            session.PumpFrames(6);

            state.OpenTask("t-run");
            session.PumpFrames(8);

            var root = mounted.Root.RootElement;
            var detail = FindFirst(root, "data-slot", "fleet-task-detail");
            Assert.NotNull(detail);
            Assert.Equal("true", detail.GetAttribute("data-embedded"));

            var embeddedHost = FindFirst(root, "data-slot", "fleet-task-session");
            Assert.NotNull(embeddedHost);
            var tabView = FindFirst(embeddedHost, "data-slot", "agent-gui-tab-view");
            Assert.NotNull(tabView);
            Assert.Equal("true", tabView.GetAttribute("data-compact"));

            // Compact card strips IDE header, TOC, enhance button, and composer footer, while keeping the model picker.
            Assert.Null(FindFirst(embeddedHost, "data-slot", "agent-header-capsule"));
            Assert.Null(FindFirst(embeddedHost, "data-slot", "prompt-toc-float"));
            Assert.NotNull(FindFirst(embeddedHost, "data-slot", "composer-engine-capsule"));
            Assert.Null(FindFirst(embeddedHost, "data-slot", "composer-footer-metrics"));
            Assert.Null(FindFirst(embeddedHost, "data-slot", "composer-enhance-prompt-btn"));
            Assert.Null(FindFirst(root, "data-slot", "fleet-output"));
            Assert.Null(FindFirst(root, "data-slot", "fleet-follow-up"));

            // Timeline and compact composer remain mounted and interactive.
            Assert.NotNull(FindFirst(embeddedHost, "data-slot", "agent-timeline-view"));
            var composer = FindFirst(embeddedHost, "data-slot", "agent-composer-view");
            Assert.NotNull(composer);
            Assert.Equal("true", composer.GetAttribute("data-compact"));
            Assert.NotNull(FindFirst(composer, "data-slot", "composer-send-btn"));

            var openSessionBtn = FindFirst(root, "data-action", "fleet-open-session");
            Assert.NotNull(openSessionBtn);
            _ = mounted.Root.Input.Activate(openSessionBtn);
            session.PumpFrames(4);
            Assert.Contains("session t-run", host.Calls);

            // Closing the task card disposes the rented session handle cleanly.
            Assert.Equal(0, disposed);
            state.ClosePanel();
            session.PumpFrames(6);
            Assert.Equal(1, disposed);
            Assert.Empty(sent);
        }
        finally
        {
            ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Full));
            AppLangResources.SetLanguage("zh-CN");
        }
    }

    [Fact]
    public void Remote_agent_tab_view_compact_card_hides_header_and_worktree_strip()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("en-US");

        try
        {
            var remoteState = new AwRemoteAgentGuiTabState
            {
                HostName = "Mac mini",
                HasDeviceWorkspace = true,
                WorkspaceBranch = "session/claude-123",
                LifecycleState = AwRemoteLifecycleState.Connected,
            };
            remoteState.Session.AgentId = "claude";
            remoteState.Session.AgentName = "Claude Code";
            remoteState.Session.Messages.Add(new AwTimelineMessageItem
            {
                Id = "rm-1",
                Kind = AwTimelineItemKind.Assistant,
                Text = "Remote output streaming.",
            });

            using var mounted = session.MountNode(
                new AwRemoteAgentGuiTabView { State = remoteState, IsCompactCard = true },
                new Size(480, 600));
            session.PumpFrames(6);

            var root = mounted.Root.RootElement;
            Assert.Null(FindFirst(root, "data-slot", "remote-agent-header"));
            Assert.Null(FindFirst(root, "data-slot", "remote-worktree-strip"));
            Assert.NotNull(FindFirst(root, "data-slot", "agent-timeline-view"));
            var composer = FindFirst(root, "data-slot", "agent-composer-view");
            Assert.NotNull(composer);
            Assert.Equal("true", composer.GetAttribute("data-compact"));
            Assert.NotNull(FindFirst(composer, "data-slot", "composer-engine-capsule"));
            Assert.Null(FindFirst(composer, "data-slot", "composer-footer-metrics"));
        }
        finally
        {
            AppLangResources.SetLanguage("zh-CN");
        }
    }

    [Fact]
    public async Task Runtime_open_task_session_view_reuses_live_headless_session_and_skips_terminal_agents()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new CollabHeadlessAttachRegressionTests.IsolatedHostEnv();
        var agents = new RecordingAcpSessionFactory();
        agents.OnCreate = session =>
        {
            session.NextPromptHandler = (_, _, _) =>
            {
                session.Emit(new AcpTextDeltaEvent("assistant", "Live compact response.", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        env.ConfigureHost(agents, new RecordingDesktopTransportFactory());
        var fakes = AwAppHost.ConfigureOverrides!;
        AwAppHost.ConfigureOverrides = services =>
        {
            var locator = services.Last(static s => s.ServiceType == typeof(IExecutableLocator));
            var login = services.Last(static s => s.ServiceType == typeof(ILoginEnvironment));
            fakes(services);
            _ = services.Replace(login);
            _ = services.Replace(ServiceDescriptor.Singleton<IExecutableLocator>(provider =>
                new GitOnlyLocator(
                    (IExecutableLocator)(locator.ImplementationInstance
                        ?? locator.ImplementationFactory?.Invoke(provider)
                        ?? ActivatorUtilities.CreateInstance(provider, locator.ImplementationType!)),
                    new StubExecutableLocator())));
        };

        AwWorkbenchRuntime? runtime = null;
        try
        {
            runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var dir = Path.Combine(env.Root, "repo");
            _ = Directory.CreateDirectory(dir);
            var project = await runtime.AddProjectAsync(dir, "Sample", activate: true, ct);

            var dispatchError = await runtime.DispatchAsync(
                new FleetDispatch(DeviceKeys.Local, project.Id, "claude", PermissionModes.Default, "Inspect files", null, InPlace: true),
                ct);
            Assert.Null(dispatchError);

            WaitUntil(() => runtime.ReadFleet().Tasks.SingleOrDefault()?.State == FleetTaskState.Finished, ct);
            var task = Assert.Single(runtime.ReadFleet().Tasks);
            Assert.Equal(1, agents.CreateCount);

            runtime.OpenFleet();
            using (var handle = runtime.OpenTaskSessionView(task))
            {
                Assert.NotNull(handle);
                var tabView = Assert.IsType<AwAgentGuiTabView>(handle.View);
                Assert.True(tabView.IsCompactCard);
                Assert.True(tabView.State.IsHostVisible);
                // Reuses the existing headless ACP session rather than spawning a second subprocess.
                Assert.Equal(1, agents.CreateCount);
                Assert.Contains(tabView.State.Messages, static m => m.Kind == AwTimelineItemKind.Assistant && m.EffectiveSearchableText.Contains("Live compact response.", StringComparison.Ordinal));
            }

            // Disposing the rented card handle detaches the view without tearing down the warm tab entry.
            var warm = runtime.TabRegistry.Find(task.Id);
            Assert.NotNull(warm);
            Assert.False(warm.IsHostVisible);

            // Terminal-surface agents are not embedded in the GUI conversation card.
            var terminalAgent = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Terminal agent",
                Surface = AgentSurface.Terminal,
            };
            project.Items.Add(terminalAgent);
            var terminalTask = new FleetTask(terminalAgent.Id, terminalAgent.Title, terminalAgent.AgentId, DeviceKeys.Local, DeviceKeys.Local, project.Id, project.Name, FleetTaskState.Running);
            Assert.Null(runtime.OpenTaskSessionView(terminalTask));
        }
        finally
        {
            runtime?.Dispose();
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AppLangResources.SetLanguage("zh-CN");
        }
    }

    private static Element? FindFirst(Element root, string attribute, string value)
    {
        if (string.Equals(root.GetAttribute(attribute), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.ElementChildren)
        {
            if (FindFirst(child, attribute, value) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private sealed class GitOnlyLocator(IExecutableLocator real, IExecutableLocator agents) : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) =>
            (Path.GetFileNameWithoutExtension(name) == "git" ? real : agents).FindAll(name, pathVariable);
    }
}
