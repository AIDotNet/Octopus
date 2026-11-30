using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

/// <summary>
/// A stopped tab is started again from its saved launch options, where the per-tab environment is applied after the
/// account and profile environments. Waking it must not report an account whose configuration directory the process
/// will not use.
/// </summary>
public sealed class CollabAccountColdLaunchTests
{
    private sealed class Run : IDisposable
    {
        private readonly Action<IServiceCollection>? _original = AppHost.ConfigureOverrides;

        public IProjectService Projects => AppHost.Get<IProjectService>();
        public CollabCoordinator Coordinator => AppHost.Get<CollabCoordinator>();
        public AgentProfile Profile => AppHost.Get<ISettingsStore>().Current.Agents.Profiles["claude"];
        public Project Project { get; }
        public ProjectItem Parent { get; }
        public string Root { get; }
        public string Work { get; }
        public string Personal { get; }

        public Run()
        {
            AppHost.ConfigureOverrides = services =>
            {
                _original?.Invoke(services);
                services.Replace(ServiceDescriptor.Singleton<IProviderStore>(new InMemoryProviderStore()));
            };
            TestApp.Fresh();
            Assert.IsType<InMemoryAccountStore>(AppHost.Get<IAccountStore>());
            Assert.IsType<MemorySecretStore>(AppHost.Get<ISecretStore>());

            Root = Directory.CreateDirectory(AppHost.Get<IAppPaths>().CacheDirectory).FullName;
            Work = Directory.CreateDirectory(Path.Combine(Root, "account-work")).FullName;
            Personal = Directory.CreateDirectory(Path.Combine(Root, "account-personal")).FullName;
            AppHost.Get<IAccountStore>().Update(doc =>
            {
                foreach (var (id, directory, origin) in new[]
                         {
                             ("default", Root, AccountOrigin.Default),
                             ("work", Work, AccountOrigin.External),
                             ("personal", Personal, AccountOrigin.External),
                         })
                {
                    doc.Accounts.Add(new()
                    {
                        AgentId = "claude",
                        Id = id,
                        Label = id,
                        Directory = directory,
                        Identity = id + "@example.invalid",
                        Origin = origin,
                    });
                }
            });
            AppHost.Get<IProviderStore>().Update(doc => doc.Providers.Add(new()
            {
                Id = "offline",
                Name = "Offline",
                BaseUrl = "http://127.0.0.1:1/unused",
                Protocol = ProviderProtocol.Anthropic,
            }));
            AppHost.Get<ISettingsStore>().Update(s =>
            {
                s.Agents.Profiles["claude"] = new AgentProfile { DefaultAccountId = "personal" };
                s.Agents.UseSystemProxy = false;
                s.Agents.Collab.DefaultIsolation = CollabIsolationMode.Shared;
            });
            Project = Projects.AddProject(Directory.CreateDirectory(Path.Combine(Root, "project")).FullName);
            Parent = new() { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Owner", Surface = AgentSurface.Gui };
            Projects.AddItem(Project, Parent);
        }

        public Task<JsonObject> Call(string surface, string target)
        {
            var rpc = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "delegate_task",
                    ["arguments"] = new JsonObject
                    {
                        ["target"] = target,
                        ["goal"] = "Review the existing tab.",
                        ["surface"] = surface,
                        ["isolation"] = "shared",
                        ["account"] = "work",
                    },
                },
            };
            return CallRpc(rpc);
        }

        private async Task<JsonObject> CallRpc(JsonObject rpc)
        {
            var reply = await Coordinator.Server.HandleRpcPayloadAsync(Parent.Id, rpc.ToJsonString(), TestContext.Current.CancellationToken);
            return JsonNode.Parse(reply!)!["result"]!.AsObject();
        }

