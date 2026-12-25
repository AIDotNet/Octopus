using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.App.Composition;
using Octopus.App.Fleet;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Xunit;
using static Octopus.App.Tests.CollabHeadlessAttachRegressionTests;

namespace Octopus.App.Tests;

/// <summary>Tasks the device workbench starts on this computer, with the real runtime, a real repository and a made-up agent.</summary>
public sealed class FleetTaskTests
{
    [Fact]
    public async Task Task_on_a_new_branch_is_answered_merged_and_cleaned_without_opening_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = await App.StartAsync(ct);
        app.OnPrompt = async (session, _, token) =>
        {
            var answer = await session.Callbacks.OnPermissionRequest!(Question, token);
            await File.WriteAllTextAsync(Path.Combine(app.Tasks.Single().WorkingDirectory!, "result.txt"), answer, token);
            session.Emit(new AcpTextDeltaEvent("assistant", "Wrote the **result**.", null));
        };

        Assert.Null(await app.SendAsync("Write the result\nand nothing else", inPlace: false, ct));

        var item = Assert.Single(app.Tasks);
        var workspace = Assert.Single(app.Project.Workspaces);
        Assert.Equal(("Write the result", workspace.Id, true), (item.Title, item.WorkspaceId, item.TabClosed));
        Assert.NotEqual(app.Directory, workspace.Path);
        WaitUntil(() => app.Task?.State == FleetTaskState.NeedsApproval, ct);
        // The user is still where they were.
        Assert.Null(app.Runtime.FindHeadlessAgentSession(item.Id));
        Assert.Null(app.Runtime.FindAgentSession(item.Id));

        var approval = Assert.Single(await app.Runtime.ReadApprovalsAsync(app.Task!, ct));
        Assert.Equal("Run dotnet test", approval.Title);
        Assert.Null(await app.Runtime.AnswerApprovalAsync(app.Task!, approval, allow: true));
        WaitUntil(() => app.Task?.State == FleetTaskState.ToMerge, ct);
        Assert.Equal("Wrote the **result**.", await app.Runtime.ReadOutputAsync(app.Task!, ct));
        Assert.False(File.Exists(Path.Combine(app.Directory, "result.txt")));
        await app.Runtime.PollFleetAsync(ct);
        Assert.Equal(FleetTaskState.ToMerge, app.Task!.State);

        // The agent left its file uncommitted; merging commits it first.
        var merge = app.Runtime.MergeWorkAsync(app.Task);
        WaitUntil(() => app.Runtime.Dialogs.IsOpen, ct);
        app.Runtime.Dialogs.Complete(true);
        Assert.Null(await merge);
        Assert.Equal("allow_once", await File.ReadAllTextAsync(Path.Combine(app.Directory, "result.txt"), ct));
        Assert.Equal(FleetTaskState.Done, app.Task!.State);

