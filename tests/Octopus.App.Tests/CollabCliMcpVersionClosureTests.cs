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
    public void Version_binding_uses_the_childs_path_and_working_directory()
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-paths-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            const string id = "pr85-version-paths";
            WriteDefinition(catalog, paths, id,
                """{"mode":"claudeConfig","minVersion":"2.0.0"}""",
                Detect("closure-bare", "closure-relative"));

            var knownDirectory = Path.Combine(root, "known");
            var shimDirectory = Path.Combine(root, "shim");
            var known = WriteInert(knownDirectory, "closure-bare");
            _ = WriteInert(shimDirectory, "closure-bare");
            var project = projects.AddProject(root);

            UseInstallation(scanner, id, known, "2.5.0");
            UseProfile(settings, id, null);
            var shadowed = NewItem(projects, project, id);
            shadowed.Launch!.Env = new Dictionary<string, string>
            {
                ["PATH"] = shimDirectory + Path.PathSeparator + knownDirectory,
            };
            using (var launch = launcher.PlanLaunch(project, shadowed, allowResume: false, leaseId: "paths-shadowed"))
            {
                Assert.Null(launch.Lease);
                Assert.False(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }

            var scannedOnly = NewItem(projects, project, id);
            scannedOnly.Launch!.Env = new Dictionary<string, string> { ["PATH"] = knownDirectory };
            using (var launch = launcher.PlanLaunch(project, scannedOnly, allowResume: false, leaseId: "paths-scanned"))
            {
                Assert.NotNull(launch.Lease);
            }

            UseProfile(settings, id, "closure-bare");
            var bare = NewItem(projects, project, id);
            bare.Launch!.Env = new Dictionary<string, string>
            {
                ["PATH"] = shimDirectory + Path.PathSeparator + knownDirectory,
            };
            using (var launch = launcher.PlanLaunch(project, bare, allowResume: false, leaseId: "paths-bare"))
            {
                Assert.Null(launch.Lease);
            }

            var scannerDirectory = Path.Combine(root, "scanner-cwd");
            var childDirectory = Path.Combine(root, "child-cwd");
            var relativeKnown = WriteInert(scannerDirectory, "closure-relative");
            _ = WriteInert(childDirectory, "closure-relative");
            UseInstallation(scanner, id, relativeKnown, "2.5.0");
            UseProfile(settings, id, "./closure-relative");
            var relativeProject = projects.AddProject(childDirectory);
            var relativeItem = NewItem(projects, relativeProject, id);
            using (var launch = launcher.PlanLaunch(relativeProject, relativeItem, allowResume: false, leaseId: "paths-relative"))
            {
                Assert.Null(launch.Lease);
            }

            var matchingProject = projects.AddProject(scannerDirectory);
            var matchingItem = NewItem(projects, matchingProject, id);
            using (var launch = launcher.PlanLaunch(matchingProject, matchingItem, allowResume: false, leaseId: "paths-relative-match"))
            {
                Assert.NotNull(launch.Lease);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Login_startup_path_change_withholds_a_gated_bare_route()
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-login-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            settings.Current.Terminal.Shell = "/bin/bash";
            Assert.True(server.Start());

            const string id = "pr85-login-path";
            WriteDefinition(catalog, paths, id,
                """{"mode":"claudeConfig","minVersion":"2.0.0"}""",
                Detect("closure-login"));
            var currentDirectory = Path.Combine(root, "current");
            var previousDirectory = Path.Combine(root, "previous");
            var current = WriteInert(currentDirectory, "closure-login");
            _ = WriteInert(previousDirectory, "closure-login");
            UseInstallation(scanner, id, current, "2.5.0");
            UseProfile(settings, id, "closure-login");
            var project = projects.AddProject(root);

            var switchedHome = Directory.CreateDirectory(Path.Combine(root, "switched-home")).FullName;
            File.WriteAllText(Path.Combine(switchedHome, ".bash_profile"),
                $"export PATH=\"{previousDirectory}:/usr/bin:/bin\"\n");
            var switched = NewItem(projects, project, id);
            switched.Launch!.Env = new Dictionary<string, string>
            {
                ["HOME"] = switchedHome,
                ["PATH"] = currentDirectory + ":/usr/bin:/bin",
            };
            using (var launch = launcher.PlanLaunch(project, switched, allowResume: false, leaseId: "login-switched"))
            {
                Assert.Null(launch.Lease);
                Assert.False(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }

            var stableHome = Directory.CreateDirectory(Path.Combine(root, "stable-home")).FullName;
            File.WriteAllText(Path.Combine(stableHome, ".bash_profile"),
                $"export PATH=\"{currentDirectory}:/usr/bin:/bin\"\n");
            var stable = NewItem(projects, project, id);
            stable.Launch!.Env = new Dictionary<string, string>
            {
                ["HOME"] = stableHome,
                ["PATH"] = currentDirectory + ":/usr/bin:/bin",
            };
            using (var launch = launcher.PlanLaunch(project, stable, allowResume: false, leaseId: "login-stable"))
            {
                Assert.NotNull(launch.Lease);
                Assert.True(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_retains_an_unregistered_historical_lease_that_could_split_another_way()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var projects = AppHost.Get<IProjectService>();
        var projectRoot = Directory.CreateTempSubdirectory("octopus-pr85-missing-owner-").FullName;
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
        try
        {
            var project = projects.AddProject(projectRoot);
            AddItemWithId(projects, project, "pair");

            var owned = WriteLegacyPlugin(root, "pair-slot17-plugin");
            var unregisteredPeer = WriteLegacyPlugin(root, "pair-review-slot17-plugin");
            var disjoint = WriteLegacyPlugin(root, "stranger-slot17-plugin");

            injector.CleanupItem("pair");

            Assert.False(Directory.Exists(owned));
            Assert.True(Directory.Exists(unregisteredPeer));
            Assert.True(Directory.Exists(disjoint));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(projectRoot, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_retains_a_deterministic_name_that_collides_with_a_registered_lease()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var projects = AppHost.Get<IProjectService>();
        var projectRoot = Directory.CreateTempSubdirectory("octopus-pr85-name-overlap-").FullName;
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
        try
        {
            var project = projects.AddProject(projectRoot);
            AddItemWithId(projects, project, "pair");
            AddItemWithId(projects, project, "pair-slot17");

            var pairLease = WriteLegacyPlugin(root, "pair-slot17-plugin");
            injector.CleanupItem("pair-slot17");

            Assert.True(Directory.Exists(pairLease));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(projectRoot, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_keeps_another_items_live_claude_config()
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-live-config-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            WriteDefinition(catalog, paths, "pair", """{"mode":"claudeConfig"}""", Detect("claude"));
            UseProfile(settings, "pair", WriteInert(root, "claude"));
            var project = projects.AddProject(root);
            var live = AddItemWithId(projects, project, "pair");
            live.AgentId = "pair";
            AddItemWithId(projects, project, "pair-slot17");

            using var livePlan = launcher.PlanLaunch(project, live, allowResume: false, leaseId: "slot17");
            Assert.NotNull(livePlan.Lease);
            var arguments = string.Join(" ", livePlan.Spec.Arguments);
            Assert.Contains("--mcp-config", arguments, StringComparison.Ordinal);
            var configPath = Path.Combine(paths.CacheDirectory, "collab-mcp", "pair-slot17.json");
            Assert.True(File.Exists(configPath));

            injector.CleanupItem("pair-slot17");

            Assert.True(File.Exists(configPath));
            Assert.Equal(1, server.GetActiveLeaseCount("pair"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private const string LegacyMcpJson = """
        {"mcpServers":{"octopus-collab":{"type":"stdio","command":"/fixture/forwarder","args":["--mcp"],"env":{"OCTOPUS_COLLAB_URL":"${env:OCTOPUS_COLLAB_URL}","OCTOPUS_COLLAB_TOKEN":"${env:OCTOPUS_COLLAB_TOKEN}","OCTOPUS_ITEM_ID":"${env:OCTOPUS_ITEM_ID}"}}}}
        """;

    private const string LegacyPluginJson = """
        {"name":"octopus-collab","version":"1.0.0","mcpServers":"./mcp.json"}
        """;

    private static string WriteLegacyPlugin(string root, string directoryName)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, directoryName)).FullName;
        Directory.CreateDirectory(Path.Combine(directory, ".cursor-plugin"));
        File.WriteAllText(Path.Combine(directory, "mcp.json"), LegacyMcpJson);
        File.WriteAllText(Path.Combine(directory, ".cursor-plugin", "plugin.json"), LegacyPluginJson);
        return directory;
    }

    private static ProjectItem AddItemWithId(IProjectService projects, Project project, string id)
    {
        var item = new ProjectItem
        {
            Id = id,
            Kind = ProjectItemKind.Agent,
            AgentId = "cursor",
            Title = id,
            Surface = AgentSurface.Terminal,
        };
        projects.AddItem(project, item, activate: false);
        return item;
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_recovers_only_unambiguous_leased_plugins()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var projects = AppHost.Get<IProjectService>();
        var projectRoot = Directory.CreateTempSubdirectory("octopus-pr85-cleanup-").FullName;
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
        var external = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "outside-target")).FullName;
        var sentinel = Path.Combine(external, "sentinel.txt");
        File.WriteAllText(sentinel, "retained");
        try
        {
            var project = projects.AddProject(projectRoot);
            AddItemWithId(projects, project, "pair");
            AddItemWithId(projects, project, "pair-review");
            AddItemWithId(projects, project, "stranger");

            var owned = WriteLegacyPlugin(root, "pair-slot17-plugin");
            var peer = WriteLegacyPlugin(root, "pair-review-slot17-plugin");
            var disjoint = WriteLegacyPlugin(root, "stranger-slot17-plugin");

            var ordinary = Path.Combine(root, "pair-ui-plugin");
            Directory.CreateDirectory(ordinary);
            File.WriteAllText(Path.Combine(ordinary, "mcp.json"), """{"mcpServers":{"fixture":{}}}""");

            var mention = Path.Combine(root, "pair-notes-plugin");
            Directory.CreateDirectory(mention);
            File.WriteAllText(Path.Combine(mention, "mcp.json"),
                """{"description":"notes for octopus-collab compatibility","mcpServers":{}}""");

            var directLink = Path.Combine(root, "pair-plugin");
            var leaseLink = Path.Combine(root, "pair-link-plugin");
            var links = !OperatingSystem.IsWindows();
            if (links)
            {
                Directory.CreateSymbolicLink(directLink, external);
                Directory.CreateSymbolicLink(leaseLink, external);
                Directory.CreateSymbolicLink(Path.Combine(owned, "nested-link"), external);
            }

            injector.CleanupItem("pair");

            Assert.False(Directory.Exists(owned));
            Assert.True(Directory.Exists(peer));
            Assert.True(Directory.Exists(disjoint));
            Assert.True(Directory.Exists(ordinary));
            Assert.True(Directory.Exists(mention));
            Assert.Equal("retained", File.ReadAllText(sentinel));
            Assert.NotNull(projects.FindItem("pair-review"));
            if (links)
            {
                Assert.Null(new DirectoryInfo(directLink).LinkTarget);
                Assert.False(Directory.Exists(directLink));
                Assert.NotNull(new DirectoryInfo(leaseLink).LinkTarget);
                Assert.True(Directory.Exists(external));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(external, recursive: true); } catch (IOException) { }
            try { Directory.Delete(projectRoot, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("claude", "null")]
    [InlineData("codex", """{"executables":null}""")]
    public void Malformed_inherited_route_does_not_issue_a_credential(string id, string detectJson)
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-inherited-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            WriteDefinition(catalog, paths, id, capabilityJson: null, detectJson: detectJson);
            var definition = catalog.Find(id)!;
            Assert.True(definition.HasMalformedDetection);
            Assert.Null(definition.CliMcp);

            var project = projects.AddProject(root);
            var item = NewItem(projects, project, id);
            using var launch = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "inherited-malformed");
            Assert.Null(launch.Lease);
            Assert.False(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Valid_legacy_route_still_attaches()
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-valid-legacy-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            WriteDefinition(catalog, paths, "claude", capabilityJson: null, detectJson: Detect("claude"));
            var definition = catalog.Find("claude")!;
            Assert.False(definition.HasMalformedDetection);
            Assert.Null(definition.CliMcp);

            UseProfile(settings, "claude", WriteInert(root, "claude"));
            var project = projects.AddProject(root);
            var item = NewItem(projects, project, "claude");
            using var launch = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "valid-legacy");
            Assert.NotNull(launch.Lease);
            Assert.True(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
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