        public void Dispose()
        {
            TestApp.Dispose();
            AppHost.ConfigureOverrides = _original;
        }
    }

    private static bool Error(JsonObject result) => (bool?)result["isError"] == true;

    private static JsonObject Body(JsonObject result) =>
        JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject();

    private static IReadOnlyDictionary<string, string> LaunchEnvironment(string surface)
    {
        if (surface == "gui")
        {
            var recorder = AppHost.Get<FakeAcpSessionFactory>();
            Assert.True(Frames.Until(() => recorder.Created.Count > 0, milliseconds: 5000), "ACP launch was not recorded");
            return recorder.Created.Last().Plan.Environment;
        }
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        Assert.True(Frames.Until(() => factory.Started.Count > 0, milliseconds: 5000), "PTY launch was not recorded");
        return factory.Started.Last().Environment;
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", false)]
    [InlineData("terminal", false)]
    [InlineData("gui", true)]
    [InlineData("terminal", true)]
    public async Task Stopped_tab_config_directory_must_match_the_receipted_account(string surface, bool conflicting)
    {
        using var run = new Run();
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = conflicting ? run.Personal : run.Work },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call(surface, item.Id);
        if (Error(result))
        {
            Assert.True(conflicting);
            Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
            Assert.Empty(run.Coordinator.GetThreadsForItem(run.Parent.Id));
            return;
        }

        var body = Body(result);
        Assert.False(conflicting);
        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(run.Work, LaunchEnvironment(surface).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
        Assert.Single(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_definition_environment_is_checked_after_a_matched_tab_override()
    {
        using var run = new Run();
        // The GUI launch resolver applies the definition's ACP environment after the per-tab override.
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Personal;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Work },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call("gui", item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Cold_tab_relative_directory_is_resolved_from_the_child_working_directory(string surface)
    {
        using var run = new Run();
        var previous = Environment.CurrentDirectory;
        try
        {
            // The old process-relative comparison would resolve this against the app root and accept the work account.
            // The child launches in the project folder, where the same relative name is a different directory.
            Environment.CurrentDirectory = run.Root;
            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Existing",
                Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
                Launch = new AgentLaunchOptions
                {
                    AccountId = "work",
                    Env = new() { ["CLAUDE_CONFIG_DIR"] = Path.GetFileName(run.Work) },
                },
            };
            run.Projects.AddItem(run.Project, item, activate: false);

            var result = await run.Call(surface, item.Id);

            Assert.True(Error(result));
            Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Cold_tab_trailing_space_selects_a_different_directory(string surface)
    {
        using var run = new Run();
        var spaced = Directory.CreateDirectory(run.Work + " ").FullName;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = spaced },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call(surface, item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Cold_tab_stronger_tab_value_overrides_a_different_profile_value(string surface)
    {
        using var run = new Run();
        run.Profile.Env["CLAUDE_CONFIG_DIR"] = run.Personal;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Work },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var body = Body(await run.Call(surface, item.Id));

        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(run.Work, LaunchEnvironment(surface).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_stronger_acp_value_overrides_a_different_tab_value()
    {
        using var run = new Run();
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Work;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Personal },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var body = Body(await run.Call("gui", item.Id));

        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(run.Work, LaunchEnvironment("gui").GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_has_no_acp_overlay_and_refuses_the_weaker_tab_value()
    {
        using var run = new Run();
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Work;
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Existing",
            Surface = AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = run.Personal },
            },
        };
        run.Projects.AddItem(run.Project, item, activate: false);

        var result = await run.Call("terminal", item.Id);

        Assert.True(Error(result));
        Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui", true)]
    [InlineData("terminal", false)]
    public async Task Fresh_named_target_respects_the_resolved_surface_environment(string surface, bool refused)
    {
        using var run = new Run();
        AppHost.Get<IAgentCatalog>().Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"] = run.Personal;

        var result = await run.Call(surface, "claude");

        if (refused)
        {
            Assert.True(Error(result));
            Assert.Contains("configuration directory", (string)result["content"]![0]!["text"]!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Coordinator.GetTasksForItem(run.Parent.Id));
            return;
        }
        var body = Body(result);
        Assert.Equal("work", (string?)body["account_id"]);
        Assert.Equal(run.Work, LaunchEnvironment(surface).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }
}
