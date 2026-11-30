using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Review closure: version evidence follows the selected executable, stale leased plugins are removed, and a malformed detect block plans safely.</summary>
public sealed class CollabCliMcpVersionClosureTests
{
    private const string Prompt = "Closure prompt";

    private static string WriteInert(string directory, string name)
    {
        var path = Path.Combine(Directory.CreateDirectory(directory).FullName, name);
        File.WriteAllText(path, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private static void WriteDefinition(
        IAgentCatalog catalog,
        IAppPaths paths,
        string id,
        string? capabilityJson,
        string detectJson)
    {
        var agents = Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "agents")).FullName;
        // Written as text so that "detect": null reaches the loader as null instead of an omitted property.
        var capability = capabilityJson is null ? "" : $",\"cliMcp\":{capabilityJson}";
        var text = $"{{\"id\":\"{id}\",\"name\":\"Closure {id}\","
            + "\"capabilities\":{\"prompt\":{\"mode\":\"positional\"}},"
            + $"\"detect\":{detectJson}{capability}}}";
        File.WriteAllText(Path.Combine(agents, id + ".json"), text);
        catalog.Reload();
        Assert.True(catalog.Find(id)?.IsCustom);
    }

    private static string Detect(params string[] names) =>
        new JsonObject { ["executables"] = new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()) }.ToJsonString();

    private static ProjectItem NewItem(IProjectService projects, Project project, string agentId)
    {
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = agentId,
            Title = agentId,
            Surface = AgentSurface.Terminal,
            Launch = new AgentLaunchOptions { Prompt = Prompt },
        };
        projects.AddItem(project, item, activate: false);
        return item;
    }

    private static void UseProfile(ISettingsStore settings, string agentId, string? command) =>
        settings.Current.Agents.Profiles[agentId] = new AgentProfile { Command = command };

    private static void UseInstallation(IAgentScanner scanner, string agentId, string path, string? version)
    {
        scanner.Current.Installations.RemoveAll(i => i.AgentId == agentId);
        scanner.Current.Installations.Add(new AgentInstallation { AgentId = agentId, Path = path, Version = version });
    }

    [AvaloniaFact, FreshApp]
    public void Version_evidence_follows_the_selected_executable()
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-version-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());
            Assert.True(settings.Current.Agents.Collab.Enabled && settings.Current.Agents.Collab.EnableTerminalBridge);

            var selected = WriteInert(root, "closure-newer");
            var other = WriteInert(root, "closure-older");
            var project = projects.AddProject(root);
            const string id = "pr85-version-evidence";
            WriteDefinition(catalog, paths, id,
                """{"mode":"claudeConfig","minVersion":"2.0.0"}""",
                Detect(Path.GetFileName(selected), Path.GetFileName(other)));

            // The scanner found 2.5.0 at the newer file; the profile selects the older 1.5.0 file.
            UseInstallation(scanner, id, selected, "2.5.0");
            UseProfile(settings, id, other);
            var mismatchedItem = NewItem(projects, project, id);
            using (var mismatched = launcher.PlanLaunch(project, mismatchedItem, allowResume: false, leaseId: "closure-mismatch"))
            {
                Assert.Null(mismatched.Lease);
                Assert.False(string.Join(" ", mismatched.Spec.Arguments).Contains("--mcp-config", StringComparison.Ordinal));
                Assert.False(mismatched.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }
            Assert.Equal(0, server.GetActiveLeaseCount(mismatchedItem.Id));

            // The same selection with the version the scanner actually recorded.
            UseProfile(settings, id, selected);
            var selectedItem = NewItem(projects, project, id);
            using (var matched = launcher.PlanLaunch(project, selectedItem, allowResume: false, leaseId: "closure-match"))
            {
                Assert.NotNull(matched.Lease);
                Assert.Contains("--mcp-config", string.Join(" ", matched.Spec.Arguments), StringComparison.Ordinal);
                Assert.True(matched.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }
            Assert.Equal(0, server.GetActiveLeaseCount(selectedItem.Id));

            foreach (var (version, attaches) in new (string?, bool)[] { ("1.9.9", false), ("2.0.0", true), ("2.1.0", true), (null, false) })
            {
                UseInstallation(scanner, id, selected, version);
                var item = NewItem(projects, project, id);
                using var launch = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "closure-" + (version ?? "missing"));
                Assert.Equal(attaches, launch.Lease is not null);
                Assert.Equal(attaches, launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
                Assert.Equal(attaches, server.GetActiveLeaseCount(item.Id) == 1);
            }

            // A route without a floor keeps working when no version can be attributed to the selected file.
            const string unboundedId = "pr85-version-unbounded";
            WriteDefinition(catalog, paths, unboundedId,
                """{"mode":"claudeConfig"}""",
                Detect(Path.GetFileName(selected), Path.GetFileName(other)));
            UseInstallation(scanner, unboundedId, selected, "2.5.0");
            UseProfile(settings, unboundedId, other);
            var unboundedItem = NewItem(projects, project, unboundedId);
            using (var unbounded = launcher.PlanLaunch(project, unboundedItem, allowResume: false, leaseId: "closure-unbounded"))
            {
                Assert.NotNull(unbounded.Lease);
                Assert.Contains("--mcp-config", string.Join(" ", unbounded.Spec.Arguments), StringComparison.Ordinal);
                Assert.True(unbounded.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_removes_leased_plugin_directories_and_leaves_unrelated_data_and_links_alone()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
        var external = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "outside-target")).FullName;
        var sentinel = Path.Combine(external, "sentinel.txt");
        File.WriteAllText(sentinel, "retained");

        const string itemId = "pr85cleanup";
        const string otherId = "pr85other";
        try
        {
            var plain = Directory.CreateDirectory(Path.Combine(root, itemId + "-plugin")).FullName;
            File.WriteAllText(Path.Combine(plain, "mcp.json"), """{"mcpServers":{"octopus-collab":{}}}""");

            var leased = Directory.CreateDirectory(Path.Combine(root, itemId + "-0123456789abcdef0123456789abcdef-plugin")).FullName;
            Directory.CreateDirectory(Path.Combine(leased, ".cursor-plugin"));
            File.WriteAllText(Path.Combine(leased, "mcp.json"), """{"mcpServers":{"octopus-collab":{}}}""");
            File.WriteAllText(Path.Combine(leased, ".cursor-plugin", "plugin.json"), """{"name":"octopus-collab"}""");
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(Path.Combine(leased, "link-to-outside"), external);
            }

            var unrelated = Directory.CreateDirectory(Path.Combine(root, itemId + "-backup")).FullName;
            File.WriteAllText(Path.Combine(unrelated, "keep.txt"), "keep");

            var decoy = Directory.CreateDirectory(Path.Combine(root, itemId + "-notalease-plugin")).FullName;
            File.WriteAllText(Path.Combine(decoy, "keep.txt"), "keep");

            var otherLink = Path.Combine(root, otherId + "-plugin");
            var leasedLink = Path.Combine(root, itemId + "-deadbeef-plugin");
            var links = !OperatingSystem.IsWindows();
            if (links)
            {
                Directory.CreateSymbolicLink(otherLink, external);
                Directory.CreateSymbolicLink(leasedLink, external);
            }

            injector.CleanupItem(itemId);

            Assert.False(Directory.Exists(plain));
            Assert.False(Directory.Exists(leased));
            Assert.True(Directory.Exists(unrelated));
            Assert.True(Directory.Exists(decoy));
            Assert.Equal("retained", File.ReadAllText(sentinel));
            if (links)
            {
                Assert.NotNull(new DirectoryInfo(otherLink).LinkTarget);
                Assert.NotNull(new DirectoryInfo(leasedLink).LinkTarget);
            }

            injector.CleanupItem(otherId);

            if (links)
            {
                Assert.Null(new DirectoryInfo(otherLink).LinkTarget);
                Assert.False(Directory.Exists(otherLink));
            }
            Assert.True(Directory.Exists(external));
            Assert.Equal("retained", File.ReadAllText(sentinel));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(external, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("null")]
    [InlineData("""{"executables":null}""")]
    public void Malformed_detection_plans_without_throwing_or_attaching(string detectJson)
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-malformed-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            var id = "pr85-malformed-" + (detectJson.Contains("executables", StringComparison.Ordinal) ? "executables" : "detect");
            WriteDefinition(catalog, paths, id, """{"mode":"claudeConfig"}""", detectJson);
            var definition = catalog.Find(id)!;
            Assert.NotNull(definition.Detect);
            Assert.Empty(definition.Detect.Executables);

            var program = WriteInert(root, "inert-probe");
            UseProfile(settings, id, program);
            UseInstallation(scanner, id, program, "2.0.0");
            var project = projects.AddProject(root);
            var explicitItem = NewItem(projects, project, id);
            using (var explicitLaunch = launcher.PlanLaunch(project, explicitItem, allowResume: false, leaseId: "malformed-explicit"))
            {
                Assert.Null(explicitLaunch.Lease);
                Assert.False(string.Join(" ", explicitLaunch.Spec.Arguments).Contains("--mcp-config", StringComparison.Ordinal));
            }

            UseProfile(settings, id, null);
            scanner.Current.Installations.RemoveAll(i => i.AgentId == id);
            var implicitItem = NewItem(projects, project, id);
            using (var implicitLaunch = launcher.PlanLaunch(project, implicitItem, allowResume: false, leaseId: "malformed-implicit"))
            {
                Assert.Null(implicitLaunch.Lease);
                Assert.False(string.Join(" ", implicitLaunch.Spec.Arguments).Contains("--mcp-config", StringComparison.Ordinal));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
