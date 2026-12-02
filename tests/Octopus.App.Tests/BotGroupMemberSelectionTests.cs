using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Composition;
using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotGroupMemberSelectionTests
{
    [AvaloniaFact]
    public void Original_dialog_distinguishes_same_bot_ids_by_host_and_keeps_reply_target()
    {
        var local = new BotDefinition { Id = "same", Name = "Helper", AgentId = "claude" };
        var first = Reference("studio", "Studio helper");
        var second = Reference("laptop", "Laptop helper");
        var options = new BotGroupSelectionOptions([
            new(local, "本机"),
            new(BotGroupSelectionOptions.FromReference(first), "Studio"),
            new(BotGroupSelectionOptions.FromReference(second), "Laptop"),
        ]);
        var model = new BotGroupDialogViewModel(options.Bots, options: options);
        model.Members[2].ToggleCommand.Execute(null);
        model.SelectedReplyModeKind = "bot";
        model.SelectedDefaultBotId = second.MemberId;
        var result = Assert.IsType<BotGroupDialogResult>(model.BuildResult());
        Assert.Equal(3, result.BotIds.Distinct().Count());
        Assert.Equal(second.MemberId, result.ReplyMode.BotId);
        var references = options.BuildReferences(result.BotIds);
        Assert.Equal(new string?[] { null, "studio", "laptop" }, references.Select(r => r.HostId));
        Assert.All(references, r => Assert.Equal("same", r.BotId));

        var window = new Window { Width = 600, Height = 600, Content = new BotGroupDialogView { DataContext = model } };
        window.Show();
        try
        {
            Frames.Pump();
            var labels = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains("本机", labels);
            Assert.Contains("Studio", labels);
            Assert.Contains("Laptop", labels);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Unavailable_new_members_cannot_be_added_but_offline_existing_members_can_be_retained()
    {
        var source = Reference("offline", "Saved helper");
        var unavailable = new BotGroupBotOption(BotGroupSelectionOptions.FromReference(source), "Offline computer", false, "主机未连接");
        var fresh = new BotGroupSelectionOptions([unavailable]);
        var freshModel = new BotGroupDialogViewModel(fresh.Bots, options: fresh);
        var row = Assert.Single(freshModel.Members);
        row.ToggleCommand.Execute(null);
        Assert.False(row.IsSelected);
        Assert.False(freshModel.CanConfirm);
        Assert.Throws<InvalidOperationException>(() => fresh.BuildReferences([source.MemberId]));
        row.IsSelected = true;
        Assert.Null(freshModel.BuildResult());

        var group = new BotGroupDefinition { Id = "group", Members = [new BotGroupMember { BotId = source.MemberId, ChatId = "saved-chat", Source = source }] };
        var existing = new BotGroupSelectionOptions([], group);
        var model = new BotGroupDialogViewModel(existing.Bots, existingGroup: group, options: existing);
        var saved = Assert.Single(model.Members);
        Assert.True(saved.IsSelected);
        Assert.True(saved.CanToggle);
        Assert.True(saved.HasUnavailableReason);
        saved.ToggleCommand.Execute(null);
        Assert.False(model.CanConfirm);
        saved.ToggleCommand.Execute(null);
        var result = Assert.IsType<BotGroupDialogResult>(model.BuildResult());
        var retained = Assert.Single(existing.BuildReferences(result.BotIds));
        Assert.Equal(source.HostId, retained.HostId);
        Assert.Equal(source.BotId, retained.BotId);
        Assert.Equal(source.BotName, retained.BotName);
        Assert.Equal(source.BotIcon, retained.BotIcon);
    }

    [AvaloniaFact]
    public async Task Native_right_panel_and_manage_dialog_keep_offline_members_without_local_shadow_bots()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var before = bots.Bots.Select(b => b.Id).ToArray();
        var source = Reference("offline", "Saved remote helper");
        var group = groups.CreateGroup(new CreateBotGroupRequest("Cross host", [source.MemberId], Members: [source]));
        try
        {
            var panel = AppHost.Get<BotGroupRightPanelViewModel>();
            panel.Refresh();
            var member = Assert.Single(panel.Members);
            Assert.Equal(source.MemberId, member.BotId);
            Assert.Equal("Saved remote helper", member.Name);
            Assert.Equal("offline", member.HostName);
            Assert.Equal(before, bots.Bots.Select(b => b.Id));
            var localSource = new LocalBotGroupBotSource(bots, groups);
            var candidates = await localSource.GetMemberOptionsAsync(group);
            var retained = Assert.Single(candidates, c => c.Bot.Id == source.MemberId);
            Assert.False(retained.CanSelect);
            Assert.Equal("Saved remote helper", retained.Bot.Name);
            Assert.Equal(source.MemberId, localSource.Bots.Single(b => b.Id == source.MemberId).Image);
            Assert.Null(localSource.Load(source.MemberId));
        }
        finally { await groups.DeleteGroupAsync(group.Id); }
    }

    private static BotGroupMemberReference Reference(string host, string name) => new()
    {
        HostId = host,
        BotId = "same",
        BotName = name,
        BotColor = "#22c55e",
        BotIcon = "Rocket",
        BotImage = "host-avatar.png",
        AgentId = "claude",
    };
}
