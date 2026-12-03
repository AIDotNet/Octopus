using Octopus.Core.Projects;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class ItemOrderStorageTests
{
    [Fact]
    public async Task Manual_order_pins_and_activity_timestamps_round_trip_through_JsonProjectStore()
    {
        using var paths = new TempPaths();
        var ct = TestContext.Current.CancellationToken;
        var parent = new ProjectItem
        {
            Id = "lead-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Lead",
            LastActivityAt = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero),
        };
        var child = new ProjectItem
        {
            Id = "child-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Worker",
            ParentItemId = parent.Id,
            LastActivityAt = new DateTimeOffset(2026, 5, 1, 10, 5, 0, TimeSpan.Zero),
        };
        var solo = new ProjectItem
        {
            Id = "solo-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Solo CLI",
        };

        var doc = new ProjectsDocument
        {
            ActiveProjectId = "p1",
            Projects =
            [
                new Project
                {
                    Id = "p1",
                    Name = "Demo",
                    Path = "/tmp/demo",
                    Items = [solo, parent, child],
                    ItemSortMode = ProjectItemSortMode.Manual,
                    PinnedItemIds = [solo.Id, "stale-id", child.Id, solo.Id],
                    ManualItemOrder = [solo.Id, parent.Id, "stale-id", child.Id],
                    // Also include a secret env key so SanitizeForSave exercises its Project clone path.
                    RunConfigurations =
                    [
                        new ProjectRunConfiguration
                        {
                            Id = "rc1",
                            Name = "Dev",
                            Command = "npm run dev",
                            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["SECRET"] = "strip-me" },
                            SecretEnvKeys = ["SECRET"],
                        },
                    ],
                },
            ],
        };

        var store = new JsonProjectStore(paths);
        await store.SaveAsync(doc, ct);
        var loaded = await store.LoadAsync(ct);

        var project = Assert.Single(loaded.Projects);
        Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
        Assert.Equal([solo.Id], project.PinnedItemIds);
        Assert.Equal([solo.Id, parent.Id], project.ManualItemOrder);
        Assert.Equal(parent.LastActivityAt, project.Items.Single(i => i.Id == parent.Id).LastActivityAt);
        Assert.Equal(child.LastActivityAt, project.Items.Single(i => i.Id == child.Id).LastActivityAt);
        Assert.Null(project.Items.Single(i => i.Id == solo.Id).LastActivityAt);
    }

    [Fact]
    public async Task Legacy_projects_json_without_sort_fields_defaults_to_auto_mode()
    {
        using var paths = new TempPaths();
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(paths.DataDirectory);
        await File.WriteAllTextAsync(
            paths.ProjectsFile,
            """{ "version": 1, "projects": [ { "id": "p1", "name": "Legacy", "path": "/tmp/legacy" } ] }""",
            ct);

        var loaded = await new JsonProjectStore(paths).LoadAsync(ct);
        var project = Assert.Single(loaded.Projects);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);
        Assert.NotNull(project.PinnedItemIds);
        Assert.Empty(project.PinnedItemIds);
        Assert.NotNull(project.ManualItemOrder);
        Assert.Empty(project.ManualItemOrder);
    }
}
