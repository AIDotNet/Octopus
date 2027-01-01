using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using AwAUI.WebView;
using Octopus.Agents;
using Octopus.App.AgentLauncher;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Preview;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LauncherParityTests
{
    [Fact]
    public void LaunchPanel_switching_agents_updates_models_and_efforts_from_catalog()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);

        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "claude",
            SelectedAgentName = "Claude Code",
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
        };

        using var handle = session.MountNode(panel, new Size(460, 620));

        var claudeTexts = CollectTexts(handle.Root.RootElement);
        var claudeModelIds = CollectModelIds(handle.Root.RootElement);
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "Claude Sonnet 4.5", StringComparison.Ordinal));
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "GPT-5", StringComparison.Ordinal));
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "Gemini 2.5 Pro", StringComparison.Ordinal));

        var claudeModels = catalog.Find("claude")?.Capabilities.Model?.Options;
        Assert.NotNull(claudeModels);
        Assert.NotEmpty(claudeModels!);
        Assert.Contains(claudeModelIds, id => string.Equals(id, claudeModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(claudeTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));

        // Switch agent to Codex CLI — models must dynamically change to Codex models, not stay stuck on Claude.
        panel.SelectedAgentId = "codex";
        panel.SelectedAgentName = "Codex CLI";
        session.PumpFrames(2);

        var codexTexts = CollectTexts(handle.Root.RootElement);
        var codexModelIds = CollectModelIds(handle.Root.RootElement);
        var codexModels = catalog.Find("codex")?.Capabilities.Model?.Options;
        Assert.NotNull(codexModels);
        Assert.NotEmpty(codexModels!);
        Assert.Contains(codexModelIds, id => string.Equals(id, codexModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(codexTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));
        Assert.DoesNotContain(codexModelIds, id => string.Equals(id, claudeModels[0].Id, StringComparison.OrdinalIgnoreCase));

        // Switch agent to Antigravity CLI — models must update again to Antigravity catalog models.
        panel.SelectedAgentId = "agy";
        panel.SelectedAgentName = "Antigravity CLI";
        session.PumpFrames(2);

        var agyTexts = CollectTexts(handle.Root.RootElement);
        var agyModelIds = CollectModelIds(handle.Root.RootElement);
        var agyModels = catalog.Find("agy")?.Capabilities.Model?.Options;
        Assert.NotNull(agyModels);
        Assert.NotEmpty(agyModels!);
        Assert.Contains(agyModelIds, id => string.Equals(id, agyModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(agyTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));
        Assert.DoesNotContain(agyModelIds, id => string.Equals(id, codexModels[0].Id, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LaunchPanel_emits_launch_spec_for_selected_agent()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);

        AwAgentLaunchSpec? emitted = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "codex",
            SelectedAgentName = "Codex CLI",
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            OnLaunchSpecRequested = spec => emitted = spec,
        };

        using var handle = session.MountNode(panel, new Size(460, 640));

        // Pick an explicit Codex catalog model row before launching.
        var modelRow = FindFirstNonEmptyModelRow(handle.Root.RootElement);
        Assert.NotNull(modelRow);
        var expectedModelId = modelRow!.GetAttribute("data-model-id");
        Assert.False(string.IsNullOrWhiteSpace(expectedModelId));
        ClickElement(handle, modelRow);

        var launchBtn = FindLaunchGuiButton(handle.Root.RootElement);
        Assert.NotNull(launchBtn);
        ClickElement(handle, launchBtn!);

        Assert.NotNull(emitted);
        Assert.Equal("codex", emitted!.AgentId);
        Assert.Equal(AgentSurface.Gui, emitted.Surface);
        Assert.Equal(expectedModelId, emitted.ModelId);
    }

    [Fact]
    public void LaunchPanel_renders_provider_tag_filter_chips_and_filters_models_on_click()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var providerStore = new StubProviderStore(
            new ModelProviderRecord
            {
                Id = "openrouter-agg",
                Name = "OpenRouter",
                Protocol = ProviderProtocol.Anthropic,
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "anthropic/claude-sonnet-4", DisplayName = "Claude Sonnet 4", Enabled = true },
                    new ManagedModelSpec { Id = "openai/gpt-5", DisplayName = "GPT-5", Enabled = true },
                    new ManagedModelSpec { Id = "google/gemini-2.5-pro", DisplayName = "Gemini 2.5 Pro", Enabled = true },
                ],
            });

        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "claude",
            SelectedAgentName = "Claude Code",
            AgentCatalog = catalog,
            ProviderStore = providerStore,
            SettingsStore = session.Settings,
        };

        using var handle = session.MountNode(panel, new Size(460, 720));

        // Switch backend to the multi-vendor managed provider.
        panel.SelectBackend(AgentBackendRefs.Provider("openrouter-agg"));
        session.PumpFrames(2);

        Assert.True(panel.HasModelProviderTags);
        var chips = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-tag-chip");
        Assert.True(chips.Count >= 4, $"Expected All + 3 vendor chips, got {chips.Count}.");

        // Grouped headers should render when All is active.
        var headers = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-model-group-header");
        Assert.NotEmpty(headers);

        // Click the OpenAI tag chip and verify only OpenAI models remain visible.
        var openAiChip = chips.FirstOrDefault(c => string.Equals(c.GetAttribute("data-tag"), "OpenAI", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(openAiChip);
        ClickElement(handle, openAiChip!);

        var filteredModelIds = CollectModelIds(handle.Root.RootElement);
        Assert.Contains("openai/gpt-5", filteredModelIds, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("anthropic/claude-sonnet-4", filteredModelIds, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("google/gemini-2.5-pro", filteredModelIds, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void LaunchPanel_uses_localized_default_backend_and_permission_labels()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var originalLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage("zh-CN");

            var panel = new AwAgentLaunchPanel
            {
                SelectedAgentId = "claude",
                SelectedAgentName = "Claude Code",
                AgentCatalog = catalog,
                SettingsStore = session.Settings,
            };

            using var handle = session.MountNode(panel, new Size(460, 660));
            var texts = CollectTexts(handle.Root.RootElement);

            // Never show raw unlocalized strings "Default Subscription Account" or "Ask".
            Assert.DoesNotContain(texts, static t => t.Contains("Default Subscription Account", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(texts, static t => string.Equals(t, "Ask", StringComparison.Ordinal));
            Assert.DoesNotContain(panel.CurrentBackendOptions, static o => o.Label.Contains("Default Subscription Account", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(panel.CurrentPermissionOptions, static o => string.Equals(o.Label, "Ask", StringComparison.Ordinal));

            var expectedDefaultAccount = AppLangResources.Get(AppLangResourceKind.AccountDefaultName);
            var expectedDefaultPerm = AppLangResources.Get(AppLangResourceKind.PermissionDefault);
            Assert.Contains(panel.CurrentBackendOptions, o => string.Equals(o.Label, expectedDefaultAccount, StringComparison.Ordinal));
            Assert.Equal(expectedDefaultPerm, panel.CurrentSelectedPermissionLabel);
            Assert.Contains(texts, t => t.Contains(expectedDefaultPerm, StringComparison.Ordinal));
        }
        finally
        {
            AppLangResources.TrySetLanguage(originalLang);
        }
    }

    [Fact]
    public void LaunchPanel_renders_collapsible_mcp_drawer_and_emits_enabled_mcp_server_ids()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var mcpServers = new List<McpServerRecord>
        {
            new()
            {
                Id = "mcp-fs",
                Name = "filesystem",
                Transport = McpTransportKinds.Stdio,
                Command = "npx",
                Args = ["-y", "@modelcontextprotocol/server-filesystem", "."],
                Enabled = true,
            },
            new()
            {
                Id = "mcp-docs",
                Name = "company-docs",
                Transport = McpTransportKinds.Http,
                Url = "https://mcp.example.com/docs",
                Enabled = false,
            },
        };

        AwAgentLaunchSpec? emitted = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "claude",
            SelectedAgentName = "Claude Code",
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            AvailableMcpServers = mcpServers,
            OnLaunchSpecRequested = spec => emitted = spec,
        };

        using var handle = session.MountNode(panel, new Size(460, 760));

        Assert.True(panel.HasMcpOptions);
        var trigger = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-mcp-trigger");
        Assert.NotNull(trigger);
        Assert.False(panel.IsMcpDrawerExpanded);

        // Expand the collapsible MCP drawer via click.
        ClickElement(handle, trigger!);
        Assert.True(panel.IsMcpDrawerExpanded);
        session.PumpFrames(4);

        var mcpRows = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-mcp-row");
        Assert.Equal(2, mcpRows.Count);

        // Enable the initially-disabled HTTP server for this session.
        var docsRow = mcpRows.FirstOrDefault(r => string.Equals(r.GetAttribute("data-mcp-id"), "mcp-docs", StringComparison.Ordinal));
        Assert.NotNull(docsRow);
        panel.SetMcpChoice("company-docs", isSelected: true);
        session.PumpFrames(2);

        var launchBtn = FindLaunchGuiButton(handle.Root.RootElement);
        Assert.NotNull(launchBtn);
        ClickElement(handle, launchBtn!);

        Assert.NotNull(emitted);
        Assert.NotNull(emitted!.EnabledMcpServerIds);
        Assert.Contains("mcp-fs", emitted.EnabledMcpServerIds!, StringComparer.Ordinal);
        Assert.Contains("mcp-docs", emitted.EnabledMcpServerIds!, StringComparer.Ordinal);
    }

    [Fact]
    public void LauncherMenuView_invokes_OnExpandedChanged_when_expanding_and_collapsing_sub_panel()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var events = new List<bool>();

        var menu = new AwLauncherMenuView
        {
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            OnExpandedChanged = expanded => events.Add(expanded),
        };

        using var handle = session.MountNode(menu, new Size(640, 620));

        // Expand the first agent via its chevron button.
        var expandChevron = FindByAttr(handle.Root.RootElement, "data-action", "launcher-expand-agent");
        Assert.NotNull(expandChevron);
        ClickElement(handle, expandChevron!);

        Assert.NotEmpty(menu.CurrentExpandedAgentId);
        Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel"));
        Assert.Equal([true], events);

        // Clicking the same chevron again collapses the sub-panel and fires OnExpandedChanged(false).
        expandChevron = FindByAttr(handle.Root.RootElement, "data-action", "launcher-expand-agent");
        Assert.NotNull(expandChevron);
        ClickElement(handle, expandChevron!);

        Assert.Equal(string.Empty, menu.CurrentExpandedAgentId);
        Assert.Null(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel"));
        Assert.Equal([true, false], events);
    }

    [Theory]
    [InlineData(300, 13)]
    [InlineData(300, 18)]
    [InlineData(470, 24)]
    public void EmptyProjectView_keeps_all_actions_inside_a_narrow_pane(int width, int fontSize)
    {
        using var session = AwTestApp.Fresh();
        session.ThemeService.SetFontSize(fontSize);
        var terminalOpened = false;
        var fileOpened = false;
        var view = new AwEmptyProjectView
        {
            OnNewTerminal = () => terminalOpened = true,
            OnOpenFile = () => fileOpened = true,
            OnStarOnGitHub = static () => { },
        };

        using var handle = session.MountNode(view, new Size(width, 480));
        var root = handle.Root.RootElement;
        var previousBottom = 0f;
        foreach (var action in new[] { "empty-new-terminal", "empty-new-agent", "empty-open-file", "empty-star-github" })
        {
            var button = Assert.IsType<ButtonElement>(FindByAttr(root, "data-action", action));
            var bounds = button.BoundingRect;
            Assert.InRange(bounds.Left, 0, width);
            Assert.InRange(bounds.Right, bounds.Left + 1, width);
            Assert.InRange(bounds.Top, previousBottom, 480);
            Assert.InRange(bounds.Bottom, bounds.Top + 1, 480);
            previousBottom = bounds.Bottom;
            ClickElement(handle, button);
        }

        Assert.True(terminalOpened);
        Assert.True(fileOpened);
    }

    [Theory]
    [InlineData(ArcMotionLevel.Full, false, true)]
    [InlineData(ArcMotionLevel.Full, true, false)]
    [InlineData(ArcMotionLevel.Reduced, false, false)]
    [InlineData(ArcMotionLevel.Off, false, false)]
    public void EmptyProjectView_hover_plays_once_per_entry_when_motion_is_allowed(ArcMotionLevel motion, bool systemReduced, bool animate)
    {
        using var session = AwTestApp.Fresh();
        session.Platform.ReducedMotionPreference.PrefersReducedMotion = systemReduced;
        var clock = new ManualUIClock();
        var opened = false;
        var starts = new List<string>();
        var ends = new List<string>();
        var view = new Div
        {
            Style = "width:100%;height:100%;",
            OnAnimationStart = e => starts.Add(e.AnimationName),
            OnAnimationEnd = e => ends.Add(e.AnimationName),
            Children = [new AwEmptyProjectView { OnOpenFile = static () => { }, OnStarOnGitHub = () => opened = true }],
        };
        using var handle = session.MountNode(view, new Size(640, 420), host =>
        {
            host.Root.Clock = clock;
            ArcThemeManager.ApplyToRoot(host.Root, ArcThemeManager.Current with { MotionLevel = motion });
        });

        var root = handle.Root.RootElement;
        var entries = 0;
        foreach (var action in new[] { "empty-star-github", "empty-new-terminal", "empty-new-agent", "empty-open-file", "empty-star-github" })
        {
            var button = Assert.IsType<ButtonElement>(FindByAttr(root, "data-action", action));
            var bounds = button.BoundingRect;
            entries++;
            MovePointer(handle, bounds.Center, entries * 1000);
            Assert.Equal(animate ? entries : 0, starts.Count(name => name == "octopus-empty-glint"));
            Assert.Equal(animate ? entries - 1 : 0, ends.Count(name => name == "octopus-empty-glint"));
            clock.Advance(TimeSpan.FromSeconds(1));
            session.PumpFrames();
            Assert.Equal(animate ? entries : 0, ends.Count(name => name == "octopus-empty-glint"));
            Assert.Equal(bounds, button.BoundingRect);
        }

        Assert.False(opened);
        ClickElement(handle, Assert.IsType<ButtonElement>(FindByAttr(root, "data-action", "empty-star-github")));
        Assert.True(opened);
    }

    [Fact]
    public void EmptyProjectView_new_agent_tile_invokes_anchored_launcher_callback()
    {
        using var session = AwTestApp.Fresh();
        var fallbackCalls = 0;
        var anchoredCalls = new List<(double X, double Y)>();

        var view = new AwEmptyProjectView
        {
            OnNewAgent = () => fallbackCalls++,
            OnNewAgentAnchored = (x, y) => anchoredCalls.Add((x, y)),
        };

        using var handle = session.MountNode(view, new Size(800, 600));

        var agentTile = FindByAttr(handle.Root.RootElement, "data-action", "empty-new-agent");
        Assert.NotNull(agentTile);
        var rect = agentTile!.BoundingRect;
        ClickElement(handle, agentTile);

        Assert.Equal(0, fallbackCalls);
        var anchor = Assert.Single(anchoredCalls);
        Assert.Equal(rect.Left, anchor.X, 1);
        Assert.Equal(rect.Bottom + 6.0, anchor.Y, 1);
    }

    [Fact]
    public void LauncherMenuView_shows_empty_scanning_and_remote_states_when_agents_empty()
    {
        using var session = AwTestApp.Fresh();
        var onboardingClicks = 0;

        // Explicit empty list must show NoAgents state instead of hallucinating fallback agents.
        var emptyMenu = new AwLauncherMenuView
        {
            Agents = [],
            CanOpenOnboarding = true,
            OnOpenOnboarding = () => onboardingClicks++,
        };
        using (var handle = session.MountNode(emptyMenu, new Size(420, 520)))
        {
            Assert.Empty(FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-agent-row"));
            Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-no-agents"));
            var onboardingBtn = FindByAttr(handle.Root.RootElement, "data-action", "launcher-open-onboarding");
            Assert.NotNull(onboardingBtn);
            ClickElement(handle, onboardingBtn!);
            Assert.Equal(1, onboardingClicks);
        }

        // Scanning state replaces NoAgents.
        var scanningMenu = new AwLauncherMenuView
        {
            Agents = [],
            IsScanning = true,
        };
        using (var handle = session.MountNode(scanningMenu, new Size(420, 520)))
        {
            Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-scanning"));
            Assert.Null(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-no-agents"));
        }

        // SSH-remote note replaces both Scanning and NoAgents.
        var remoteMenu = new AwLauncherMenuView
        {
            Agents = [],
            IsScanning = true,
            ShowRemoteNote = true,
        };
        using (var handle = session.MountNode(remoteMenu, new Size(420, 520)))
        {
            Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-remote-note"));
            Assert.Null(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-scanning"));
        }
    }

    [Fact]
    public void LauncherMenuView_applies_panel_on_left_class_and_attribute()
    {
        using var session = AwTestApp.Fresh();
        var menu = new AwLauncherMenuView
        {
            Agents = [new AwLauncherAgentItem("claude", "Claude Code", SupportsAcp: true, IsDefault: true)],
            PanelOnLeft = true,
        };

        using var handle = session.MountNode(menu, new Size(420, 520));
        var root = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-menu-view");
        Assert.NotNull(root);
        Assert.Equal("true", root!.GetAttribute("data-panel-on-left"));
        Assert.Contains("panel-left", root.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LauncherMenuView_opens_upward_keeps_first_level_rows_fixed_when_sub_panel_expands(bool panelOnLeft)
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);

        var menu = new AwLauncherMenuView
        {
            Agents =
            [
                new AwLauncherAgentItem("claude", "Claude Code", SupportsAcp: true, IsDefault: true),
                new AwLauncherAgentItem("codex", "Codex CLI", SupportsAcp: true),
            ],
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            PanelOnLeft = panelOnLeft,
            OpensUpward = true,
            SubPanelMaxHeight = 520,
        };

        var anchorStyle = panelOnLeft
            ? "position: absolute; bottom: 220px; right: 120px;"
            : "position: absolute; bottom: 220px; left: 120px;";
        var host = new Div
        {
            Style = "position: relative; width: 100%; height: 100%;",
            Children =
            [
                new Div
                {
                    Style = anchorStyle,
                    Children = [menu],
                },
            ],
        };

        using var handle = session.MountNode(host, new Size(1000, 820));
        var menuEl = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-menu-view");
        Assert.NotNull(menuEl);
        Assert.Equal("true", menuEl!.GetAttribute("data-opens-upward"));
        Assert.Contains("opens-upward", menuEl.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);

        var claudeRowBefore = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-agent-row")
            .FirstOrDefault(r => string.Equals(r.GetAttribute("data-agent-id"), "claude", StringComparison.Ordinal));
        Assert.NotNull(claudeRowBefore);
        var firstLevelBefore = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-first-level");
        Assert.NotNull(firstLevelBefore);
        var collapsedPopoverRect = menuEl.BoundingRect;
        var firstRectBefore = firstLevelBefore!.BoundingRect;
        var rowRectBefore = claudeRowBefore!.BoundingRect;

        var hoverPoint = new Point(
            (float)(rowRectBefore.X + (rowRectBefore.Width * 0.5)),
            (float)(rowRectBefore.Y + (rowRectBefore.Height * 0.5)));
        MovePointer(handle, hoverPoint, timestampMs: 10);

        Assert.Equal("claude", menu.CurrentExpandedAgentId);
        var subPanel = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel");
        Assert.NotNull(subPanel);
        Assert.Equal(panelOnLeft ? "left" : "right", subPanel!.GetAttribute("data-side"));

        var expandedPopoverRect = menuEl.BoundingRect;
        Assert.True(
            expandedPopoverRect.Height > collapsedPopoverRect.Height + 20.0,
            $"Expected expanded sub-panel to grow popover height (collapsed={collapsedPopoverRect.Height:0.##}, expanded={expandedPopoverRect.Height:0.##}).");

        // The first-level card must keep its compact natural height instead of stretching to match the taller sub-panel.
        var firstLevelAfter = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-first-level");
        Assert.NotNull(firstLevelAfter);
        var firstRectAfter = firstLevelAfter!.BoundingRect;
        var subRect = subPanel.BoundingRect;
        Assert.Equal(firstRectBefore.Height, firstRectAfter.Height, 1);
        Assert.Equal(firstRectBefore.Top, firstRectAfter.Top, 1);
        Assert.Equal(firstRectBefore.Bottom, firstRectAfter.Bottom, 1);
        Assert.True(
            subRect.Height > firstRectAfter.Height + 20.0,
            $"Expected sub-panel to be taller than compact first-level card (first={firstRectAfter.Height:0.##}, sub={subRect.Height:0.##}).");
        if (panelOnLeft)
        {
            Assert.True(
                subRect.Right <= firstRectAfter.Left - 5.0,
                $"Expected detached sub-panel to the left of first-level card (subRight={subRect.Right:0.##}, firstLeft={firstRectAfter.Left:0.##}).");
        }
        else
        {
            Assert.True(
                subRect.Left >= firstRectAfter.Right + 5.0,
                $"Expected detached sub-panel to the right of first-level card (firstRight={firstRectAfter.Right:0.##}, subLeft={subRect.Left:0.##}).");
        }

        var claudeRowAfter = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-agent-row")
            .FirstOrDefault(r => string.Equals(r.GetAttribute("data-agent-id"), "claude", StringComparison.Ordinal));
        Assert.NotNull(claudeRowAfter);
        var rowRectAfter = claudeRowAfter!.BoundingRect;

        Assert.Equal(rowRectBefore.Top, rowRectAfter.Top, 1);
        Assert.Equal(rowRectBefore.Bottom, rowRectAfter.Bottom, 1);
        Assert.Equal(rowRectBefore.Left, rowRectAfter.Left, 1);
        Assert.Equal(rowRectBefore.Right, rowRectAfter.Right, 1);

        // Moving the pointer slightly at the same row coordinates must keep the sub-panel open (no collapse/flicker).
        MovePointer(handle, new Point(hoverPoint.X + 1f, hoverPoint.Y), timestampMs: 20);
        Assert.Equal("claude", menu.CurrentExpandedAgentId);
        Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel"));
    }

    [Fact]
    public void LauncherMenuView_empty_space_above_compact_first_card_passes_clicks_to_scrim()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var scrimClicks = 0;

        var menu = new AwLauncherMenuView
        {
            Agents =
            [
                new AwLauncherAgentItem("claude", "Claude Code", SupportsAcp: true, IsDefault: true),
                new AwLauncherAgentItem("codex", "Codex CLI", SupportsAcp: true),
            ],
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            OpensUpward = true,
            SubPanelMaxHeight = 520,
        };

        var host = new Div
        {
            Style = "position: relative; width: 100%; height: 100%;",
            Children =
            [
                new Div
                {
                    Style = "position: absolute; inset: 0; z-index: 47;",
                    OnPointerDown = _ => scrimClicks++,
                },
                new AwArcPopupSurface
                {
                    Present = true,
                    Side = "top",
                    Origin = "bottom left",
                    Style = "position: absolute; bottom: 220px; left: 120px; z-index: 48; pointer-events: none;",
                    Slot = "octopus-launcher-popover",
                    Children = [menu],
                },
            ],
        };

        using var handle = session.MountNode(host, new Size(1000, 820));
        var claudeRow = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-agent-row").FirstOrDefault();
        Assert.NotNull(claudeRow);
        var rowRect = claudeRow!.BoundingRect;
        MovePointer(handle, new Point((float)(rowRect.X + (rowRect.Width * 0.5)), (float)(rowRect.Y + (rowRect.Height * 0.5))), timestampMs: 10);

        var firstCard = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-first-level");
        var subPanel = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel");
        Assert.NotNull(firstCard);
        Assert.NotNull(subPanel);

        var firstRect = firstCard!.BoundingRect;
        var subRect = subPanel!.BoundingRect;
        Assert.True(
            firstRect.Top > subRect.Top + 20.0,
            $"Expected empty space above compact first-level card (firstTop={firstRect.Top:0.##}, subTop={subRect.Top:0.##}).");

        // Clicking inside the detached sub-panel must NOT hit the scrim.
        ClickPoint(handle, new Point((float)(subRect.X + 20.0), (float)(subRect.Y + 20.0)), timestampMs: 20);
        Assert.Equal(0, scrimClicks);

        // Clicking in the empty space above the first-level card must pass through to the scrim.
        var emptyAboveFirst = new Point(
            (float)(firstRect.X + (firstRect.Width * 0.5)),
            (float)(subRect.Top + ((firstRect.Top - subRect.Top) * 0.5)));
        ClickPoint(handle, emptyAboveFirst, timestampMs: 40);
        Assert.Equal(1, scrimClicks);
    }

    [Fact]
    public void LauncherMenuView_portaled_empty_space_above_compact_first_card_passes_clicks_to_portal_scrim_506()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var scrimClicks = 0;

        var menu = new AwLauncherMenuView
        {
            Agents =
            [
                new AwLauncherAgentItem("claude", "Claude Code", SupportsAcp: true, IsDefault: true),
                new AwLauncherAgentItem("codex", "Codex CLI", SupportsAcp: true),
            ],
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            OpensUpward = true,
            SubPanelMaxHeight = 520,
        };

        var host = new Div
        {
            Style = "position: relative; width: 100%; height: 100%;",
            Children =
            [
                new Portal
                {
                    ZOrder = 47,
                    Children =
                    [
                        new Div
                        {
                            Style = "position: absolute; inset: 0; z-index: 47;",
                            OnPointerDown = _ => scrimClicks++,
                        },
                    ],
                },
                new AwArcPopupSurface
                {
                    Present = true,
                    UsePortal = true,
                    PortalZOrder = 48,
                    Side = "top",
                    Origin = "bottom left",
                    Style = "position: absolute; bottom: 220px; left: 120px; z-index: 48; pointer-events: none;",
                    Slot = "octopus-launcher-popover",
                    Children = [menu],
                },
            ],
        };

        using var handle = session.MountNode(host, new Size(1000, 820));
        var popover = FindByAttr(handle.Root.RootElement, "data-slot", "octopus-launcher-popover");
        Assert.NotNull(popover);
        Assert.NotNull(handle.Root.Overlay.LayerOf(popover));

        var claudeRow = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-agent-row").FirstOrDefault();
        Assert.NotNull(claudeRow);
        var rowRect = claudeRow!.BoundingRect;
        MovePointer(handle, new Point((float)(rowRect.X + (rowRect.Width * 0.5)), (float)(rowRect.Y + (rowRect.Height * 0.5))), timestampMs: 10);

        var firstCard = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-first-level");
        var subPanel = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel");
        Assert.NotNull(firstCard);
        Assert.NotNull(subPanel);

        var firstRect = firstCard!.BoundingRect;
        var subRect = subPanel!.BoundingRect;
        ClickPoint(handle, new Point((float)(subRect.X + 20.0), (float)(subRect.Y + 20.0)), timestampMs: 20);
        Assert.Equal(0, scrimClicks);

        var emptyAboveFirst = new Point(
            (float)(firstRect.X + (firstRect.Width * 0.5)),
            (float)(subRect.Top + ((firstRect.Top - subRect.Top) * 0.5)));
        ClickPoint(handle, emptyAboveFirst, timestampMs: 40);
        Assert.Equal(1, scrimClicks);
    }

    [Fact]
    public void LauncherMenuView_opens_downward_keeps_first_level_card_compact_with_detached_sub_panel()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);

        var menu = new AwLauncherMenuView
        {
            Agents =
            [
                new AwLauncherAgentItem("claude", "Claude Code", SupportsAcp: true, IsDefault: true),
                new AwLauncherAgentItem("codex", "Codex CLI", SupportsAcp: true),
            ],
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            PanelOnLeft = false,
            OpensUpward = false,
            SubPanelMaxHeight = 520,
        };

        var host = new Div
        {
            Style = "position: relative; width: 100%; height: 100%;",
            Children =
            [
                new Div
                {
                    Style = "position: absolute; top: 40px; left: 120px;",
                    Children = [menu],
                },
            ],
        };

        using var handle = session.MountNode(host, new Size(1000, 820));
        var firstBefore = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-first-level");
        Assert.NotNull(firstBefore);
        var firstRectBefore = firstBefore!.BoundingRect;

        var claudeRow = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-agent-row")
            .FirstOrDefault(r => string.Equals(r.GetAttribute("data-agent-id"), "claude", StringComparison.Ordinal));
        Assert.NotNull(claudeRow);
        var rowRect = claudeRow!.BoundingRect;
        MovePointer(handle, new Point((float)(rowRect.X + (rowRect.Width * 0.5)), (float)(rowRect.Y + (rowRect.Height * 0.5))), timestampMs: 10);

        var firstAfter = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-first-level");
        var subPanel = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel");
        Assert.NotNull(firstAfter);
        Assert.NotNull(subPanel);

        var firstRectAfter = firstAfter!.BoundingRect;
        var subRect = subPanel!.BoundingRect;

        Assert.Equal(firstRectBefore.Height, firstRectAfter.Height, 1);
        Assert.Equal(firstRectBefore.Top, firstRectAfter.Top, 1);
        Assert.Equal(firstRectAfter.Top, subRect.Top, 1);
        Assert.True(subRect.Height > firstRectAfter.Height + 20.0);
        Assert.True(subRect.Left >= firstRectAfter.Right + 5.0);
    }

    [Fact]
    public void Shell_empty_project_launcher_opens_upward_from_bottom_anchor()
    {
        using var session = AwTestApp.Fresh();
        var sidebar = new AwSidebarState();
        sidebar.SetDevices(
        [
            new AwDeviceEntry("local", "Local", "This machine", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
        ], activeDeviceId: "local");
        sidebar.SetProjects(
        [
            new AwProjectChipItem("proj-empty", "Demo", "/tmp/demo", "local", "#4F46E5"),
        ]);

        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
            SidebarState = sidebar,
        };

        using var handle = session.MountNode(shell, new Size(1280, 800));
        var newAgentTile = FindByAttr(handle.Root.RootElement, "data-action", "empty-new-agent");
        Assert.NotNull(newAgentTile);
        ClickElement(handle, newAgentTile!);

        var popoverSurface = FindByAttr(handle.Root.RootElement, "data-slot", "octopus-launcher-popover");
        Assert.NotNull(popoverSurface);
        Assert.Equal("top", popoverSurface!.GetAttribute("data-side"));
        var popoverStyle = popoverSurface.GetAttribute("style") ?? string.Empty;
        Assert.Contains("bottom:", popoverStyle, StringComparison.Ordinal);
        Assert.Contains("pointer-events: none", popoverStyle, StringComparison.Ordinal);

        var menuEl = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-menu-view");
        Assert.NotNull(menuEl);
        Assert.Equal("true", menuEl!.GetAttribute("data-opens-upward"));
        Assert.Contains("opens-upward", menuEl.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(handle.Root.Overlay.LayerOf(popoverSurface));
    }

    [Fact]
    public void Shell_launcher_popover_and_dock_popups_mount_in_OverlayRoot_and_freeze_WebView_506()
    {
        using var session = AwTestApp.Fresh();
        var webBackend = new HeadlessWebViewBackend();
        using var previewState = new AwWebPreviewTabState(
            initialUrl: "https://octoterm.si/docs",
            backend: webBackend);
        var previewView = new AwWebPreviewTabView { State = previewState };

        var project = new Project { Id = "proj-web", Name = "Demo", Path = "/tmp/demo" };
        var item = new ProjectItem { Id = "web-1", Kind = ProjectItemKind.WebPreview, Title = "Web Preview", PreviewUrl = "https://octoterm.si/docs" };
        project.Items.Add(item);

        var registry = new AwTabContentRegistry((_, i) => new AwTabContentHandle(i.Id, i.Kind, previewView));
        using var dock = new AwProjectDockController(project, registry);
        dock.OpenItem(item, activate: true);

        var sidebar = new AwSidebarState();
        sidebar.SetDevices(
        [
            new AwDeviceEntry("local", "Local", "This machine", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
        ], activeDeviceId: "local");
        sidebar.SetProjects(
        [
            new AwProjectChipItem("proj-web", "Demo", "/tmp/demo", "local", "#4F46E5"),
        ]);

        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
            SidebarState = sidebar,
            ProjectDock = dock,
        };

        using var handle = session.MountNode(shell, new Size(1280, 800));
        session.PumpFrames(4);

        Assert.False(previewState.Controller.IsAutoFrozenByOverlay);
        Assert.Empty(handle.Root.Overlay.Layers);

        // 1. Clicking '+' in the session tab bar mounts launcher scrim + popover in OverlayRoot and auto-freezes WebView.
        var addTabBtn = FindByAttr(handle.Root.RootElement, "data-action", "topbar-new-tab");
        Assert.NotNull(addTabBtn);
        ClickElement(handle, addTabBtn!);
        session.PumpFrames(3);

        var launcherPopover = FindByAttr(handle.Root.RootElement, "data-slot", "octopus-launcher-popover");
        Assert.NotNull(launcherPopover);
        Assert.NotNull(handle.Root.Overlay.LayerOf(launcherPopover));
        Assert.True(handle.Root.Overlay.Layers.Count >= 2, "Expected both launcher scrim and launcher popover layers in OverlayRoot.");
        Assert.True(previewState.Controller.IsAutoFrozenByOverlay);

        // Clicking outside on the portaled scrim over the WebView area dismisses the launcher and unfreezes WebView.
        ClickPoint(handle, new Point(1180f, 700f), timestampMs: 80);
        session.PumpFrames(4);
        Assert.Null(FindByAttr(handle.Root.RootElement, "data-slot", "octopus-launcher-popover"));
        Assert.False(previewState.Controller.IsAutoFrozenByOverlay);

        // 2. Opening dock strip overflow menu mounts it + its scrim in OverlayRoot and auto-freezes WebView.
        var groupMenuBtn = FindByAttr(handle.Root.RootElement, "data-action", "dock-group-menu");
        Assert.NotNull(groupMenuBtn);
        ClickElement(handle, groupMenuBtn!);
        session.PumpFrames(3);

        var overflowMenu = FindByAttr(handle.Root.RootElement, "data-slot", "dock-group-overflow-menu");
        var dockScrim = FindByAttr(handle.Root.RootElement, "data-slot", "dock-popover-scrim");
        Assert.NotNull(overflowMenu);
        Assert.NotNull(dockScrim);
        Assert.NotNull(handle.Root.Overlay.LayerOf(overflowMenu));
        Assert.NotNull(handle.Root.Overlay.LayerOf(dockScrim));
        Assert.True(previewState.Controller.IsAutoFrozenByOverlay);

        // Clicking outside dismisses the dock overflow menu and unfreezes WebView.
        ClickPoint(handle, new Point(600f, 600f), timestampMs: 140);
        session.PumpFrames(4);
        Assert.Null(FindByAttr(handle.Root.RootElement, "data-slot", "dock-group-overflow-menu"));
        Assert.False(previewState.Controller.IsAutoFrozenByOverlay);
    }

    [Fact]
    public void LandingViews_render_and_invoke_star_and_onboarding_buttons()
    {
        using var session = AwTestApp.Fresh();
        var starCount = 0;
        var onboardingCount = 0;

        var noProj = new AwNoProjectView
        {
            OnNewProject = static () => { },
            OnOpenOnboarding = () => onboardingCount++,
            OnStarOnGitHub = () => starCount++,
        };
        using (var handle = session.MountNode(noProj, new Size(800, 600)))
        {
            var onboardingBtn = FindByAttr(handle.Root.RootElement, "data-action", "welcome-open-onboarding");
            var starBtn = FindByAttr(handle.Root.RootElement, "data-action", "welcome-star-github");
            Assert.NotNull(onboardingBtn);
            Assert.NotNull(starBtn);
            ClickElement(handle, onboardingBtn!);
            ClickElement(handle, starBtn!);
        }

        var emptyProj = new AwEmptyProjectView
        {
            OnStarOnGitHub = () => starCount++,
        };
        using (var handle = session.MountNode(emptyProj, new Size(800, 600)))
        {
            var starBtn = FindByAttr(handle.Root.RootElement, "data-action", "empty-star-github");
            Assert.NotNull(starBtn);
            ClickElement(handle, starBtn!);
        }

        Assert.Equal(1, onboardingCount);
        Assert.Equal(2, starCount);
    }

    [Fact]
    public void ItemRowView_toggles_spawned_children_via_pill()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwSidebarState();
        state.SetProjectSessions("proj-1",
        [
            new AwSessionRowItem("parent-1", "proj-1", "Main", ProjectItemKind.Agent),
            new AwSessionRowItem("child-1", "proj-1", "Worker", ProjectItemKind.Agent, Activity: AwSessionActivity.Waiting, ParentId: "parent-1"),
        ]);

        using (var handle = session.MountNode(BuildRow(), new Size(320, 200)))
        {
            // Expanded by default, as in the Avalonia sidebar.
            Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-session-row", "child-1"));
            var toggle = FindByAttr(handle.Root.RootElement, "data-slot", "session-subagents-toggle");
            Assert.NotNull(toggle);
            Assert.Equal("true", toggle!.GetAttribute("aria-expanded"));
            ClickElement(handle, toggle);
        }

        using (var handle = session.MountNode(BuildRow(), new Size(320, 200)))
        {
            Assert.Null(FindByAttr(handle.Root.RootElement, "data-session-row", "child-1"));
            var toggle = FindByAttr(handle.Root.RootElement, "data-slot", "session-subagents-toggle");
            Assert.Equal("false", toggle!.GetAttribute("aria-expanded"));
        }

        AwItemRowView BuildRow() => new() { Item = Assert.Single(state.GetFilteredSessions("proj-1")), State = state };
    }

    [Fact]
    public void LauncherMenu_many_agents_bounds_first_level_height_and_enables_vertical_scroll()
    {
        using var session = AwTestApp.Fresh();
        var agents = Enumerable.Range(1, 30)
            .Select(i => new AwLauncherAgentItem($"agent-{i}", $"Agent {i}", SupportsAcp: true, IsDefault: i == 1))
            .ToList();

        var menu = new AwLauncherMenuView
        {
            Agents = agents,
            SubPanelMaxHeight = 320,
        };

        using var handle = session.MountNode(menu, new Size(720, 480));

        var firstLevel = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-first-level");
        Assert.NotNull(firstLevel);
        Assert.True(
            firstLevel!.BoundingRect.Height <= 321,
            $"Expected launcher first-level panel height <= 321px, got {firstLevel.BoundingRect.Height:0.##}px.");
        Assert.True(
            firstLevel.ScrollController.MaxOffset.Y > 0.0,
            $"Expected launcher first-level panel to scroll vertically when overflowing (maxOffsetY={firstLevel.ScrollController.MaxOffset.Y:0.##}, box={firstLevel.BoundingRect.Height:0.##}).");

        var rows = FindAllByAttr(firstLevel, "data-slot", "launcher-agent-row");
        Assert.Equal(30, rows.Count);
        Assert.All(rows, row => Assert.True(
            row.BoundingRect.Height >= 24,
            $"Expected agent row to keep its height without flex shrinking, got {row.BoundingRect.Height:0.##}px."));
    }

    [Fact]
    public void PluginIndicatorPill_label_stays_single_line_without_wrapping()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();

        var host = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; width: 120px; overflow: hidden;",
            Children = new NodeList
            {
                new Div
                {
                    Class = "octopus-indicator-strip",
                    Children = new NodeList
                    {
                        new Div
                        {
                            Class = "octopus-indicator-pill",
                            Attributes = { ["data-slot"] = "octopus-plugin-indicator" },
                            Children = new NodeList
                            {
                                new Text("CPU 5% · MEM 32%") { Class = "octopus-indicator-pill-label" },
                            },
                        },
                    },
                },
            },
        };

        using var handle = session.MountNode(host, new Size(160, 60));

        var pill = FindByAttr(handle.Root.RootElement, "data-slot", "octopus-plugin-indicator");
        Assert.NotNull(pill);
        Assert.True(
            pill!.BoundingRect.Height <= 24,
            $"Expected indicator pill to remain single-line (<= 24px), got {pill.BoundingRect.Height:0.##}px.");
        var label = pill.Children.FirstOrDefault(static c => c.IsTextNode || c.Classes.Contains("octopus-indicator-pill-label"));
        Assert.NotNull(label);
        Assert.True(
            label!.BoundingRect.Height <= 20,
            $"Expected indicator label not to wrap onto two lines (<= 20px), got {label.BoundingRect.Height:0.##}px.");
    }

    private sealed class StubProviderStore : IProviderStore
    {
        public StubProviderStore(params ModelProviderRecord[] providers)
        {
            Current = new ProvidersDocument { Providers = [.. providers] };
        }

        public ProvidersDocument Current { get; }

        public event EventHandler? Changed;

        public void Load()
        {
        }

        public void Update(Action<ProvidersDocument> mutate)
        {
            mutate(Current);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static Element? FindFirstNonEmptyModelRow(Element root)
    {
        if (string.Equals(root.GetAttribute("data-slot"), "launcher-model-row", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(root.GetAttribute("data-model-id")))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindFirstNonEmptyModelRow(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.BoundingRect;
        Assert.True(rect.Width > 0 && rect.Height > 0, $"Expected clickable element to have positive bounds, got {rect.Width}x{rect.Height}.");
        var center = new Point((float)(rect.X + (rect.Width * 0.5)), (float)(rect.Y + (rect.Height * 0.5)));
        ClickPoint(handle, center, timestampMs: 10);
    }

    private static void ClickPoint(AwMountedNodeHandle handle, Point point, int timestampMs)
    {
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(timestampMs));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(timestampMs + 10));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    private static void MovePointer(AwMountedNodeHandle handle, Point point, int timestampMs)
    {
        var move = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(timestampMs));
        handle.Window.SendPointer(in move);
        handle.Session.PumpFrames(2);
    }

    private static Element? FindLaunchGuiButton(Element root)
    {
        if (FindByAttr(root, "data-action", "launch-gui") is { } direct)
        {
            return direct;
        }

        var footer = FindByAttr(root, "data-slot", "launcher-footer");
        if (footer is null)
        {
            return null;
        }

        var expectedLabel = AppLangResources.Get(AppLangResourceKind.LaunchGui);
        return FindElementContainingText(footer, expectedLabel);
    }

    private static Element? FindElementContainingText(Element root, string text)
    {
        if (string.Equals(root.TextContent?.Trim(), text, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindElementContainingText(child, text) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<string> CollectTexts(Element root)
    {
        var list = new List<string>();
        WalkTexts(root, list);
        return list;
    }

    private static void WalkTexts(Element el, List<string> texts)
    {
        if (el.IsTextNode && !string.IsNullOrWhiteSpace(el.TextContent))
        {
            texts.Add(el.TextContent.Trim());
        }

        foreach (var child in el.Children)
        {
            WalkTexts(child, texts);
        }
    }

    private static List<string> CollectModelIds(Element root)
    {
        var list = new List<string>();
        WalkModelIds(root, list);
        return list;
    }

    private static void WalkModelIds(Element el, List<string> modelIds)
    {
        if (string.Equals(el.GetAttribute("data-slot"), "launcher-model-row", StringComparison.Ordinal)
            && el.GetAttribute("data-model-id") is { Length: > 0 } modelId)
        {
            modelIds.Add(modelId);
        }

        foreach (var child in el.Children)
        {
            WalkModelIds(child, modelIds);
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
        var list = new List<Element>();
        WalkAttr(root, name, value, list);
        return list;
    }

    private static void WalkAttr(Element el, string name, string value, List<Element> results)
    {
        if (string.Equals(el.GetAttribute(name), value, StringComparison.Ordinal))
        {
            results.Add(el);
        }

        foreach (var child in el.Children)
        {
            WalkAttr(child, name, value, results);
        }
    }
}
