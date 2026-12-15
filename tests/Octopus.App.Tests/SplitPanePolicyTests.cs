using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SplitPanePolicyTests
{
    [AvaloniaTheory]
    [InlineData(5, 5)]
    [InlineData(16, 16)]
    [InlineData(17, 1)]
    public void Restore_preserves_tabs_and_selection_even_when_excessive_splits_are_discarded(int splits, int expectedGroups)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(directory.FullName);
            var dock = new DockLayout { Workspace = new DockWorkspace { Root = new DockDocumentArea() } };
            var panes = new List<DockPane>();
            for (var i = 0; i < 20; i++)
            {
                var item = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" };
                projects.AddItem(project, item, activate: i == 0);
                var pane = new DockPane { Id = item.Id };
                dock.Open(pane);
                panes.Add(pane);
            }
            var source = Assert.IsType<DockGroup>(panes[0].Group);
            foreach (var pane in panes.Skip(1).Take(splits - 1))
            {
                dock.Move(pane, DockTarget.Split(source, DockPosition.Right));
            }
            Assert.Equal(splits, panes.Select(p => p.Group).Distinct().Count());
            projects.SetDockLayout(project, dock.SaveLayout());
            var tabs = AppHost.Get<ITabContentRegistry>();
            var confirmation = new CloseConfirmation(tabs, new FakeDialogService());
            using var controller = new ProjectDockController(project, projects, tabs, confirmation, () => null, new Border());
            var restored = controller.Layout.Workspace.AllPanes().ToList();
            Assert.Equal(panes.Select(p => p.Id).Order(), restored.Select(p => p.Id).Order());
            Assert.Equal(expectedGroups, restored.Select(p => p.Group).Distinct().Count());
            Assert.Equal(panes[0].Id, controller.ActivePane?.Id);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
