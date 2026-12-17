using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class PluginProjectAdminAndBotBindingTests : IDisposable
{
    private readonly string _sandboxRoot;

    public PluginProjectAdminAndBotBindingTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"octopus-373-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandboxRoot))
            {
                Directory.Delete(_sandboxRoot, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [AvaloniaFact, FreshApp]
    public async Task CreateInAuthorizedRoot_CreatesBackgroundProjectIdempotentlyWithoutSwitchingFocus()
    {
        var projects = AppHost.Get<IProjectService>();
        var bots = AppHost.Get<IBotService>();
        var initialDir = Path.Combine(_sandboxRoot, "current-workspace");
        Directory.CreateDirectory(initialDir);
        var current = projects.AddProject(initialDir, "Current Workspace");
        projects.SetCurrent(current.Id);
        Assert.False(bots.IsBotMode);

        var authorizedRoot = Path.Combine(_sandboxRoot, "authorized-parent");
        Directory.CreateDirectory(authorizedRoot);
        var outsideDir = Path.Combine(_sandboxRoot, "outside-secret");
        Directory.CreateDirectory(outsideDir);
        var escapingLink = Path.Combine(authorizedRoot, "link-out");
        var brokenEscapingLink = Path.Combine(authorizedRoot, "broken-link-out");
        Directory.CreateSymbolicLink(escapingLink, outsideDir);
        Directory.CreateSymbolicLink(brokenEscapingLink, Path.Combine(_sandboxRoot, "does-not-exist-outside"));

        const string pluginId = "test.project-admin-full";
        InstallPlugin(pluginId, botsLevel: "write", externalWriteRoot: authorizedRoot);
        var manager = AppHost.Get<PluginManager>();
        var ct = TestContext.Current.CancellationToken;
        await manager.StartAsync();

        var roots = RequireValue(await RunCall(manager, pluginId, "authorizedRoots", new JsonObject(), ct)).AsArray();
        Assert.Single(roots);
        Assert.Equal(PackagePath.RealPath(authorizedRoot), roots[0]!["root"]!.GetValue<string>());

        var created = RequireValue(await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = authorizedRoot,
            ["relativeDir"] = "team/service-a",
            ["name"] = "Service A",
            ["idempotencyKey"] = "proj-1",
        }, ct)).AsObject();

        Assert.True(created["created"]!.GetValue<bool>());
        var createdId = created["projectId"]!.GetValue<string>();
        var createdPath = created["path"]!.GetValue<string>();
        Assert.Equal(PackagePath.RealPath(Path.Combine(authorizedRoot, "team", "service-a")), createdPath);
        Assert.True(Directory.Exists(createdPath));
        // Background creation never steals the active project or switches into Bot mode.
        Assert.Equal(current.Id, projects.Current?.Id);
        Assert.False(bots.IsBotMode);

        // Identical replay returns identical payload without duplicating the project.
        var countBeforeReplay = projects.Projects.Count;
        var replayed = RequireValue(await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = authorizedRoot,
            ["relativeDir"] = "team/service-a",
            ["name"] = "Service A",
            ["idempotencyKey"] = "proj-1",
        }, ct)).AsObject();
        Assert.Equal(createdId, replayed["projectId"]!.GetValue<string>());
        Assert.Equal(createdPath, replayed["path"]!.GetValue<string>());
        Assert.Equal(countBeforeReplay, projects.Projects.Count);

        // Parameter mismatch for existing idempotencyKey fails loudly.
        var idempotencyConflict = (await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = authorizedRoot,
            ["relativeDir"] = "team/service-a",
            ["name"] = "Different Name",
            ["idempotencyKey"] = "proj-1",
        }, ct))!.AsObject();
        Assert.Equal("IdempotencyConflict", idempotencyConflict["errorCode"]!.GetValue<string>());

        // New key targeting an already registered directory -> DirectoryInUse.
        var dirInUse = (await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = authorizedRoot,
            ["relativeDir"] = "team/service-a",
            ["name"] = "Another Name",
            ["idempotencyKey"] = "proj-2",
        }, ct))!.AsObject();
        Assert.Equal("DirectoryInUse", dirInUse["errorCode"]!.GetValue<string>());

        // Case-insensitive name collision on a different folder -> NameConflict.
        var nameConflict = (await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = authorizedRoot,
            ["relativeDir"] = "team/service-b",
            ["name"] = "service a",
            ["idempotencyKey"] = "proj-3",
        }, ct))!.AsObject();
        Assert.Equal("NameConflict", nameConflict["errorCode"]!.GetValue<string>());

        // Symlink escapes and relative traversal are rejected cleanly.
        var liveEscape = (await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = authorizedRoot,
            ["relativeDir"] = "link-out/sub",
            ["name"] = "Escape Live",
            ["idempotencyKey"] = "proj-esc-1",
        }, ct))!.AsObject();
        Assert.Equal("SymlinkEscape", liveEscape["errorCode"]!.GetValue<string>());

        var brokenEscape = (await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = authorizedRoot,
            ["relativeDir"] = "broken-link-out/sub",
            ["name"] = "Escape Broken",
            ["idempotencyKey"] = "proj-esc-2",
        }, ct))!.AsObject();
        Assert.Equal("SymlinkEscape", brokenEscape["errorCode"]!.GetValue<string>());

        var traversal = (await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = authorizedRoot,
            ["relativeDir"] = "../outside",
            ["name"] = "Traversal",
            ["idempotencyKey"] = "proj-trav",
        }, ct))!.AsObject();
        Assert.Equal("InvalidPath", traversal["errorCode"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task RevokedPickedRoot_StopsProjectCreationAndReplays()
    {
        var projects = AppHost.Get<IProjectService>();
        var currentDir = Path.Combine(_sandboxRoot, "current");
        Directory.CreateDirectory(currentDir);
        projects.AddProject(currentDir, "Current");

        var pickedRoot = Path.Combine(_sandboxRoot, "picked-parent");
        Directory.CreateDirectory(pickedRoot);

        const string pluginId = "test.picked-admin";
        InstallPlugin(pluginId, botsLevel: "read", externalWriteRoot: null);
        var manager = AppHost.Get<PluginManager>();
        var ct = TestContext.Current.CancellationToken;
        await manager.StartAsync();

        var host = Assert.Single(manager.Hosts, h => h.Id == pluginId);
        AppHost.Get<IPickedPathGrants>().Grant(host, pickedRoot, folder: true, writable: true);

        var ok = RequireValue(await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = pickedRoot,
            ["relativeDir"] = "picked-proj",
            ["name"] = "Picked Project",
            ["idempotencyKey"] = "pick-1",
        }, ct)).AsObject();
        Assert.True(ok["created"]!.GetValue<bool>());

        // Revoke the picked folder grant while plugin is running.
        AppHost.Get<IPluginStateStore>().Update(d => d.Find(pluginId)?.PathGrants.Clear());

        var afterRevoke = (await RunCall(manager, pluginId, "create", new JsonObject
        {
            ["parentDir"] = pickedRoot,
            ["relativeDir"] = "picked-proj",
            ["name"] = "Picked Project",
            ["idempotencyKey"] = "pick-1",
        }, ct))!.AsObject();
        Assert.Equal("PermissionDenied", afterRevoke["errorCode"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task BindProject_RequiresBotsWrite_InheritsSafeDefaults_AndRefusesReusingOtherBots()
    {
        var projects = AppHost.Get<IProjectService>();
        var bots = AppHost.Get<IBotService>();

        var mainDir = Path.Combine(_sandboxRoot, "main-proj");
        var root = Path.Combine(_sandboxRoot, "workspace-root");
        var otherBotDir = Path.Combine(_sandboxRoot, "other-bot-dir");
        Directory.CreateDirectory(mainDir);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(otherBotDir);
        var mainProj = projects.AddProject(mainDir, "Main Project");
        projects.SetCurrent(mainProj.Id);

        var otherBot = bots.CreateBot(new NewBotRequest("Other Bot", "", "#5b5bd6", "blank", null, WorkingDirectory: otherBotDir, Activate: false));
        Assert.False(bots.IsBotMode);

        const string readOnlyBotsPlugin = "test.bots-readonly";
        const string fullPlugin = "test.bots-writer";
        InstallPlugin(readOnlyBotsPlugin, botsLevel: "read", externalWriteRoot: root);
        InstallPlugin(fullPlugin, botsLevel: "write", externalWriteRoot: root);

        var manager = AppHost.Get<PluginManager>();
        var ct = TestContext.Current.CancellationToken;
        await manager.StartAsync();

        var createdProj = RequireValue(await RunCall(manager, fullPlugin, "create", new JsonObject
        {
            ["parentDir"] = root,
            ["relativeDir"] = "bot-target",
            ["name"] = "Bot Target",
            ["idempotencyKey"] = "bp-proj",
        }, ct)).AsObject();
        var targetProjectId = createdProj["projectId"]!.GetValue<string>();
        var targetProjectPath = createdProj["path"]!.GetValue<string>();

        // Read-only bots permission cannot bind or create Bots.
        var deniedBind = (await RunCall(manager, readOnlyBotsPlugin, "bindBot", new JsonObject
        {
            ["projectId"] = targetProjectId,
            ["idempotencyKey"] = "b-denied",
            ["create"] = new JsonObject { ["templateId"] = "pr" },
        }, ct))!.AsObject();
        Assert.Equal("PermissionDenied", deniedBind["errorCode"]!.GetValue<string>());

        // Trying to hijack another project's Bot fails with BotInUse.
        var hijackBot = (await RunCall(manager, fullPlugin, "bindBot", new JsonObject
        {
            ["projectId"] = targetProjectId,
            ["idempotencyKey"] = "b-hijack",
            ["botId"] = otherBot.Id,
        }, ct))!.AsObject();
        Assert.Equal("BotInUse", hijackBot["errorCode"]!.GetValue<string>());

        // Trying to escalate channel permission to "auto" is refused.
        var escalate = (await RunCall(manager, fullPlugin, "bindBot", new JsonObject
        {
            ["projectId"] = targetProjectId,
            ["idempotencyKey"] = "b-auto",
            ["create"] = new JsonObject { ["templateId"] = "pr" },
            ["channel"] = new JsonObject
            {
                ["providerId"] = "acme.im/telegram",
                ["permission"] = "auto",
            },
        }, ct))!.AsObject();
        Assert.Equal("PermissionDenied", escalate["errorCode"]!.GetValue<string>());

        // Approved template check.
        var badTemplate = (await RunCall(manager, fullPlugin, "bindBot", new JsonObject
        {
            ["projectId"] = targetProjectId,
            ["idempotencyKey"] = "b-badtpl",
            ["create"] = new JsonObject { ["templateId"] = "octopus-default" },
        }, ct))!.AsObject();
        Assert.Equal("InvalidTemplate", badTemplate["errorCode"]!.GetValue<string>());

        // Valid template creation + safe channel binding runs in background with conservative defaults.
        var botCountBefore = bots.Bots.Count;
        var bindRes = RequireValue(await RunCall(manager, fullPlugin, "bindBot", new JsonObject
        {
            ["projectId"] = targetProjectId,
            ["idempotencyKey"] = "b-ok",
            ["create"] = new JsonObject { ["templateId"] = "pr", ["name"] = "Dedicated PR Bot" },
            ["channel"] = new JsonObject
            {
                ["providerId"] = "acme.im/feishu",
                ["displayName"] = "Feishu",
                ["accountId"] = "app-1",
                ["permission"] = "read_only",
            },
        }, ct)).AsObject();

        var botId = bindRes["botId"]!.GetValue<string>();
        var bindingId = bindRes["bindingId"]!.GetValue<string>();
        var channelId = bindRes["channelBindingId"]!.GetValue<string>();
        Assert.True(bindRes["created"]!.GetValue<bool>());
        Assert.Equal(targetProjectId, bindRes["projectId"]!.GetValue<string>());
        Assert.Equal(targetProjectPath, bindRes["workingDirectory"]!.GetValue<string>());
        Assert.Equal(botCountBefore + 1, bots.Bots.Count);
        Assert.False(bots.IsBotMode);
        Assert.Equal(mainProj.Id, projects.Current?.Id);

        var createdBot = bots.Bots.Single(b => b.Id == botId);
        Assert.Equal("Dedicated PR Bot", createdBot.Name);
        Assert.Equal(targetProjectPath, createdBot.WorkingDirectory);
        Assert.Equal("same_as_chat", createdBot.PermissionMode);
        Assert.False(createdBot.LookAroundEnabled);
        Assert.False(createdBot.TidyUpMemoryEnabled);
        Assert.Empty(createdBot.Schedules);
        var boundChannel = Assert.Single(createdBot.Channels);
        Assert.Equal(channelId, boundChannel.Id);
        Assert.Equal(ChannelPermissions.ReadOnly, boundChannel.Permission);

        // Idempotent replay returns identical binding without creating another Bot or channel.
        var bindReplay = RequireValue(await RunCall(manager, fullPlugin, "bindBot", new JsonObject
        {
            ["projectId"] = targetProjectId,
            ["idempotencyKey"] = "b-ok",
            ["create"] = new JsonObject { ["templateId"] = "pr", ["name"] = "Dedicated PR Bot" },
            ["channel"] = new JsonObject
            {
                ["providerId"] = "acme.im/feishu",
                ["displayName"] = "Feishu",
                ["accountId"] = "app-1",
                ["permission"] = "read_only",
            },
        }, ct)).AsObject();
        Assert.Equal(bindingId, bindReplay["bindingId"]!.GetValue<string>());
        Assert.Equal(botId, bindReplay["botId"]!.GetValue<string>());
        Assert.Equal(channelId, bindReplay["channelBindingId"]!.GetValue<string>());
        Assert.Equal(botCountBefore + 1, bots.Bots.Count);
    }

    private static async Task<JsonNode?> RunCall(PluginManager manager, string pluginId, string mode, JsonObject payload, CancellationToken ct) =>
        await manager.ExecuteCommandAsync($"{pluginId}.run", new JsonArray { (JsonNode)mode, (JsonNode)payload }, ct);

    private static JsonNode RequireValue(JsonNode? node)
    {
        var obj = Assert.IsType<JsonObject>(node);
        Assert.True(obj.ContainsKey("value") && obj["value"] is not null, $"Call returned error: {obj.ToJsonString()}");
        return obj["value"]!;
    }

    private static void InstallPlugin(string id, string botsLevel, string? externalWriteRoot)
    {
        var directory = AppHost.Get<PluginPaths>().PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);

        var fsSection = externalWriteRoot is null
            ? ""
            : $$"""
                "fs": {
                  "external": [{ "path": {{JsonValue.Create(externalWriteRoot)!.ToJsonString()}}, "access": "readwrite", "reason": "Create projects" }]
                },
                """;

        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            {
              "schema": 1,
              "id": "{{id}}",
              "name": "{{id}}",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.9.0" },
              "main": "main.js",
              "activation": ["onCommand:{{id}}.run"],
              "permissions": {
                {{fsSection}}
                "projectAdmin": "write",
                "bots": "{{botsLevel}}"
              },
              "contributes": { "commands": [{ "id": "{{id}}.run", "title": "Run project admin test" }] }
            }
            """);

        File.WriteAllText(Path.Combine(directory, "main.js"), $$"""
            import { bots, commands, projects } from 'octopus';

            export function activate(ctx) {
              ctx.subscriptions.push(commands.register('{{id}}.run', async (mode, payload) => {
                try {
                  if (mode === 'authorizedRoots') return { value: await projects.authorizedRoots() };
                  if (mode === 'create') return { value: await projects.createInAuthorizedRoot(payload) };
                  if (mode === 'templates') return { value: await bots.templates() };
                  if (mode === 'bindBot') return { value: await bots.bindProject(payload) };
                  throw new Error('Unknown mode: ' + mode);
                } catch (e) {
                  return { errorCode: e?.code || 'Error', message: e?.message || String(e) };
                }
              }));
            }
            """);

        var grants = new Dictionary<string, string>
        {
            ["projectAdmin"] = "write",
            ["bots"] = botsLevel,
        };
        if (externalWriteRoot is not null)
        {
            grants["fs.external"] = externalWriteRoot;
        }

        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            Grants = grants,
        });
    }
}
