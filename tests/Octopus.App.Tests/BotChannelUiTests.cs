using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Composition;
using Octopus.App.Workspace;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotChannelUiTests
{
    [Fact]
    public void UserTurnItem_ParsesOwnerAndGuestChannelEnvelopes()
    {
        var ownerPrompt = ChannelPromptEnvelope.Build(
            platform: "Telegram",
            conversation: "dm:42",
            senderName: "Alice",
            isOwner: true,
            messageId: "m-1",
            body: "Deploy build #12",
            attachments: [new ChannelPromptAttachment("inbox/telegram/spec.pdf", "file")]);

        var ownerTurn = new UserTurnItem(ownerPrompt);
        Assert.True(ownerTurn.IsChannelMessage);
        Assert.False(ownerTurn.IsChannelGuest);
        Assert.False(ownerTurn.IsCollabMessage);
        Assert.True(ownerTurn.IsRegularUserMessage);
        Assert.StartsWith("Telegram · Alice · ", ownerTurn.ChannelSourceHeader, StringComparison.Ordinal);
        Assert.Equal("Deploy build #12", ownerTurn.DisplayText);

        var guestPrompt = ChannelPromptEnvelope.Build(
            platform: "Feishu",
            conversation: "group:oc_1",
            senderName: "Bob",
            isOwner: false,
            messageId: "m-2",
            body: "Summarize today's tickets");

        var guestTurn = new UserTurnItem(guestPrompt);
        Assert.True(guestTurn.IsChannelMessage);
        Assert.True(guestTurn.IsChannelGuest);
        Assert.StartsWith("Feishu · Bob · ", guestTurn.ChannelSourceHeader, StringComparison.Ordinal);
        Assert.Equal("Summarize today's tickets", guestTurn.DisplayText);
    }

    [Fact]
    public void PermissionCardItem_TracksForwardedChannelNotice()
    {
        var req = new AcpPermissionRequest
        {
            RequestId = "r1",
            SessionId = "s1",
            ToolCall = new AcpToolCallUpdate { ToolCallId = "t1", Name = "run_command", Title = "Run tests" },
            Options = [new AcpPermissionOption { OptionId = "allow", Name = "Allow", Kind = "allow_once" }],
            ActionDetail = "dotnet test",
        };

        var card = new PermissionCardItem(req, _ => { });
        Assert.False(card.HasForwardedChannelNotice);

        card.ForwardedChannelNotice = "也已发到 Telegram";
        Assert.True(card.HasForwardedChannelNotice);
        Assert.Equal("也已发到 Telegram", card.ForwardedChannelNotice);
    }

    [Fact]
    public void BotChatRowViewModel_MapsChannelPlatformIcons()
    {
        var bot = new BotDefinition
        {
            Id = "bot-1",
            Name = "OpsBot",
            Channels =
            [
                new BotChannelBinding { Id = "ch_tg000001", ProviderId = "octopus.channel-telegram/telegram", DisplayName = "Telegram" },
                new BotChannelBinding { Id = "ch_fs000001", ProviderId = "octopus.channel-feishu/feishu", DisplayName = "Feishu" },
                new BotChannelBinding { Id = "ch_cu000001", ProviderId = "vendor.custom/custom", DisplayName = "Custom" },
            ],
        };

        var tgRow = new BotChatRowViewModel(
            bot,
            new BotChat { Id = "c1", Kind = BotChatKind.Channel, ChannelBindingId = "ch_tg000001", Title = "Telegram DM" },
            isSelected: false, isWorking: false, needsInput: false,
            open: _ => { }, rename: _ => Task.CompletedTask, close: _ => { }, delete: _ => { });
        var fsRow = new BotChatRowViewModel(
            bot,
            new BotChat { Id = "c2", Kind = BotChatKind.Channel, ChannelBindingId = "ch_fs000001", Title = "Feishu Group" },
            isSelected: false, isWorking: false, needsInput: false,
            open: _ => { }, rename: _ => Task.CompletedTask, close: _ => { }, delete: _ => { });
        var customRow = new BotChatRowViewModel(
            bot,
            new BotChat { Id = "c3", Kind = BotChatKind.Channel, ChannelBindingId = "ch_cu000001", Title = "Custom DM" },
            isSelected: false, isWorking: false, needsInput: false,
            open: _ => { }, rename: _ => Task.CompletedTask, close: _ => { }, delete: _ => { });

        Assert.Equal(LucideIconKind.Send, tgRow.Icon);
        Assert.Equal(LucideIconKind.Feather, fsRow.Icon);
        Assert.Equal(LucideIconKind.Radio, customRow.Icon);
    }

    [Fact]
    public void BotChannelCardViewModel_ReflectsCapabilitiesPairingAndErrorState()
    {
        var bot = new BotDefinition { Id = "bot-1", Name = "OpsBot", HostDeviceKey = "local" };
        var binding = new BotChannelBinding
        {
            Id = "ch_00000001",
            ProviderId = "octopus.channel-telegram/telegram",
            DisplayName = "Telegram Ops",
            AccountId = "@ops_bot",
            Enabled = true,
            Access = new ChannelAccess
            {
                PendingRequests =
                [
                    new ChannelPendingRequest
                    {
                        Code = "ABCD-2345",
                        Sender = new ChannelIdentity { Id = "u1", Name = "Alice" },
                        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(45),
                    },
                ],
            },
        };
        var status = new ChannelRuntimeStatus(
            BindingId: binding.Id,
            BotId: bot.Id,
            State: ChannelConnectionStates.Conflict,
            Detail: null,
            LastError: "Another bot instance is polling",
            TodayTurns: 7,
            ActiveConversations: 2,
            ConnectedAt: null,
            UpdatedAt: DateTimeOffset.UtcNow);
        var caps = new ChannelCapabilities
        {
            Conversations = ["dm", "group"],
            Streaming = new ChannelStreamingCapabilities { Mode = "draft" },
            Buttons = new ChannelButtonCapabilities { Callback = true },
            Media = new ChannelMediaCapabilities { Outbound = ["image", "file"] },
        };

        var toggled = false;
        var card = new BotChannelCardViewModel(
            bot,
            binding,
            status,
            provider: null,
            caps,
            setEnabled: (_, _) => toggled = true,
            openDetail: _ => { },
            reconnect: _ => { });

        Assert.False(toggled);
        Assert.True(card.IsEnabled);
        Assert.True(card.HasPendingPairing);
        Assert.Equal(1, card.PendingPairingCount);
        Assert.True(card.NeedsRelogin);
        Assert.Contains("draft", card.CapabilityChips);
        Assert.Contains("Buttons", card.CapabilityChips);
        Assert.Contains("Files", card.CapabilityChips);
        Assert.Contains("Groups", card.CapabilityChips);

        card.IsEnabled = false;
        Assert.True(toggled);
    }

    [Fact]
    public void BotCatalog_SlackConnectorDescribesMcpToolUsageNotChannel()
    {
        var slack = BotCatalog.FindConnectorApp("slack");
        Assert.NotNull(slack);
        Assert.Contains("MCP", slack!.DescriptionZh, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MCP", slack.DescriptionEn, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public void AgentGuiTabView_RendersChannelSessionBanner_WithoutUnthemedToggleSwitchCrash()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("ChannelBot", "claude", "#2f9e63", "blank", null));
        var bindingId = "ch_tg_issue345";
        Assert.True(bots.MutateChannels(bot.Id, channels =>
        {
            channels.Add(new BotChannelBinding
            {
                Id = bindingId,
                ProviderId = "octopus.channel-telegram/telegram",
                DisplayName = "Telegram",
                Enabled = true,
            });
            return true;
        }));

        var chat = bots.CreateChannelChat(bot.Id, bindingId, "dm:345", "Telegram DM", activate: true);
        Assert.NotNull(chat);

        var project = bots.GetBackingProject(bot);
        var item = bots.FindItem(chat!.Id);
        Assert.NotNull(item);

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var view = Assert.IsType<AgentGuiTabView>(tabRegistry.GetOrCreate(project, item!));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        Assert.True(vm.IsChannelSession);

        var window = new Window { Width = 1000, Height = 700, Content = view };
        try
        {
            // Issue #345: restoring a Channel session tab used an unthemed Avalonia <ToggleSwitch>,
            // throwing KeyNotFoundException ('PART_MovingKnobs') during initial layout.
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var syncSwitch = view.GetVisualDescendants().OfType<Switch>().FirstOrDefault(s => s.IsEffectivelyVisible);
            Assert.NotNull(syncSwitch);
            Assert.False(vm.SyncDesktopReplies);
            syncSwitch!.IsChecked = true;
            Assert.True(vm.SyncDesktopReplies);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void DesktopAxamlViews_DoNotUseUnthemedAvaloniaToggleSwitch()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Octopus.slnx")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);

        var appDir = Path.Combine(dir!.FullName, "src", "Octopus.App");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(appDir, "*.axaml", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(file);
            if (content.Contains("<ToggleSwitch", StringComparison.Ordinal))
            {
                offenders.Add(Path.GetRelativePath(dir.FullName, file));
            }
        }
        Assert.Empty(offenders);
    }
}
