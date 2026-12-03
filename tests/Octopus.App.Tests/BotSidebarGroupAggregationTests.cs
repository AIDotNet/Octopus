using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotSidebarGroupAggregationTests
{
    [AvaloniaFact]
    public async Task Unified_native_group_list_stays_above_all_hosts_and_routes_duplicate_ids_independently()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var shared = AppHost.Get<SharedBotsViewModel>();
        var panel = AppHost.Get<BotPanelViewModel>();
        var localBot = bots.CreateBot(new NewBotRequest("Local bot", "claude", "#3377bb", "blank", null));
        var local = groups.CreateGroup(new CreateBotGroupRequest("Local group", [localBot.Id]));
        var thread = await groups.CreateThreadAsync(local.Id);
        var time = DateTimeOffset.UtcNow;
        local.CreatedAt = time.AddHours(-2);
        var studio = new SharedBotHostViewModel("studio", "Studio") { IsConnected = true };
        var laptop = new SharedBotHostViewModel("laptop", "Laptop") { IsConnected = true };
        var opened = new List<(string Host, string? Thread)>();
        var created = new List<string>();
        var first = AddGroup(studio, local.Id, thread.Id, "Studio group", time.AddHours(-3), opened, created);
        var second = AddGroup(laptop, local.Id, thread.Id, "Laptop group", time.AddHours(-1), opened, created);
        shared.Hosts.Add(studio);
        shared.Hosts.Add(laptop);
        panel.Rebuild();
        var view = new BotPanelView { DataContext = panel };
        var window = new Window { Width = 360, Height = 1100, Content = view };
        window.Show();
        try
        {
            Frames.Pump();
            Assert.Equal(new[] { "Laptop group", "Local group", "Studio group" }, panel.SidebarGroups.Select(g => g.Name));
            var merged = view.GetVisualDescendants().OfType<ItemsControl>().Single(c => ReferenceEquals(c.ItemsSource, panel.SidebarGroups));
            Assert.Same(view.Resources["BotSidebarGroupTemplate"], merged.ItemTemplate);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<ItemsControl>(), c => ReferenceEquals(c.ItemsSource, studio.VisibleGroups) || ReferenceEquals(c.ItemsSource, laptop.VisibleGroups));
            var content = view.FindControl<StackPanel>("SidebarContent")!;
            var groupSection = content.Children.Single(c => c.GetVisualDescendants().Contains(merged));
            var botSections = content.Children.OfType<ItemsControl>().Single(c => ReferenceEquals(c.ItemsSource, panel.BotSections));
            var sharedHosts = content.Children.OfType<ItemsControl>().Single(c => ReferenceEquals(c.ItemsSource, shared.Hosts));
            Assert.True(content.Children.IndexOf(groupSection) < content.Children.IndexOf(botSections));
            Assert.True(content.Children.IndexOf(groupSection) < content.Children.IndexOf(sharedHosts));
            foreach (var host in new[] { studio, laptop })
            {
                Assert.DoesNotContain(view.GetVisualDescendants().OfType<TKCode.Arc.Button>(), b => ReferenceEquals(b.DataContext, host));
            }
            var firstButton = merged.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.Command, first.SelectCommand));
            Assert.NotNull(TKCode.Arc.ContextMenu.GetMenu(firstButton));
            firstButton.Command!.Execute(null);
            second.Rooms.Single(r => r.ThreadId == thread.Id).OpenCommand.Execute(null);
            await first.NewThreadCommand.ExecuteAsync(null);
            (string Host, string? Thread)[] expected = [("studio", null), ("laptop", thread.Id)];
            Assert.Equal(expected, opened);
            Assert.Equal("studio", Assert.Single(created));
            Assert.Equal(local.Id, Assert.Single(panel.GroupNodes).GroupId);

            panel.SearchQuery = "Topic needle";
            Frames.Pump();
            Assert.Equal(2, panel.SidebarGroups.Count);
            Assert.All(panel.SidebarGroups, g => Assert.True(g.IsExpanded));
            Assert.Contains(first, panel.SidebarGroups);
            Assert.Contains(second, panel.SidebarGroups);
            laptop.IsConnected = false;
            second.HostOnline = false;
            Frames.Pump();
            var offline = merged.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.Command, second.SelectCommand));
            Assert.False(offline.IsEffectivelyEnabled);
            Assert.Contains(second, panel.SidebarGroups);

            studio.Groups.Clear();
            studio.NotifyGroupsChanged();
            Assert.DoesNotContain(first, panel.SidebarGroups);
            shared.Hosts.Remove(laptop);
            laptop.ApplyGroupFilter();
            Assert.Empty(panel.SidebarGroups);
            panel.SearchQuery = "";
            Assert.Single(panel.SidebarGroups);
        }
        finally
        {
            window.Close();
            panel.SearchQuery = "";
            shared.Hosts.Remove(studio);
            shared.Hosts.Remove(laptop);
            first.Dispose();
            second.Dispose();
            await groups.DeleteGroupAsync(local.Id);
            bots.DeleteBot(localBot.Id);
        }
    }

    private static SharedBotGroupRowViewModel AddGroup(SharedBotHostViewModel host, string groupId, string threadId,
        string name, DateTimeOffset createdAt, List<(string Host, string? Thread)> opened, List<string> created)
    {
        var row = new SharedBotGroupRowViewModel(host, new BotGroupMessageDto
        {
            Id = groupId,
            Name = name,
            CreatedAt = createdAt,
            Threads = [new BotGroupThreadDto { Id = threadId, Title = "Topic needle" }],
        }, g => opened.Add((g.HostId, null)), (g, topic) => opened.Add((g.HostId, topic)), g =>
        {
            created.Add(g.HostId);
            return Task.CompletedTask;
        })
        { HostOnline = true, IsExpanded = true };
        host.Groups.Add(row);
        host.NotifyGroupsChanged();
        return row;
    }
}
