using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// A Bot on another device offers the same conversation view as a local one, and everything done there reaches the
/// device it runs on. Goes through a real client and host over an in-memory link.
/// </summary>
public sealed partial class RemoteBotConversationParityTests
{
    private const string ChatId = "chat-1";

    [Fact]
    public async Task Forking_from_a_message_tells_the_host_which_one()
    {
        await using var fixture = await Fixture.CreateAsync();

        fixture.Click("timeline-fork-assistant-message");

        fixture.WaitUntil(() => !fixture.Host.Forks.IsEmpty);
        var fork = Assert.Single(fixture.Host.Forks);
        Assert.Equal((ChatId, "e1"), (fork.ItemId, fork.UpToEntryId));
        Assert.Null(fixture.View.ErrorBanner);
    }

    [Fact]
    public async Task A_side_quest_opens_a_fork_with_the_selection_quoted()
    {
        await using var fixture = await Fixture.CreateAsync(withRuntime: true);
        fixture.State.SetPendingSelectionQuote("Ready when you are.", "assistant", "e1");
        fixture.WaitUntil(() => fixture.Find("agent-timeline-sidequest-btn") is not null);

        fixture.Click("agent-timeline-sidequest-btn");
        fixture.WaitUntil(() => !fixture.Host.Forks.IsEmpty);
        Assert.Null(Assert.Single(fixture.Host.Forks).UpToEntryId);

        // The fixture owns the view, so it plays the shell and shows the chat the fork created.
        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        fixture.Session.PumpFrames(3);
        fixture.ShowChat(FakeHost.ForkedChatId);

        fixture.WaitUntil(() => fixture.State.Composer.HasQuotes);
        var quote = Assert.Single(fixture.State.Composer.Quotes);
        Assert.Equal(("assistant", "Ready when you are.", "e1"), (quote.SourceRole, quote.Text, quote.MessageId));
        Assert.Null(runtime.TakeRemoteBotDraft(FakeHost.ForkedChatId));
    }

    [Fact]
    public async Task Continuing_in_a_terminal_asks_the_host_and_shows_the_terminal()
    {
        await using var fixture = await Fixture.CreateAsync(withRuntime: true);

        fixture.Click("agent-header-terminal");
        fixture.WaitUntil(() => !fixture.Host.TerminalRequests.IsEmpty);
        Assert.Equal(("bot-1", ChatId), Assert.Single(fixture.Host.TerminalRequests));

        var conversations = fixture.Host.AttachCount;
        fixture.ShowChat("chat-terminal", AgentSurface.Terminal);
        fixture.WaitUntil(() => fixture.Host.TerminalAttaches.Contains("chat-terminal"));

        Assert.NotNull(fixture.Find("remote-bot-terminal"));
        Assert.Null(fixture.Find("agent-composer-view"));
        Assert.NotNull(fixture.Find("remote-bot-reconnect"));
        Assert.Equal(conversations, fixture.Host.AttachCount);
    }

    [Fact]
    public async Task Subagents_of_the_host_are_listed_and_can_be_stopped()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Host.Push(new AcpUpdateMessage
        {
            ItemId = ChatId,
            State = AcpStates.Working,
            Subagents = [new AcpSubagentMessage { Id = "task-1", AgentType = "explorer", Description = "Look around", StartedAt = DateTimeOffset.UtcNow }],
        });
        fixture.WaitUntil(() => fixture.State.ActivityTray.Subagents.Count == 1);
        fixture.State.ActivityTray.IsExpanded = true;
        fixture.WaitUntil(() => fixture.Find("activity-subagent-stop") is { } stop && stop.GetBoundingRect().Height > 0);
        fixture.Session.PumpFrames(30);

        fixture.Click("activity-subagent-stop");
        fixture.WaitUntil(() => !fixture.Host.StoppedSubagents.IsEmpty);
        Assert.Equal((ChatId, "task-1"), Assert.Single(fixture.Host.StoppedSubagents));

