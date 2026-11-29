using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.Agents.Accounts;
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
/// C4 account selection: delegate_task resolves a known account through the catalog and account service before it
/// spawns, keeps the account on the launch options, and never exposes account directories or secrets.
/// </summary>
public sealed class CollabAccountSelectionTests
{
    private sealed class TestPaths(string root) : IAppPaths
    {
        public string DataDirectory { get; } = Path.Combine(root, "data");
        public string CacheDirectory { get; } = Path.Combine(root, "cache");
    }

    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public string ReadRecentSummary(int maxTurns = 5) => "(fake summary)";
    }

    private sealed record Fixture(
        Project Project,
        ProjectItem Parent,
        InMemoryAccountStore Store,
        MemorySecretStore Secrets,
        AgentAccountService Accounts,
        string DefaultDir,
        string WorkDir,
        CollabCoordinator Coordinator) : IDisposable
    {
        public void Dispose() => Coordinator.Dispose();
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static Fixture CreateFixture(string prefix, bool withAgy = false)
    {
        var root = Directory.CreateTempSubdirectory(prefix).FullName;
        var home = Path.Combine(root, "home");
        var defaultDir = Path.Combine(root, "default-claude");
        var workDir = Path.Combine(root, "work-claude");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(defaultDir);
        Directory.CreateDirectory(workDir);

        var now = DateTimeOffset.UtcNow;
        var doc = new AccountsDocument
        {
            Accounts =
            [
                new AgentAccountRecord
                {
                    Id = AgentAccountRecord.DefaultId,
                    AgentId = "claude",
                    Label = "Default",
                    Origin = AccountOrigin.Default,
                    Directory = defaultDir,
                    Identity = "default@example.test",
                    CreatedAt = DateTimeOffset.MinValue,
                },
                new AgentAccountRecord
                {
                    Id = "work",
                    AgentId = "claude",
                    Label = "Work",
                    Origin = AccountOrigin.Managed,
                    Directory = workDir,
                    Identity = "work@example.test",
                    CreatedAt = now,
                },
            ],
        };
        if (withAgy)
        {
            doc.Accounts.Add(new AgentAccountRecord
            {
                Id = "personal",
                AgentId = "agy",
                Label = "Personal",
                Origin = AccountOrigin.Managed,
                CreatedAt = now.AddMinutes(-1),
            });
            doc.Accounts.Add(new AgentAccountRecord
            {
                Id = "work",
                AgentId = "agy",
                Label = "Work",
                Origin = AccountOrigin.Managed,
                CreatedAt = now,
            });
            doc.ActiveGlobalAccounts["agy"] = "personal";
        }

        var store = new InMemoryAccountStore(doc);
        var secrets = new MemorySecretStore();
        var accounts = new AgentAccountService(store, new TestPaths(root), secrets, new ShellCommandBuilder(), home: home);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(root);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            accounts: accounts);

        return new Fixture(project, parent, store, secrets, accounts, defaultDir, workDir, coordinator);
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegate_task_selects_a_known_env_account_and_the_launch_resolves_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-");
        var projects = AppHost.Get<IProjectService>();

        var response = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Run the review.", ["surface"] = "gui", ["account"] = "work" },
            ct));
        Assert.Null(response["isError"]);
        Assert.Equal("work", response["account_id"]!.GetValue<string>());
        Assert.Equal("Work", response["account_label"]!.GetValue<string>());

        var child = projects.FindItem(response["session_id"]!.GetValue<string>())!;
        Assert.Equal("work", child.Launch?.AccountId);

        var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
        var resolved = fixture.Accounts.Resolve(
            definition,
            AppHost.Get<ISettingsStore>().Current.Agents.ProfileOf("claude"),
            fixture.Project,
            child.Launch);
        Assert.Equal("work", resolved.Account?.Id);
        Assert.Equal(fixture.WorkDir, resolved.Environment?["CLAUDE_CONFIG_DIR"]);

        // The response names the account; it never carries the directory or any credential material.
        var json = response.ToJsonString();
        Assert.DoesNotContain(fixture.WorkDir, json, StringComparison.Ordinal);
        Assert.DoesNotContain("credential", json, StringComparison.OrdinalIgnoreCase);

        // The terminal surface receives the same launch option; ItemLaunchService resolves it the same way.
        var terminal = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Run the terminal review.", ["surface"] = "terminal", ["account"] = "work" },
            ct));
        var terminalChild = projects.FindItem(terminal["session_id"]!.GetValue<string>())!;
        Assert.Equal(AgentSurface.Terminal, terminalChild.Surface);
        Assert.Equal("work", terminalChild.Launch?.AccountId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Unknown_and_inapplicable_accounts_are_rejected_before_spawning()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-reject-");
        var projects = AppHost.Get<IProjectService>();

        var unknown = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Unknown account.", ["account"] = "missing" },
            ct);
        Assert.True(unknown["isError"]?.GetValue<bool>());
        Assert.Contains("missing", unknown["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
        Assert.Empty(fixture.Coordinator.GetThreadsForItem(fixture.Parent.Id));
        Assert.DoesNotContain(projects.FindProjectOf(fixture.Parent.Id)!.Items, i => i.ParentItemId == fixture.Parent.Id);

        // gemini declares no account capability, so an account selection is inapplicable even if the id exists.
        var inapplicable = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "gemini", ["goal"] = "Unsupported account.", ["account"] = "work" },
            ct);
        Assert.True(inapplicable["isError"]?.GetValue<bool>());
        Assert.Contains("does not support account", inapplicable["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Selected_global_keyring_account_is_switched_before_the_delegate_starts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-agy-", withAgy: true);
        await fixture.Secrets.SetAsync("Octopus/accounts/agy", "work", "cred-agy-work");

        var response = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "agy", ["goal"] = "Check the UI.", ["surface"] = "gui", ["account"] = "work" },
            ct));
        Assert.Null(response["isError"]);
        Assert.Equal("work", response["account_id"]!.GetValue<string>());
        Assert.Equal("work", fixture.Accounts.GetActiveGlobalAccountId("agy"));

        var child = AppHost.Get<IProjectService>().FindItem(response["session_id"]!.GetValue<string>())!;
        Assert.Equal("work", child.Launch?.AccountId);
        Assert.DoesNotContain("cred-agy-work", response.ToJsonString(), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Existing_session_identity_rejects_a_different_account_and_accepts_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-existing-");
        var projects = AppHost.Get<IProjectService>();
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Worker",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { AccountId = "work" },
        };
        projects.AddItem(fixture.Project, worker, activate: false);
        fixture.Coordinator.RegisterGuiSession(new RecordingBridge(worker.Id, "claude", worker.Title, fixture.Project.Path));

        var own = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Keep the same identity.", ["account"] = "work" },
            ct));
        Assert.Null(own["isError"]);
        Assert.True(own["reused_existing_session"]!.GetValue<bool>());
        Assert.Equal("work", own["account_id"]!.GetValue<string>());

        var different = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Try to switch.", ["account"] = "default" },
            ct);
        Assert.True(different["isError"]?.GetValue<bool>());
        Assert.Contains("already", different["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Single(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegation_without_an_account_keeps_the_default_selection()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-default-");
        var response = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Use the default.", ["surface"] = "gui" },
            ct));
        Assert.Null(response["isError"]);
        Assert.Null(response["account_id"]);
        var child = AppHost.Get<IProjectService>().FindItem(response["session_id"]!.GetValue<string>())!;
        Assert.Null(child.Launch?.AccountId);

        var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
        var resolved = fixture.Accounts.Resolve(
            definition,
            AppHost.Get<ISettingsStore>().Current.Agents.ProfileOf("claude"),
            fixture.Project,
            child.Launch);
        Assert.Equal(AgentAccountRecord.DefaultId, resolved.Account?.Id);
    }
}
