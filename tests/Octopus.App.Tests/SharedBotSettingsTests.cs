using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Remote.Protocol;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SharedBotSettingsTests
{
    [Fact]
    public void LegacySettingsOnlySendTheFiveSupportedFields()
    {
        var request = new UpdateBotMessage
        {
            BotId = "bot",
            Name = "Renamed",
            AgentId = "host-agent",
            IsPaused = true,
            LookAroundEnabled = false,
            TidyUpMemoryEnabled = true,
            Model = "model-a",
            PermissionMode = "auto",
            WhoCanAsk = "anyone",
            LookAroundIntervalHours = 12,
            StaleAfterDays = 30,
            NotifyNeedsPermission = false,
            NotifyTaskCompleted = false,
            NotifyUnableToComplete = false,
        };
        var compatible = BotSettingsPatch.ForLegacyHost(request);

        Assert.Equal("bot", compatible.BotId);
        Assert.Equal("Renamed", compatible.Name);
        Assert.Equal("host-agent", compatible.AgentId);
        Assert.True(compatible.IsPaused);
        Assert.False(compatible.LookAroundEnabled);
        Assert.True(compatible.TidyUpMemoryEnabled);
        var allowed = new HashSet<string>
        {
            nameof(UpdateBotMessage.BotId), nameof(UpdateBotMessage.Name), nameof(UpdateBotMessage.AgentId),
            nameof(UpdateBotMessage.IsPaused), nameof(UpdateBotMessage.LookAroundEnabled), nameof(UpdateBotMessage.TidyUpMemoryEnabled),
        };
        foreach (var property in typeof(UpdateBotMessage).GetProperties().Where(p => !allowed.Contains(p.Name)))
        {
            Assert.Null(property.GetValue(compatible));
        }
    }

    [Fact]
    public void RemoteAvatarUsesHostMetadataAndDoesNotInterpretImageNamesAsLocalFiles()
    {
        var icon = new SharedBotRowViewModel("host-a", new BotMessage { Id = "bot", Name = "Bot", Color = "#123456", Icon = "Bot" });
        Assert.Equal(Color.Parse("#123456"), Assert.IsType<SolidColorBrush>(icon.AvatarBrush).Color);
        Assert.True(icon.HasAvatarIcon);
        Assert.False(icon.ShowInitial);
        Assert.Equal(LucideIconKind.Bot, icon.AvatarIcon);

        var image = new SharedBotRowViewModel("host-b", new BotMessage { Id = "bot", Name = "Bot", Image = "same-name.png" });
        Assert.Null(image.AvatarImage);
        Assert.False(image.HasAvatarIcon);
        Assert.True(image.ShowInitial);
        Assert.Equal("B", image.Initial);
        Assert.Contains("暂不可用", image.AvatarHint);
        Assert.NotEqual(icon.Key, image.Key);
    }

    [Fact]
    public void CreationSkipsTerminalDefaultAndRequiresAnAgentWhoseHostUsesGui()
    {
        var terminalDefault = new AgentMessage { Id = "terminal", IsDefault = true, SupportsAcp = true, DefaultSurface = ItemSurfaces.Terminal };
        var gui = new AgentMessage { Id = "gui", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui };
        Assert.Same(gui, SharedBotsViewModel.SelectCreationAgent([terminalDefault, gui]));
        Assert.Null(SharedBotsViewModel.SelectCreationAgent([terminalDefault]));
        Assert.Null(SharedBotsViewModel.SelectCreationAgent([new AgentMessage { Id = "no-acp", DefaultSurface = ItemSurfaces.Gui }]));
    }

    [AvaloniaFact]
    public void SelectingRemoteDeviceCreatesNoLocalBotAndDisposalIsIdempotent()
    {
        var bots = AppHost.Get<IBotService>();
        var projects = AppHost.Get<IProjectService>();
        var oldDevice = projects.ActiveDeviceKey;
        var oldMode = bots.IsBotMode;
        var localIds = bots.Bots.Select(b => b.Id).ToArray();
        bots.SetBotMode(false);
        projects.SetActiveDevice("local");
        var model = new SharedBotsViewModel(AppHost.Get<RemoteClientRuntime>(), projects, bots, AppHost.Get<IDialogService>());
        try
        {
            projects.SetActiveDevice("remote:projection-only-test");
            Assert.True(model.IsRemoteDevice);
            Assert.Empty(model.Bots);
            Assert.False(model.CanOperate);
            Assert.Equal(localIds, bots.Bots.Select(b => b.Id).ToArray());
            projects.SetActiveDevice("local");
            Assert.False(model.IsRemoteDevice);
            Assert.Empty(model.Chats);
            Assert.False(model.Conversation.HasConversation);
        }
        finally
        {
            model.Dispose();
            model.Dispose();
            projects.SetActiveDevice(oldDevice);
            bots.SetBotMode(oldMode);
        }
    }

    [Fact]
    public void PatchOnlyIncludesChangedFieldsAndCanClearModel()
    {
        var original = new BotMessage { Id = "bot", Name = "Original", Model = "model-a" };
        var draft = new BotMessage { Id = "bot", Name = "Renamed", Model = "" };
        var patch = BotSettingsPatch.Create(original, draft);

        Assert.Equal("bot", patch.BotId);
        Assert.Equal("Renamed", patch.Name);
        Assert.Equal("", patch.Model);
        Assert.Null(patch.AgentId);
        Assert.Null(patch.PermissionMode);
        Assert.Null(patch.IsPaused);
        Assert.Null(patch.LookAroundIntervalHours);
        Assert.True(BotSettingsPatch.HasChanges(patch));
        Assert.False(BotSettingsPatch.HasChanges(BotSettingsPatch.Create(original, original)));
    }

    [Theory]
    [InlineData("remote:host-a", "host-a")]
    [InlineData(" remote:host-b ", "host-b")]
    [InlineData("local", null)]
    [InlineData("ssh:host-a", null)]
    [InlineData("remote:", null)]
    public void SharedBotSelectionUsesExistingDeviceKeys(string key, string? expected) =>
        Assert.Equal(expected, SharedBotsViewModel.HostIdFromDeviceKey(key));

    [Theory]
    [InlineData("/home/user/.octopus/bots/test/", "/home/user/.octopus/bots/test/SOUL.md")]
    [InlineData("C:\\Users\\user\\.octopus\\bots\\test\\", "C:\\Users\\user\\.octopus\\bots\\test\\SOUL.md")]
    public void HomeFileUsesTheHostPathSeparator(string root, string expected) =>
        Assert.Equal(expected, SharedBotsViewModel.HomeFile(root, "SOUL.md"));

    [AvaloniaFact]
    public async Task HostSettingsAreReturnedAndEditsOnlyChangeRequestedFields()
    {
        var bots = AppHost.Get<IBotService>();
        var host = AppHost.Get<HostWorkspace>();
        var bot = bots.CreateBot(new NewBotRequest("Shared settings", "claude", "#5b5bd6", "blank", null));
        try
        {
            var first = await host.UpdateBotAsync(new UpdateBotMessage
            {
                BotId = bot.Id,
                Model = "model-a",
                PermissionMode = "read_only",
                WhoCanAsk = "members",
                LookAroundIntervalHours = 12,
                NotifyTaskCompleted = false,
            });
            Assert.Equal(1, first.SettingsVersion);
            Assert.Equal("model-a", first.Model);
            Assert.Equal("read_only", first.PermissionMode);
            Assert.Equal("members", first.WhoCanAsk);
            Assert.Equal(12, first.LookAroundIntervalHours);
            Assert.False(first.NotifyTaskCompleted);

            var second = await host.UpdateBotAsync(new UpdateBotMessage { BotId = bot.Id, Name = "Renamed", Model = "" });
            Assert.Equal("Renamed", second.Name);
            Assert.Null(second.Model);
            Assert.Equal("read_only", second.PermissionMode);
            Assert.Equal(12, second.LookAroundIntervalHours);
            Assert.False(second.NotifyTaskCompleted);
            Assert.Equal("local", bots.Bots.Single(b => b.Id == bot.Id).HostDeviceKey);
        }
        finally
        {
            bots.DeleteBot(bot.Id);
        }
    }

    [AvaloniaFact]
    public async Task InvalidRemoteSettingsFailBeforeAnyMutation()
    {
        var bots = AppHost.Get<IBotService>();
        var host = AppHost.Get<HostWorkspace>();
        var bot = bots.CreateBot(new NewBotRequest("Keep name", "claude", "#5b5bd6", "blank", null));
        try
        {
            await Assert.ThrowsAsync<RemoteException>(() => host.UpdateBotAsync(new UpdateBotMessage
            {
                BotId = bot.Id,
                Name = "Must not change",
                IsPaused = true,
                PermissionMode = "invalid",
            }));
            var unchanged = bots.Bots.Single(b => b.Id == bot.Id);
            Assert.Equal("Keep name", unchanged.Name);
            Assert.False(unchanged.IsPaused);
        }
        finally
        {
            bots.DeleteBot(bot.Id);
        }
    }
}