        fixture.Host.Push(new AcpUpdateMessage { ItemId = ChatId, Subagents = [] });
        fixture.WaitUntil(() => fixture.State.ActivityTray.Subagents.Count == 0);
    }

    [Fact]
    public async Task A_host_without_the_new_operations_is_not_asked_for_them()
    {
        await using var fixture = await Fixture.CreateAsync(isOldHost: true);

        // The agent can fork the whole conversation itself, which hosts have offered for longer.
        Assert.NotNull(fixture.Find("agent-header-fork"));
        Assert.Null(fixture.Find("timeline-fork-assistant-message"));
        Assert.Null(fixture.Tab.View.OnSideQuest);
    }

    [Fact]
    public async Task A_draft_moves_to_the_next_view_of_the_chat()
    {
        await using var fixture = await Fixture.CreateAsync(withRuntime: true);
        fixture.State.Composer.InputText = "half a thought";

        fixture.ShowChat("chat-2");
        fixture.WaitUntil(() => fixture.View.IsConnected);
        Assert.Equal(string.Empty, fixture.State.Composer.InputText);

        fixture.ShowChat(ChatId);
        fixture.WaitUntil(() => fixture.View.IsConnected);
        Assert.Equal("half a thought", fixture.State.Composer.InputText);
    }

    [Fact]
    public async Task Remote_bot_shows_the_full_composer_and_is_idle_once_attached()
    {
        await using var fixture = await Fixture.CreateAsync();

        Assert.True(fixture.View.IsConnected);
        Assert.False(fixture.State.IsBusy);
        Assert.False(fixture.State.IsConnecting);
        Assert.Equal(string.Empty, fixture.State.StatusText);
        Assert.Null(fixture.Find("agent-header-status"));

        Assert.NotNull(fixture.Find("agent-composer-view"));
        Assert.NotNull(fixture.Find("composer-attach-btn"));
        Assert.NotNull(fixture.Find("composer-model-trigger"));
        Assert.NotNull(fixture.Find("composer-mode-trigger"));
        Assert.True(fixture.State.Composer.ShowEffortSelector);
        Assert.Equal(2, fixture.State.Composer.CustomConfigOptions.Count);
        Assert.NotNull(fixture.View.BuildTabView().OnClearTimeline);
        Assert.NotNull(fixture.Find("agent-header-history"));
        Assert.NotNull(fixture.Find("agent-header-more"));
        Assert.NotNull(fixture.Find("remote-bot-reconnect"));

        Assert.Equal("sonnet", fixture.State.Composer.SelectedModelId);
        Assert.Equal("acceptEdits", fixture.State.Composer.SelectedPermissionId);
        Assert.Contains(fixture.State.Composer.MentionPicker.AllItems, r => r is { Category: AwMentionCategory.Commands, Title: "/review" });
    }

    [Fact]
    public async Task Options_picked_in_the_composer_reach_the_host()
    {
        await using var fixture = await Fixture.CreateAsync();
        var composer = fixture.State.Composer;

        composer.SetSelectedModel("opus", "Opus", "claude");
        composer.SelectMode("architect");
        composer.SelectPermission("bypassPermissions");
        composer.SelectedEffortIndex = 1;
        composer.CustomConfigOptions.Single(o => o.Id == "web").BoolValue = true;
        composer.CustomConfigOptions.Single(o => o.Id == "tone").SelectedChoiceId = "brief";

        fixture.WaitUntil(() => fixture.Host.Options.Count == 6);
        Assert.Equal(
            [
                (AcpOptionKinds.Model, "opus", null),
                (AcpOptionKinds.Mode, "architect", null),
                (AcpOptionKinds.Permission, PermissionModes.Full, null),
                (AcpOptionKinds.Effort, "high", null),
                (AcpOptionKinds.Custom, "true", "web"),
                (AcpOptionKinds.Custom, "brief", "tone"),
            ],
            fixture.Host.Options.Select(o => (o.Kind, o.Value, o.ConfigId)).OrderBy(o => Array.IndexOf(
                [AcpOptionKinds.Model, AcpOptionKinds.Mode, AcpOptionKinds.Permission, AcpOptionKinds.Effort, AcpOptionKinds.Custom], o.Kind))
                .ThenByDescending(o => o.ConfigId, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Sending_uploads_attachments_and_passes_mentions_on()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.WaitUntil(() => fixture.State.Composer.MentionPicker.AllItems.Any(r => r.Category == AwMentionCategory.Sessions));
        var mention = fixture.State.Composer.MentionPicker.AllItems.Single(r => r.Category == AwMentionCategory.Sessions);
        Assert.Equal("@Codex（Refactor login）", mention.InsertText);

        var file = Path.Combine(fixture.Session.Paths.DataDirectory, "notes.txt");
        Directory.CreateDirectory(fixture.Session.Paths.DataDirectory);
        // Sending pumps headless frames on the thread that mounted the conversation.
        File.WriteAllText(file, "hello host");

        Assert.True(await fixture.Tab.SendAsync(fixture, new AwComposerSendPayload(
            "ask " + mention.InsertText,
            [new AwAttachmentChip("a1", "notes.txt", file)],
            ModeId: string.Empty,
            CustomAgentId: null,
            ModelId: string.Empty,
            PermissionId: string.Empty,
            EffortIndex: 0,
            FastMode: false,
            ThinkingEnabled: false,
            Mentions: [new(CollabMentionKinds.Session, mention.Id, mention.InsertText, mention.AgentId)])));

        var prompt = Assert.Single(fixture.Host.Prompts);
        Assert.Equal("ask @Codex（Refactor login）", prompt.Text);
        Assert.Equal(["/host/uploads/notes.txt"], prompt.Attachments);
        var sent = Assert.Single(prompt.Mentions!);
        Assert.Equal((CollabMentionKinds.Session, "item-9", mention.InsertText), (sent.Kind, sent.TargetId, sent.Text));
        Assert.Equal("hello host", System.Text.Encoding.UTF8.GetString(fixture.Host.Uploads["notes.txt"]));
    }

    [Fact]
    public async Task A_file_that_is_gone_keeps_the_prompt_in_the_composer()
    {
        await using var fixture = await Fixture.CreateAsync();
        var chip = new AwAttachmentChip("a1", "gone.txt", Path.Combine(fixture.Session.Paths.DataDirectory, "gone.txt"));

        fixture.State.Composer.InputText = "look at this";
        fixture.State.Composer.AddAttachment(chip);
        fixture.ClickSend();

        fixture.WaitUntil(() => fixture.State.HasErrorBanner && fixture.State.Composer.InputText.Length > 0);
        Assert.Contains("gone.txt", fixture.State.ErrorBanner!, StringComparison.Ordinal);
        Assert.Equal("look at this", fixture.State.Composer.InputText);
        Assert.Equal([chip], fixture.State.Composer.Attachments);
        Assert.Empty(fixture.Host.Prompts);
    }

    [Fact]
    public async Task Queue_and_approval_actions_reach_the_host()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Host.Push(new AcpUpdateMessage
        {
            ItemId = ChatId,
            State = AcpStates.Waiting,
            QueuedPrompts = [new AcpQueuedPromptMessage { Id = "q1", Text = "next" }],
            Upserts =
            [
                new AcpEntryMessage
                {
                    Id = "p1",
                    Kind = AcpEntryKinds.Permission,
                    Permission = new AcpPermissionMessage
                    {
                        Title = "Run tests",
                        Options =
                        [
                            new AcpOptionMessage { Id = "yes", Label = "Allow", Detail = "allow_once" },
                            new AcpOptionMessage { Id = "no", Label = "Reject", Detail = "reject_once" },
                        ],
                    },
                },
            ],
        });
        fixture.WaitUntil(() => fixture.State.Messages.Any(m => m.Approval is not null) && fixture.State.Composer.HasQueuedPrompts);
        Assert.True(fixture.State.IsBusy);

        var card = fixture.State.Messages.Single(m => m.Approval is not null).Approval!;
        card.OnApprove!.Invoke(card);
        fixture.Tab.View.OnRemoveQueuedItem!.Invoke("q1");

        fixture.WaitUntil(() => !fixture.Host.Answers.IsEmpty && !fixture.Host.QueueActions.IsEmpty);
        Assert.Equal(("p1", "yes"), (fixture.Host.Answers.Single().EntryId, fixture.Host.Answers.Single().OptionId));
        Assert.Equal((AcpQueueActions.Remove, "q1"), (fixture.Host.QueueActions.Single().Action, fixture.Host.QueueActions.Single().PromptId));
    }

    [Fact]
    public async Task Another_agent_is_previewed_first_and_switched_to_with_its_backend()
    {
        await using var fixture = await Fixture.CreateAsync();
        var picker = fixture.State.Composer.EnginePicker;
        Assert.Equal(["claude", "codex"], picker.Engines.Select(e => e.Id));

        fixture.Tab.View.OnEngineTabSelected!.Invoke("codex");
        Assert.True(picker.ShowPreviewHeader);
        Assert.Equal(["account:default", "provider:azure"], picker.Backends.Select(b => b.BackendRef));
        Assert.Empty(fixture.Host.Switches);

        fixture.Tab.View.OnBackendSelected!.Invoke("codex", "provider:azure");
        Assert.Contains(picker.Models, m => m is { EngineId: "codex", Id: "gpt-azure" });
        fixture.Tab.View.OnSwitchAgent!.Invoke("codex", "gpt-azure");

        fixture.WaitUntil(() => !fixture.Host.Switches.IsEmpty);
        var request = fixture.Host.Switches.Single();
        Assert.Equal(
            ("codex", true, "provider:azure", "gpt-azure"),
            (request.TargetAgentId, request.ApplyBackend, request.TargetBackendRef, request.TargetModelId));
    }

    [Fact]
    public async Task A_gap_in_the_updates_loads_the_conversation_again()
    {
        await using var fixture = await Fixture.CreateAsync();
        Assert.Equal(1, fixture.Host.AttachCount);
        fixture.Host.Push(new AcpUpdateMessage { ItemId = ChatId, State = AcpStates.Working });
        fixture.WaitUntil(() => fixture.View.IsWorking);

        fixture.View.ApplyUpdate(new AcpUpdateMessage { ItemId = ChatId, Sequence = 1000, StatusDetail = "Out of order" });

        fixture.WaitUntil(() => fixture.Host.AttachCount == 2 && !fixture.View.IsConnecting);
        Assert.False(fixture.View.IsWorking);
        Assert.Equal(string.Empty, fixture.State.StatusText);
    }

    [Fact]
    public async Task Forking_and_live_usage_pass_through_the_connection()
    {
        await using var fixture = await Fixture.CreateAsync();

        Assert.NotNull(fixture.Find("agent-header-fork"));
        Assert.Equal(25.0, fixture.State.ContextUsagePercent);
        Assert.Equal(3, fixture.State.SessionTurnCount);

        fixture.Host.Push(new AcpUpdateMessage
        {
            ItemId = ChatId,
            Telemetry = new AcpTelemetryMessage
            {
                ContextUsed = 100_000,
                ContextSize = 200_000,
                TurnCount = 4,
                CurrentTps = 42.5,
                AverageTps = 30,
                CacheHitRate = 0.875,
                SessionCacheHitRate = 0.5,
                InputTokens = 1_200,
                OutputTokens = 340,
                ThoughtTokens = 56,
                CachedTokens = 12_000,
                LastTurnDurationSeconds = 8.25,
                CostAmount = 0.12m,
                CostCurrency = "USD",
            },
        });

        fixture.WaitUntil(() => fixture.State.SessionTurnCount == 4);
        Assert.Equal(50.0, fixture.State.ContextUsagePercent);

        // The telemetry card shows everything the host reports, not only speed and context (#487).
        var composer = fixture.State.Composer;
        Assert.Equal("42.5 tok/s", composer.TelemetrySpeedText);
        Assert.Equal("30 tok/s", composer.TelemetryAverageTpsText);
        Assert.Equal("87.5%", composer.TelemetryCacheHitText);
        Assert.Equal("50%", composer.TelemetrySessionCacheHitText);
        Assert.Equal("1200 tok", composer.TelemetryInputTokensText);
        Assert.Equal("340 tok", composer.TelemetryOutputTokensText);
        Assert.Equal("56 tok", composer.TelemetryThoughtTokensText);
        Assert.Equal("12k tok", composer.TelemetryCacheReadText);
        Assert.Equal("USD 0.12", composer.TelemetrySessionCostText);
        Assert.NotEmpty(composer.TelemetryLastDurationText);
    }

    [Fact]
    public async Task Editing_a_queued_prompt_takes_it_off_the_hosts_queue()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Host.Push(new AcpUpdateMessage
        {
            ItemId = ChatId,
            State = AcpStates.Working,
            QueuedPrompts = [new AcpQueuedPromptMessage { Id = "q1", Text = "rename it" }],
        });
        fixture.WaitUntil(() => fixture.Find("queue-item-row") is not null);

        fixture.Click(AppLangResources.Get(AppLangResourceKind.AgentGuiQueueEditItemTip), "title");

        fixture.WaitUntil(() => !fixture.Host.QueueActions.IsEmpty);
        var action = Assert.Single(fixture.Host.QueueActions);
        Assert.Equal((AcpQueueActions.Remove, "q1"), (action.Action, action.PromptId));
        Assert.Equal("rename it", fixture.State.Composer.InputText);
    }

    [Fact]
    public async Task Reordering_the_queue_reaches_the_host()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Host.Push(new AcpUpdateMessage
        {
            ItemId = ChatId,
            State = AcpStates.Working,
            QueuedPrompts = [new AcpQueuedPromptMessage { Id = "q1", Text = "first" }, new AcpQueuedPromptMessage { Id = "q2", Text = "second" }],
        });
        fixture.WaitUntil(() => fixture.Find("queue-item-row") is not null);

        fixture.Click(AppLangResources.Get(AppLangResourceKind.AgentGuiQueueMoveDownTip), "title");

        fixture.WaitUntil(() => !fixture.Host.QueueActions.IsEmpty);
        var action = Assert.Single(fixture.Host.QueueActions);
        Assert.Equal((AcpQueueActions.MoveDown, "q1"), (action.Action, action.PromptId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_composer_sits_at_the_bottom_wherever_the_view_is_mounted(bool insideSharedWorkspace)
    {
        using var session = AwTestApp.Fresh();
        var bot = new BotDefinition { Id = "bot-1", Name = "Bot", HostDeviceKey = "remote:host-1" };
        Node view = insideSharedWorkspace
            ? new Div { Style = "display: flex; flex-direction: column; width: 100%; height: 100%;", Children = { new AwSharedBotWorkspaceView { Bot = bot } } }
            : new AwRemoteBotConversationView { Bot = bot };
        using var mounted = session.MountNode(view, new Size(1100, 760));
        session.PumpFrames(5);

        var composer = FindBySlot(mounted.Root.RootElement, "agent-composer-view");

        Assert.NotNull(composer);
        var rect = composer.GetBoundingRect();
        Assert.InRange(rect.Y + rect.Height, 700, 760);
    }

    [Fact]
    public void Header_offers_clearing_as_soon_as_its_owner_does()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState();
        var owner = new HeaderOwner(state);
        using var mounted = session.MountNode(owner, new Size(900, 120));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "agent-header-clear"));

        owner.SetClear(static () => { });
        session.PumpFrames(3);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "agent-header-clear"));
    }

    private static Element? FindBySlot(Element root, string slot) => FindBy(root, "data-slot", slot);

    private static Element? FindBy(Element root, string attribute, string value)
    {
        if (string.Equals(root.GetAttribute(attribute), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBy(child, attribute, value) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Switching_off_a_remote_bot_automation_reaches_its_host_or_switches_back(bool hostRefuses)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Host.RefuseBotUpdates = hostRefuses;
        var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
        bridge.RemoteHostClientResolver = _ => fixture.Client;
        bridge.ApplyRemoteHostBots("host-1", [new BotMessage { Id = "bot-1", Name = "Remote helper" }], "Host");

        var bot = bridge.Bots.Single(b => b.Id == "bot-1");
        Assert.Empty(bot.Schedules);
        using var mounted = fixture.Session.MountNode(new AwBotRightPanelView { Bridge = bridge, Bot = bot }, new Size(360, 800));
        fixture.Session.PumpFrames(3);
        var tasks = FindBySlot(mounted.Root.RootElement, "bot-schedules-section");
        Assert.NotNull(tasks);
        Assert.Null(FindBy(tasks, "data-action", "schedule-run-now"));
        Assert.Null(FindBy(tasks, "data-action", "schedule-logs"));
        Assert.NotNull(FindBy(tasks, "data-schedule-id", BotScheduleKinds.LookAround));
        var memory = FindBy(tasks, "data-schedule-id", BotScheduleKinds.MemoryMaintenance);
        Assert.NotNull(memory);
        var toggle = FindBySlot(memory, "arc-switch");
        Assert.NotNull(toggle);
        Assert.Equal("checked", toggle.GetAttribute("data-state"));
        ClickCenter(mounted, toggle);

        fixture.WaitUntil(() => !fixture.Host.BotUpdates.IsEmpty
            && bridge.Bots.Single(b => b.Id == "bot-1").TidyUpMemoryEnabled == hostRefuses);
        fixture.Session.PumpFrames(3);
        var current = FindBy(mounted.Root.RootElement, "data-schedule-id", BotScheduleKinds.MemoryMaintenance);
        Assert.NotNull(current);
        Assert.Equal(hostRefuses ? "checked" : "unchecked", FindBySlot(current, "arc-switch")?.GetAttribute("data-state"));
        var update = Assert.Single(fixture.Host.BotUpdates);
        Assert.False(update.TidyUpMemoryEnabled);
        Assert.Null(update.LookAroundEnabled);
    }

    private sealed partial class HeaderOwner(AwAgentGuiTabState state) : Component
    {
        private Action? _clear;

        public void SetClear(Action clear)
        {
            _clear = clear;
            Invalidate();
        }

        protected override Node Build() => new AwAgentConversationHeaderView { State = state, OnClearTimeline = _clear };
    }

    private sealed class TabDriver(AwAgentGuiTabView view)
    {
        public AwAgentGuiTabView View => view;

        public async Task<bool> SendAsync(Fixture fixture, AwComposerSendPayload payload)
        {
            var before = fixture.Host.Prompts.Count;
            view.OnSend!.Invoke(payload);
            fixture.WaitUntil(() => fixture.Host.Prompts.Count > before || fixture.State.HasErrorBanner);
            await Task.CompletedTask;
            return !fixture.State.HasErrorBanner;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _previousLanguage = AppLangResources.CurrentLanguage;
        private readonly IsolatedHostEnv _env = new();
        private RemoteHostService? _service;
        private RemoteHostClient? _client;
        private AwMountedNodeHandle? _mounted;

        public AwTestSession Session { get; } = AwTestApp.Fresh();

        public FakeHost Host { get; } = new();

        public RemoteHostClient? Client => _client;

        public AwRemoteBotConversationView View { get; private set; } = null!;

        public AwAgentGuiTabState State => View.SessionState;

        public TabDriver Tab { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(
            bool withRuntime = false, bool isOldHost = false, bool advertiseBots = true, BotConnectorRuntime? connectors = null)
        {
            var fixture = new Fixture();
            fixture._env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(fixture.Session.PlatformServices));
                if (connectors is not null) services.Replace(ServiceDescriptor.Singleton(connectors));
            });
            _ = AwAppHost.Get<AwPlatformServices>();
            if (withRuntime)
            {
                _ = AwAppHost.Get<AwWorkbenchRuntime>();
            }

            List<string> capabilities =
            [
                RemoteMethods.CapabilityWorkspace,
                RemoteMethods.CapabilityAcpGui,
                RemoteMethods.CapabilityAcpV2,
                RemoteMethods.CapabilityAcpMentions,
                RemoteMethods.CapabilityAcpSwitchAgent,
                RemoteMethods.CapabilityAcpSwitchBackend,
                RemoteMethods.CapabilityUpload,
                RemoteMethods.CapabilityBotWorkItems,
                RemoteMethods.CapabilityBotChannels,
            ];
            if (advertiseBots)
            {
                capabilities.Add(RemoteMethods.CapabilityBots);
            }

            if (!isOldHost)
            {
                capabilities.Add(RemoteMethods.CapabilityAcpForkAt);
                capabilities.Add(RemoteMethods.CapabilityAcpStopSubagent);
                capabilities.Add(RemoteMethods.CapabilityBotDelegation);
                fixture.Host.EnableBotDelegation = true;
            }

            HelloMessage Hello() => new()
            {
                Protocol = RemoteProtocol.Version,
                MinProtocol = 1,
                MaxProtocol = RemoteProtocol.Version,
                AppVersion = "1.0-test",
                Capabilities = [.. capabilities],
            };
            var hostIdentity = DeviceIdentity.Create();
            var ownIdentity = DeviceIdentity.Create();
            fixture._service = new RemoteHostService(
                hostIdentity,
                () => new DeviceDescription("Host", DeviceKind.Desktop),
                new PairedPeerStore(null),
                fixture.Host,
                Hello())
            {
                AutoTrustPeer = (key, _, _) => Task.FromResult(key.Equals(ownIdentity.PublicKey)),
            };
            var (own, host) = InMemoryTransport.CreatePair();
            _ = fixture._service.ServeAsync(host);
            // Blocking, not awaited: the headless dispatcher belongs to this thread.
            fixture._client = fixture.Wait(RemoteHostClient.ConnectAsync(
                own,
                ownIdentity,
                new DeviceDescription("Me", DeviceKind.Desktop),
                PeerExpectation.Paired(hostIdentity.PublicKey),
                Hello(),
                cancellationToken: TestContext.Current.CancellationToken));

            fixture.ShowChat(ChatId);
            fixture.WaitUntil(() => fixture.State.Messages.Count > 0);
            fixture.Session.PumpFrames(3);
            fixture.Tab = new TabDriver(fixture.View.BuildTabView());
            await Task.CompletedTask;
            return fixture;
        }

        /// <summary>Replaces the view, as the shell does when another chat is selected.</summary>
        public void ShowChat(string chatId, AgentSurface surface = AgentSurface.Gui)
        {
            _mounted?.Dispose();
            View = new AwRemoteBotConversationView
            {
                Bot = new BotDefinition
                {
                    Id = "bot-1",
                    Name = "Remote helper",
                    AgentId = "claude",
                    HostDeviceKey = "remote:host-1",
                    ActiveChatId = chatId,
                    Chats = [new BotChat { Id = chatId, Kind = BotChatKind.Home, Surface = surface, IsOpen = true, Status = BotChatStatus.Idle }],
                },
                Client = _client,
                RemoteItemId = chatId,
                HostName = "Host",
            };
            _mounted = Session.MountNode(View, new Size(1100, 760));
        }

        public Element? Find(string slot) => FindBySlot(_mounted!.Root.RootElement, slot);

        public void ClickSend() => Click("composer-send-btn");

        public void Click(string value, string attribute = "data-slot")
        {
            Session.PumpFrames(2);
            var button = FindBy(_mounted!.Root.RootElement, attribute, value);
            Assert.NotNull(button);
            var rect = button.GetBoundingRect();
            var point = new Point(rect.X + (rect.Width / 2), rect.Y + (rect.Height / 2));
            foreach (var type in new[] { RawPointerEventType.Down, RawPointerEventType.Up })
            {
                var raw = new RawPointerEvent(
                    type,
                    PointerType.Mouse,
                    pointerId: 1,
                    point,
                    PointerButtons.Left,
                    type == RawPointerEventType.Down ? PointerButtons.Left : PointerButtons.None,
                    KeyModifiers.None,
                    TimeSpan.FromMilliseconds(10));
                _mounted!.Window.SendPointer(in raw);
            }
        }

        public void WaitUntil(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, $"Timed out. Error banner: {View?.ErrorBanner}");
                Session.PumpFrames(1);
                Thread.Sleep(5);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _mounted?.Dispose();
            if (_client is not null)
            {
                await _client.DisposeAsync();
            }

            if (_service is not null)
            {
                await _service.DisposeAsync();
            }

            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AppLangResources.SetLanguage(_previousLanguage);
            Session.Dispose();
            _env.Dispose();
        }

        public T Wait<T>(Task<T> task)
        {
            WaitUntil(() => task.IsCompleted);
            return task.GetAwaiter().GetResult();
        }
    }

    private sealed partial class FakeHost : IHostWorkspace
    {
        public const string ForkedChatId = "chat-fork";

        private readonly ConcurrentDictionary<string, List<byte>> _uploads = new(StringComparer.Ordinal);
        private volatile Action<AcpUpdateMessage>? _updated;
        private int _attachCount;

        public int AttachCount => Volatile.Read(ref _attachCount);

        public ConcurrentQueue<AcpPromptMessage> Prompts { get; } = [];

        public ConcurrentQueue<AcpSetOptionMessage> Options { get; } = [];

        public ConcurrentQueue<AcpRespondMessage> Answers { get; } = [];

        public ConcurrentQueue<AcpQueueActionMessage> QueueActions { get; } = [];

        public ConcurrentQueue<AcpSwitchAgentMessage> Switches { get; } = [];

        public ConcurrentQueue<AcpForkRequestMessage> Forks { get; } = [];

        public ConcurrentQueue<(string ItemId, string SubagentId)> StoppedSubagents { get; } = [];

        public ConcurrentQueue<(string BotId, string ChatId)> TerminalRequests { get; } = [];

        public ConcurrentQueue<UpdateBotMessage> BotUpdates { get; } = [];

        public bool RefuseBotUpdates { get; set; }

        public Task<BotMessage> UpdateBotAsync(UpdateBotMessage request)
        {
            BotUpdates.Enqueue(request);
            return RefuseBotUpdates
                ? throw new RemoteException(RemoteProtocol.InvalidParams, "Refused.")
                : Task.FromResult(new BotMessage
                {
                    Id = request.BotId,
                    Name = "Remote helper",
                    TidyUpMemoryEnabled = request.TidyUpMemoryEnabled ?? true,
                });
        }

        public ConcurrentQueue<string> TerminalAttaches { get; } = [];

        public ConcurrentDictionary<string, byte[]> Uploads { get; } = new(StringComparer.Ordinal);

        public void Push(AcpUpdateMessage update) => _updated?.Invoke(update);

        public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated)
        {
            _updated = updated;
            Interlocked.Increment(ref _attachCount);
            return Task.FromResult<IAcpAttachment>(new Attachment(new AcpSnapshotMessage
            {
                ItemId = itemId,
                State = AcpStates.Ready,
                AgentId = "claude",
                AgentName = "Remote helper",
                CanListSessions = true,
                CanFork = true,
                Telemetry = new AcpTelemetryMessage { ContextUsed = 50_000, ContextSize = 200_000, TurnCount = 3 },
                Entries = [new AcpEntryMessage { Id = "e1", Kind = AcpEntryKinds.Assistant, Text = "Ready when you are." }],
                Composer = new AcpComposerMessage
                {
                    Models = [Option("sonnet", "Sonnet"), Option("opus", "Opus")],
                    Model = "sonnet",
                    Modes = [Option("code", "Code"), Option("architect", "Architect")],
                    Mode = "code",
                    Efforts = [Option("low", "Low"), Option("high", "High")],
                    Effort = "low",
                    Permission = PermissionModes.AcceptEdits,
                    CustomOptions =
                    [
                        new AcpCustomOptionMessage { Id = "web", Name = "Web search", IsBoolean = true },
                        new AcpCustomOptionMessage
                        {
                            Id = "tone",
                            Name = "Tone",
                            SelectedValue = "full",
                            Choices = [Option("full", "Full"), Option("brief", "Brief")],
                        },
                    ],
                    Commands = [new AcpSlashCommandMessage { Name = "review", Description = "Review the diff" }],
                },
                SwitchableAgents =
                [
                    new AcpSwitchableAgentMessage { Id = "claude", Name = "Claude", IsCurrent = true },
                    new AcpSwitchableAgentMessage
                    {
                        Id = "codex",
                        Name = "Codex",
                        Backends =
                        [
                            new AcpSwitchableBackendMessage { Ref = "account:default", Label = "Account", IsDefault = true },
                            new AcpSwitchableBackendMessage
                            {
                                Ref = "provider:azure",
                                Label = "Azure",
                                Kind = AcpSwitchableBackendKinds.Provider,
                                Models = [new AcpSwitchableModelMessage { Id = "gpt-azure", Label = "GPT Azure" }],
                            },
                        ],
                    },
                ],
            }));
        }

        public Task PromptAsync(AcpPromptMessage prompt) => Record(Prompts, prompt);

        public Task<AcpForkResponseMessage> ForkConversationAsync(AcpForkRequestMessage request, CancellationToken cancellationToken = default)
        {
            Forks.Enqueue(request);
            return Task.FromResult(new AcpForkResponseMessage
            {
                ItemId = ForkedChatId,
                BotId = "bot-1",
                BotChat = new BotChatMessage { Id = ForkedChatId, BotId = "bot-1" },
            });
        }

        public Task StopSubagentAsync(AcpStopSubagentMessage request) => Record(StoppedSubagents, (request.ItemId, request.SubagentId));

        public Task<BotChatMessage> ContinueBotChatInTerminalAsync(string botId, string chatId)
        {
            TerminalRequests.Enqueue((botId, chatId));
            return Task.FromResult(new BotChatMessage { Id = "chat-terminal", BotId = botId, Surface = ItemSurfaces.Terminal });
        }

        public Task CancelTurnAsync(string itemId) => Task.CompletedTask;

        public Task RespondAsync(AcpRespondMessage answer) => Record(Answers, answer);

        public Task SetConversationOptionAsync(AcpSetOptionMessage option) => Record(Options, option);

        public Task SwitchConversationAgentAsync(AcpSwitchAgentMessage request) => Record(Switches, request);

        public Task ManageQueueAsync(AcpQueueActionMessage action) => Record(QueueActions, action);

        public Task<AcpMentionTargetsMessage> ListMentionTargetsAsync(AcpMentionTargetsRequestMessage request) =>
            Task.FromResult(new AcpMentionTargetsMessage
            {
                Targets =
                [
                    new AcpMentionTargetMessage
                    {
                        Kind = CollabMentionKinds.Session,
                        TargetId = "item-9",
                        Name = "Codex",
                        Detail = "Refactor login",
                        AgentId = "codex",
                    },
                ],
            });

        public Task<string?> UploadAsync(string itemId, string upload, string name, byte[] data, bool last)
        {
            var bytes = _uploads.GetOrAdd(upload, static _ => []);
            bytes.AddRange(data);
            if (!last)
            {
                return Task.FromResult<string?>(null);
            }

            Uploads[name] = [.. bytes];
            return Task.FromResult<string?>("/host/uploads/" + name);
        }

        private static AcpOptionMessage Option(string id, string label) => new() { Id = id, Label = label };

        private static Task Record<T>(ConcurrentQueue<T> log, T message)
        {
            log.Enqueue(message);
            return Task.CompletedTask;
        }

        private sealed record Attachment(AcpSnapshotMessage Snapshot) : IAcpAttachment
        {
            public void Dispose()
            {
            }
        }

        public HostInfoMessage Info { get; } = new() { Name = "Host", Os = "linux", AppVersion = "1.0-test", Home = "/host" };

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public event Action<ItemMessage>? ItemChanged
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink)
        {
            TerminalAttaches.Enqueue(itemId);
            throw new RemoteException(RemoteMethods.NotFound, "No terminal in this test.");
        }
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => throw new NotSupportedException();
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();
    }
}