        var clean = app.Runtime.CleanWorkAsync(app.Task);
        WaitUntil(() => app.Runtime.Dialogs.IsOpen, ct);
        app.Runtime.Dialogs.Complete(true);
        await clean;
        Assert.Null(app.Task);
        Assert.Empty(app.Project.Workspaces);
        Assert.False(Directory.Exists(workspace.Path));
        Assert.DoesNotContain("session/", LiveRuntimeTestHost.RunGit(app.Directory, "branch"), StringComparison.Ordinal);
        Assert.Empty(app.Runtime.Settings.Current.Fleet.SentTasks);
    }

    [Fact]
    public async Task Task_in_the_project_folder_takes_a_follow_up_and_is_dismissed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = await App.StartAsync(ct);
        Assert.Null(await app.SendAsync("Look around", inPlace: true, ct));
        Assert.Empty(app.Project.Workspaces);
        WaitUntil(() => app.Task?.State == FleetTaskState.Finished, ct);
        Assert.Equal("Echo: Look around", await app.Runtime.ReadOutputAsync(app.Task!, ct));

        Assert.Null(await app.Runtime.SendFollowUpAsync(app.Task!, "Again"));
        WaitUntil(() => app.Agents.LastSession!.CompletedPromptCount == 2 && app.Task?.State == FleetTaskState.Finished, ct);
        Assert.Equal(1, app.Agents.CreateCount);
        Assert.Equal(["Look around", "Again"], app.Agents.LastSession!.Prompts);

        await app.Runtime.CleanWorkAsync(app.Task!);
        Assert.Null(app.Task);
        // The session is the user's; only the card is gone.
        Assert.Single(app.Tasks);
    }

    [Fact]
    public async Task Task_dispatch_forwards_model_and_attachments_to_local_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = await App.StartAsync(ct);
        var imagePath = Path.Combine(app.Directory, "shot.png");
        await File.WriteAllBytesAsync(imagePath, [0x89, 0x50, 0x4E, 0x47], ct);

        Assert.Null(await app.Runtime.DispatchAsync(
            new FleetDispatch(DeviceKeys.Local, app.Project.Id, "claude", PermissionModes.Default, "Check screenshot", null, InPlace: true, ModelId: "claude-opus-4-6", Attachments: [imagePath]),
            ct));

        var item = Assert.Single(app.Tasks);
        Assert.Equal("claude-opus-4-6", item.Launch?.Model);
        Assert.True(item.Launch?.ModelPinned);
        WaitUntil(() => app.Task?.State == FleetTaskState.Finished, ct);
        Assert.Contains(app.Agents.LastSession!.Prompts, static p => p.Contains("Check screenshot", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Task_that_cannot_start_leaves_nothing_behind()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = await App.StartAsync(ct, isRepository: false);
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.FleetDispatchNoGit, app.Project.Name), await app.SendAsync("Go", inPlace: false, ct));
        Assert.False(string.IsNullOrEmpty(await app.SendAsync("Go", inPlace: true, ct, agent: "no-such-agent")));
        Assert.Empty(app.Tasks);
        Assert.Empty(app.Project.Workspaces);
        Assert.Empty(app.Runtime.Settings.Current.Fleet.SentTasks);
        Assert.Equal(0, app.Agents.CreateCount);
    }

    [Fact]
    public async Task Task_whose_agent_does_not_start_is_shown_as_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = await App.StartAsync(ct);
        app.Agents.OnCreate = static _ => throw new InvalidOperationException("The agent is broken.");
        Assert.Null(await app.SendAsync("Go", inPlace: true, ct));
        WaitUntil(() => app.Task?.State == FleetTaskState.Failed, ct);
    }

    [Fact]
    public void Last_answer_is_the_newest_thing_said_after_the_last_question()
    {
        static AcpEntryMessage Said(string kind, string? text, string? note = null) =>
            new() { Kind = kind, Text = text, Notes = note is null ? null : [new AcpWorkNoteMessage { Text = note }] };

        Assert.Null(AwWorkbenchRuntime.LastAnswer([]));
        Assert.Equal("b", AwWorkbenchRuntime.LastAnswer([Said(AcpEntryKinds.User, "q"), Said(AcpEntryKinds.Assistant, "a"), Said(AcpEntryKinds.Assistant, "b")]));
        Assert.Equal("reading", AwWorkbenchRuntime.LastAnswer([Said(AcpEntryKinds.User, "q"), Said(AcpEntryKinds.Assistant, "", "reading")]));
        Assert.Null(AwWorkbenchRuntime.LastAnswer([Said(AcpEntryKinds.Assistant, "old"), Said(AcpEntryKinds.User, "q")]));
    }

    private static AcpPermissionRequest Question => new()
    {
        ToolCall = new AcpToolCallUpdate { ToolCallId = "perm-1", Title = "Run dotnet test", Command = "dotnet test", Kind = "execute" },
        Options =
        [
            new AcpPermissionOption { OptionId = "allow_once", Name = "Allow once", Kind = "allow_once" },
            new AcpPermissionOption { OptionId = "reject_once", Name = "Deny", Kind = "reject_once" },
        ],
    };

    private sealed class GitLocator(IExecutableLocator real, IExecutableLocator agents) : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) =>
            (Path.GetFileNameWithoutExtension(name) == "git" ? real : agents).FindAll(name, pathVariable);
    }

    private sealed class App : IDisposable
    {
        private readonly CollabHeadlessAttachRegressionTests.IsolatedHostEnv _env = new();

        public RecordingAcpSessionFactory Agents { get; } = new();

        public Func<FakeAcpSession, string, CancellationToken, Task>? OnPrompt { get; set; }

        public AwWorkbenchRuntime Runtime { get; private set; } = null!;

        public Project Project { get; private set; } = null!;

        public string Directory { get; private set; } = "";

        public IReadOnlyList<ProjectItem> Tasks => [.. Project.Items.Where(static i => i.Kind == ProjectItemKind.Agent)];

        public FleetTask? Task => Runtime.ReadFleet().Tasks.SingleOrDefault();

        public static async Task<App> StartAsync(CancellationToken cancellationToken, bool isRepository = true)
        {
            var app = new App();
            app.Agents.OnCreate = session =>
            {
                if (app.OnPrompt is { } prompt)
                {
                    session.NextPromptHandler = async (text, _, token) =>
                    {
                        await prompt(session, text, token);
                        return new AcpPromptResult { StopReason = "end_turn" };
                    };
                }
            };
            app._env.ConfigureHost(app.Agents, new RecordingDesktopTransportFactory());
            var fakes = AwAppHost.ConfigureOverrides!;
            AwAppHost.ConfigureOverrides = services =>
            {
                // Git has to be real. The agent must stay made up: when it is not installed, its adapter would be downloaded.
                var locator = services.Last(static s => s.ServiceType == typeof(IExecutableLocator));
                var login = services.Last(static s => s.ServiceType == typeof(ILoginEnvironment));
                fakes(services);
                _ = services.Replace(login);
                _ = services.Replace(ServiceDescriptor.Singleton<IExecutableLocator>(provider =>
                    new GitLocator((IExecutableLocator)(locator.ImplementationInstance ?? locator.ImplementationFactory?.Invoke(provider)
                        ?? ActivatorUtilities.CreateInstance(provider, locator.ImplementationType!)), new StubExecutableLocator())));
            };
            app.Runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await app.Runtime.InitializeAsync(cancellationToken);
            app.Directory = Path.Combine(app._env.Root, "sample");
            _ = System.IO.Directory.CreateDirectory(app.Directory);
            if (isRepository)
            {
                await File.WriteAllTextAsync(Path.Combine(app.Directory, "README.md"), "# Sample\n", cancellationToken);
                LiveRuntimeTestHost.RunGit(app.Directory, "init", "-b", "main");
                LiveRuntimeTestHost.RunGit(app.Directory, "config", "user.email", "test@octopus.local");
                LiveRuntimeTestHost.RunGit(app.Directory, "config", "user.name", "OctopusTest");
                LiveRuntimeTestHost.RunGit(app.Directory, "add", ".");
                LiveRuntimeTestHost.RunGit(app.Directory, "commit", "-m", "Initial commit");
            }

            app.Project = await app.Runtime.AddProjectAsync(app.Directory, "Sample", activate: true, cancellationToken);
            return app;
        }

        public Task<string?> SendAsync(string text, bool inPlace, CancellationToken cancellationToken, string agent = "claude") =>
            Runtime.DispatchAsync(new FleetDispatch(DeviceKeys.Local, Project.Id, agent, PermissionModes.Default, text, null, inPlace), cancellationToken);

        public void Dispose()
        {
            Runtime?.Dispose();
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AppLangResources.SetLanguage("zh-CN");
            _env.Dispose();
        }
    }
}
