using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FeatureIssues528And529Tests
{
    [Fact]
    public void UnifiedModeCatalog_resolves_ask_plan_multitask_debug_and_marks_unsupported_modes()
    {
        // Agent supporting standard permissions including Plan
        var composer = new AwComposerState { ShowUnifiedModes = true };
        composer.SetSupportedPermissions(["ask", "acceptEdits", "plan", "bypass"]);
        composer.ModeChoices.Add(new AwChoiceItem("default", "Agent", IsSelected: true));
        composer.ModeChoices.Add(new AwChoiceItem("plan", "Plan"));

        var options = AwUnifiedModeCatalog.ResolveOptions(composer);
        Assert.Equal(["Ask", "Plan", "Multitask", "Debug"], options.Select(static o => o.Label));
        Assert.All(options, static o => Assert.True(o.IsSupported));

        var selectedPlan = AwUnifiedModeCatalog.TrySelectUnifiedMode(composer, AwUnifiedModeCatalog.PlanId, out var acpMode, out var perm);
        Assert.True(selectedPlan);
        Assert.Equal("plan", acpMode);
        Assert.Equal("plan", perm);
        Assert.Equal(AwUnifiedModeCatalog.PlanId, composer.SelectedUnifiedModeId);
        Assert.Equal("Plan", composer.SelectedModeLabel);

        // Agent without plan mode or plan permission -> Plan is visibly marked unsupported with a reason (#528)
        var restricted = new AwComposerState { ShowUnifiedModes = true };
        restricted.SetSupportedPermissions(["ask", "acceptEdits"]);
        var restrictedOptions = AwUnifiedModeCatalog.ResolveOptions(restricted);
        var planOption = Assert.Single(restrictedOptions, static o => o.Id == AwUnifiedModeCatalog.PlanId);
        Assert.False(planOption.IsSupported);
        Assert.False(string.IsNullOrWhiteSpace(planOption.DisabledReason));
        Assert.False(AwUnifiedModeCatalog.TrySelectUnifiedMode(restricted, AwUnifiedModeCatalog.PlanId, out _, out _));
    }

    [Fact]
    public void Composer_mode_popover_renders_unified_modes_and_single_line_custom_agents_with_hover_tooltip()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var composerState = new AwComposerState { ShowUnifiedModes = true };
        composerState.SetSupportedPermissions(["ask", "acceptEdits", "plan", "bypass"]);
        composerState.CustomAgentChoices.Add(new AwChoiceItem(
            Id: "reviewer",
            Label: "PR Reviewer",
            Description: "Strict security and style review instructions",
            IsCustomAgent: true));

        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                var trigger = FindByAttr(root, "data-slot", "composer-mode-trigger");
                Assert.NotNull(trigger);

                ClickElement(ctx.MainHost, trigger!);
                session.PumpFrames(3);

                var popover = FindByAttr(root, "data-slot", "composer-mode-popover");
                Assert.NotNull(popover);

                var unifiedChoices = FindAllByAttr(popover!, "data-slot", "composer-unified-mode-choice");
                Assert.Equal(4, unifiedChoices.Count);
                Assert.Equal(
                    [AwUnifiedModeCatalog.AskId, AwUnifiedModeCatalog.PlanId, AwUnifiedModeCatalog.MultitaskId, AwUnifiedModeCatalog.DebugId],
                    unifiedChoices.Select(static el => el.GetAttribute("data-choice-id")));

                // Custom agent row shows single-line title only; description is exposed via hover tooltip/title (#528).
                var customAgentItem = FindByAttr(popover!, "data-slot", "composer-custom-agent-item");
                Assert.NotNull(customAgentItem);
                var rowText = CollectText(customAgentItem!).Trim();
                Assert.Equal("PR Reviewer", rowText);
                Assert.DoesNotContain("Strict security", rowText);
                Assert.Equal("Strict security and style review instructions", customAgentItem!.GetAttribute("title"));
            },
            shellFactory: _ => new AwAgentComposerView { State = composerState });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void BotGroupRoom_renders_unified_mode_and_custom_agent_picker()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var group = new AwBotGroupEntry("grp-1", "Dev Squad", "All bots", ["bot-1"], "/tmp", 2);
        var customAgent = new DiscoveredCustomization(
            Kind: CustomizationKind.AgentFile,
            Name: "architect",
            DisplayName: "System Architect",
            Description: "Focus on modular architecture and design tradeoffs",
            SourcePath: "/tmp/architect.md",
            LocationRoot: "/tmp",
            Scope: SkillInstallScope.UserGlobal);

        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                var trigger = FindByAttr(root, "data-slot", "bot-group-agent-trigger");
                Assert.NotNull(trigger);

                ClickElement(ctx.MainHost, trigger!);
                session.PumpFrames(3);

                var popover = FindByAttr(root, "data-slot", "bot-group-agent-popover");
                Assert.NotNull(popover);

                var unifiedModes = FindAllByAttr(popover!, "data-slot", "bot-group-unified-mode-choice");
                Assert.Equal(4, unifiedModes.Count);

                var agentItem = FindByAttr(popover!, "data-slot", "bot-group-custom-agent-item");
                Assert.NotNull(agentItem);
                Assert.Equal("System Architect", CollectText(agentItem!).Trim());
                Assert.Equal("Focus on modular architecture and design tradeoffs", agentItem!.GetAttribute("title"));

                ClickElement(ctx.MainHost, agentItem);
                session.PumpFrames(2);
                Assert.Contains("System Architect", CollectText(FindByAttr(root, "data-slot", "bot-group-agent-trigger")!));
            },
            shellFactory: _ => new AwBotGroupRoomView
            {
                Group = group,
                CustomAgentsOverride = [customAgent],
            });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task SessionMcpToggle_updates_session_only_without_mutating_global_settings_and_keeps_disabled_visible()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        session.Settings.Update(s =>
        {
            s.Agents.McpServers.Clear();
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Name = "github",
                Command = "npx",
                Args = ["-y", "@modelcontextprotocol/server-github"],
                Enabled = true,
            });
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Name = "filesystem",
                Command = "npx",
                Args = ["-y", "@modelcontextprotocol/server-filesystem"],
                Enabled = true,
            });
        });

        var candidates = new[]
        {
            new AcpMcpServerConfig { Name = "github", Transport = "stdio", Command = "npx", Enabled = true },
            new AcpMcpServerConfig { Name = "filesystem", Transport = "stdio", Command = "npx", Enabled = true },
        };

        var capturedStartServers = new List<IReadOnlyList<string>>();
        var transportFactory = new CapturingMcpTransportFactory(capturedStartServers);
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude", WorkingDirectory = session.Paths.DataDirectory };
        await using var controller = new AwAcpSessionController(
            state,
            transportFactory,
            settings: session.Settings,
            itemId: "item-mcp-529")
        {
            CandidateMcpServersProvider = () => candidates,
        };

        // Initial start loads both MCP servers.
        _ = await controller.StartAsync(cancellationToken: ct);
        Assert.Single(capturedStartServers);
        Assert.Equal(["github", "filesystem"], capturedStartServers[0]);
        Assert.Equal(2, state.SessionMcpServers.Count);
        Assert.False(state.HasPendingSessionMcpChanges);

        // Disable `github` for this session ONLY (#529).
        var updatedAllowed = controller.SetSessionMcpServerEnabled("github", enabled: false, candidates);
        Assert.Equal(["filesystem"], updatedAllowed);
        Assert.True(state.HasPendingSessionMcpChanges);

        // Global settings MUST remain untouched (both still enabled).
        Assert.All(session.Settings.Current.Agents.McpServers, static m => Assert.True(m.Enabled));

        // Disabled server stays visible in the session list so it can be re-enabled anytime.
        var disabledRow = Assert.Single(state.SessionMcpServers, static m => m.Name == "github");
        Assert.False(disabledRow.IsEnabled);
        Assert.True(disabledRow.IsDisabled);
        Assert.True(disabledRow.IsToggleable);

        // Applying changes reconnects with only `filesystem`, clears pending flag, and keeps `github` visible as disabled.
        await controller.ApplySessionMcpChangesAsync(ct);
        Assert.Equal(2, capturedStartServers.Count);
        Assert.Equal(["filesystem"], capturedStartServers[1]);
        Assert.False(state.HasPendingSessionMcpChanges);
        var disabledAfterReconnect = Assert.Single(state.SessionMcpServers, static m => m.Name == "github");
        Assert.False(disabledAfterReconnect.IsEnabled);
        Assert.True(disabledAfterReconnect.IsDisabled);
    }

    [Fact]
    public void HeaderMcpPopover_renders_switches_disabled_state_and_pending_reconnect_banner()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            McpServerCount = 1,
            HasPendingSessionMcpChanges = true,
        };
        state.SessionMcpServers.Add(new AwSessionMcpItem("filesystem", "stdio", "loaded", IsEnabled: true, IsToggleable: true));
        state.SessionMcpServers.Add(new AwSessionMcpItem("github", "http", "disabled", Reason: "已在当前会话禁用", IsEnabled: false, IsToggleable: true));
        state.SessionMcpServers.Add(new AwSessionMcpItem("octopus-collab", "http", "loaded", IsEnabled: true, IsToggleable: false, IsBuiltIn: true));

        var toggled = new List<(string Name, bool Enabled)>();
        var appliedCount = 0;

        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                var mcpBtn = FindByAttr(root, "data-slot", "agent-header-mcp");
                Assert.NotNull(mcpBtn);

                ClickElement(ctx.MainHost, mcpBtn!);
                session.PumpFrames(3);

                var popover = FindByAttr(root, "data-slot", "agent-session-mcp-popover");
                Assert.NotNull(popover);

                var rows = FindAllByAttr(popover!, "data-slot", "agent-session-mcp-row");
                Assert.Equal(3, rows.Count);
                Assert.Contains(rows, static r => r.GetAttribute("data-mcp-name") == "github" && r.GetAttribute("data-mcp-state") == "disabled");

                // Built-in octopus-collab does not expose a toggle switch; user MCPs do.
                var toggles = FindAllByAttr(popover!, "data-slot", "agent-session-mcp-toggle");
                Assert.Equal(2, toggles.Count);

                // Pending reconnect banner is shown when session MCP changes await reconnect.
                var banner = FindByAttr(popover!, "data-slot", "agent-session-mcp-pending-banner");
                Assert.NotNull(banner);
                Assert.Contains("应用并重连", CollectText(banner!));
            },
            shellFactory: _ => new AwAgentConversationHeaderView
            {
                State = state,
                OnToggleSessionMcp = (name, enabled) => toggled.Add((name, enabled)),
                OnApplySessionMcpChanges = () => appliedCount++,
            });

        Assert.Equal(0, exitCode);
    }

    private static void ClickElement(UIHost host, Element el)
    {
        var box = el.GetBoundingRect();
        var pt = new Point(box.X + (box.Width / 2f), box.Y + (box.Height / 2f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Mouse, 1, pt,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Mouse, 1, pt,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        var window = (HeadlessWindow)host.Window;
        window.SendPointer(in down);
        window.SendPointer(in up);
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindByAttr(child, attr, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByAttr(Element root, string attr, string value)
    {
        var results = new List<Element>();
        Collect(root, attr, value, results);
        return results;

        static void Collect(Element node, string name, string expected, List<Element> output)
        {
            if (string.Equals(node.GetAttribute(name), expected, StringComparison.Ordinal))
            {
                output.Add(node);
            }

            foreach (var child in node.Children)
            {
                Collect(child, name, expected, output);
            }
        }
    }

    private static string CollectText(Element root) => root.TextContent?.Trim() ?? string.Empty;

    private sealed class CapturingMcpTransportFactory(List<IReadOnlyList<string>> capturedStarts) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) =>
            new CapturingMcpTransport(capturedStarts);
    }

    private sealed class CapturingMcpTransport(List<IReadOnlyList<string>> capturedStarts) : IAwAgentTransport
    {
        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }
        public string? SessionId { get; private set; }
        public int ProtocolVersion => 2;
        public string SourceLabel => "Fake";
        public AcpSessionModeState? Modes => null;
        public AcpSessionModelState? Models => null;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            var servers = request.McpServers ?? callbacks.McpServers ?? [];
            capturedStarts.Add([.. servers.Select(static s => s.Name)]);
            IsConnected = true;
            SessionId = request.ResumeSessionId ?? "sess-mcp-1";
            var startResult = new AcpSessionStartResult
            {
                Kind = request.ResumeSessionId is null ? "new" : "resume",
                SessionId = SessionId,
                McpAttachments =
                [
                    .. servers.Select(static s => new AcpMcpAttachmentStatus(
                        s.Name,
                        s.Transport,
                        s.Transport,
                        AcpMcpAttachmentState.Loaded)),
                ],
            };
            _ = EventReceived;
            return Task.FromResult(startResult);
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            onPromptWritten?.Invoke();
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
