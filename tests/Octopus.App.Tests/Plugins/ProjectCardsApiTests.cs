using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>The project metadata and UI primitives the Project Cards plugin uses for a mobile-style list.</summary>
public sealed class ProjectCardsApiTests
{
    private sealed class Sink : IUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) { }
        public void ExecuteCommand(string commandId, JsonArray args) { }
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    [AvaloniaFact, FreshApp]
    public void Projects_snapshot_carries_the_native_group_and_item_activity()
    {
        var projects = AppHost.Get<IProjectService>();
        var backend = projects.AddProject(Directory.CreateTempSubdirectory("cards-api-backend-").FullName, "ho_backend");
        var webui = projects.AddProject(Directory.CreateTempSubdirectory("cards-api-webui-").FullName, "ho_webui");
        var group = projects.AddGroup("HO", [backend.Id, webui.Id]);
        projects.SetGroupColor(group.Id, "#123456");
        var agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude" };
        projects.AddItem(backend, agent);
        AppHost.Get<IItemActivityService>().ReportStatus(agent.Id, ItemActivity.Working);

        var info = AppHost.Get<IPluginProjectContext>().All.Single(p => p.Name == "ho_backend");
        Assert.Equal(group.Id, info.GroupId);
        Assert.Equal("HO", info.GroupName);
        Assert.Equal("#123456", info.GroupColor);
        Assert.Equal("working", info.Items!.Single(i => i.Id == agent.Id).Activity);
    }

    [AvaloniaFact]
    public void Renderer_draws_a_hex_colored_avatar_and_a_section_icon_and_badge()
    {
        var renderer = new UiRenderer(new Sink());
        var tree = JsonNode.Parse("""
            { "t": "Column", "p": {}, "c": [
              { "t": "Avatar", "p": { "name": "ho_backend", "color": "#123456", "size": "md" } },
              { "t": "Section", "p": { "title": "HO", "icon": "lucide:folder", "color": "#123456", "badge": "2" } }
            ] }
            """)!.AsObject();
        var root = renderer.Render(tree, null);
        var window = new Window { Content = root };
        window.Show();
        Frames.Pump();

        var avatar = root.GetLogicalDescendants().OfType<Border>().First(b => b.Width == 32);
        Assert.Equal(Color.Parse("#123456"), Assert.IsType<SolidColorBrush>(avatar.Background).Color);
        Assert.Contains(root.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "HO");
        Assert.Contains(root.GetLogicalDescendants().OfType<LucideIcon>(), i => i.Kind == LucideIconKind.Folder && i.IsVisible);
        Assert.Contains(root.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "2");
        window.Close();
    }

    [AvaloniaFact]
    public void Renderer_attaches_a_plugin_context_menu()
    {
        var renderer = new UiRenderer(new Sink());
        var tree = JsonNode.Parse("""
            { "t": "Row", "p": { "menu": [
              { "label": "Rename", "icon": "lucide:pencil", "onClick": { "$h": "menu/1" } },
              { "label": "Move", "children": [ { "label": "HO", "checked": true } ] }
            ] } }
            """)!.AsObject();
        var root = renderer.Render(tree, null);
        var menu = Assert.IsType<MenuSurface>(TKCode.Arc.ContextMenu.GetMenu(root));
        Assert.Equal(2, menu.Items.Count);
        Assert.Equal("Rename", Assert.IsType<MenuEntry>(menu.Items[0]).Header);
        Assert.Single(Assert.IsType<MenuEntry>(menu.Items[1]).Items);
    }

    [AvaloniaFact, FreshApp]
    public void Primary_sidebar_toggle_switches_between_the_icon_rail_and_the_detail_panel()
    {
        var layout = AppHost.Get<WorkbenchLayoutService>();
        var shell = AppHost.Get<ShellViewModel>();
        layout.SetSidebarMode("plugin:feeyo.project-cards.sidebar");

        layout.SetPrimarySidebarExpanded(true);
        Assert.True(layout.ShowPrimarySidebar);
        Assert.False(layout.ShowActivityBar);
        Assert.True(shell.ShowPrimarySidebar);
        Assert.False(shell.ShowActivityBar);

        layout.SetPrimarySidebarExpanded(false);
        Assert.False(layout.ShowPrimarySidebar);
        Assert.True(layout.ShowActivityBar);
        Assert.False(shell.ShowPrimarySidebar);
        Assert.True(shell.ShowActivityBar);
    }

    [AvaloniaFact, FreshApp]
    public void Expanding_the_primary_sidebar_leaves_bot_mode()
    {
        var layout = AppHost.Get<WorkbenchLayoutService>();
        var bots = AppHost.Get<IBotService>();
        var shell = AppHost.Get<ShellViewModel>();
        layout.SetSidebarMode("plugin:feeyo.project-cards.sidebar");

        bots.SetBotMode(true);
        layout.SetPrimarySidebarExpanded(false);
        Assert.True(bots.IsBotMode);

        layout.SetPrimarySidebarExpanded(true);
        Assert.False(bots.IsBotMode);
        Assert.True(shell.ShowProjectSidebar);
    }

    [AvaloniaFact, FreshApp]
    public void The_bot_panel_can_return_to_projects()
    {
        var bots = AppHost.Get<IBotService>();
        var panel = AppHost.Get<BotPanelViewModel>();
        bots.SetBotMode(true);
        Assert.True(bots.IsBotMode);

        panel.BackToProjectsCommand.Execute(null);
        Assert.False(bots.IsBotMode);
    }
}
