using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Regression tests for Antigravity CLI (agy) full-access permission switching (#328).</summary>
public sealed class AgyPermissionTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, string what, int timeoutMs = 8000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Assert.True(predicate(), what);
    }

    private static async Task PumpUiAsync(int iterations = 8)
    {
        for (var i = 0; i < iterations; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    [AvaloniaFact]
    public void Agy_composer_keeps_full_choice_and_preserves_full_against_default_and_accept_edits_updates()
    {
        var catalog = AppHost.Get<IAgentCatalog>();
        var dialects = AppHost.Get<AcpDialectRegistry>();
        var agy = catalog.Find("agy")!;

        var composer = new AgentComposerCapabilities(
            agy,
            dialects.Resolve("antigravity"),
            PermissionModes.Full,
            null,
            null,
            null);

        Assert.True(composer.ShowPermissionSelector);
        Assert.Equal(
            [PermissionModes.Default, PermissionModes.AcceptEdits, PermissionModes.Plan, PermissionModes.Auto, PermissionModes.Full],
            composer.PermissionChoices.Select(c => c.Id).ToArray());
        Assert.Equal(PermissionModes.Full, composer.SelectedPermissionId);

        static AcpSessionConfigOption BuildAgyModeOption(string current) => new()
        {
            Id = "mode",
            Category = "mode",
            Name = "Mode",
            Type = "select",
            CurrentValue = current,
            Options =
            [
                new AcpConfigSelectOption { Value = "default", Name = "Default" },
                new AcpConfigSelectOption { Value = "accept-edits", Name = "Accept edits" },
                new AcpConfigSelectOption { Value = "auto", Name = "Auto" },
                new AcpConfigSelectOption { Value = "plan", Name = "Plan" },
            ],
        };

        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: null,
            models: null,
            configOptions: [BuildAgyModeOption("default")],
            commands: [],
            preserveConfiguredPermission: false);
        Assert.False(composer.ShowModeSelector);
        Assert.Equal(PermissionModes.Full, composer.SelectedPermissionId);

        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: null,
            models: null,
            configOptions: [BuildAgyModeOption("accept-edits")],
            commands: [],
            preserveConfiguredPermission: false);
        Assert.Equal(PermissionModes.Full, composer.SelectedPermissionId);

        // If the session explicitly reports plan (e.g. rollback after failing to leave plan), do not mask it with Full.
        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: null,
            models: null,
            configOptions: [BuildAgyModeOption("plan")],
            commands: [],
            preserveConfiguredPermission: false);
        Assert.Equal(PermissionModes.Plan, composer.SelectedPermissionId);

        // CLI capabilities.permission.modes.full also keeps Full available even without FullAccessArgs.
        var cliFullDef = new AgentDefinition
        {
            Id = "custom-agent",
            Name = "Custom Agent",
            Capabilities = new AgentCapabilities
            {
                Permission = new PermissionCapability
                {
                    Default = PermissionModes.Default,
                    Modes = new Dictionary<string, PermissionModeSpec>(StringComparer.Ordinal)
                    {
                        [PermissionModes.Default] = new(),
                        [PermissionModes.Full] = new() { Args = ["--yolo"], Danger = true },
                    },
                },
            },
            Acp = new AgentAcpDefinition
            {
                Mode = "native",
                Args = ["acp"],
                PermissionStrategy = AcpPermissionStrategy.AgentMode,
                PermissionModes = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [PermissionModes.Default] = "default",
                    [PermissionModes.Plan] = "plan",
                },
            },
        };
        var cliFullComposer = new AgentComposerCapabilities(
            cliFullDef,
            GenericAcpDialect.Instance,
            PermissionModes.Full,
            null,
            null,
            null);
        Assert.Equal(
            [PermissionModes.Default, PermissionModes.Plan, PermissionModes.Full],
            cliFullComposer.PermissionChoices.Select(c => c.Id).ToArray());
        Assert.Equal(PermissionModes.Full, cliFullComposer.SelectedPermissionId);
    }

    [AvaloniaFact]
    public async Task Agy_mid_session_switch_to_full_uses_client_auto_approval_without_auto_mode_rpc_and_switches_back_cleanly()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-agy-perm-full-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevProfilePerm = settings.Current.Agents.ProfileOf("agy").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.ProfileOf("agy").Permission = null;
        });

        var wire = new AgyWireSession.Server(initialMode: "default", rejectAutoMode: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new AgyWireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "agy", Path = "/usr/local/bin/agy" });

        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest(
            Name: "Agy Bot",
            AgentId: "agy",
            Color: "#3B82F6",
            TemplateId: null,
            Soul: null,
            WorkingDirectory: tempDir));
        var botChat = bots.CreateChat(bot.Id, "agy", "Agy Chat", activate: false, launch: new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Permission = PermissionModes.Default,
        })!;
        var item = bots.EnsureChatOpenInBackground(bot.Id, botChat.Id)!;
        var project = bots.GetBackingProject(bots.Bots.Single(b => b.Id == bot.Id));

        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Default,
                "Agy tab did not reach Ready in Default mode.");

            Assert.False(vm.Composer.ShowModeSelector);
            Assert.Contains(vm.Composer.PermissionChoices, c => c.Id == PermissionModes.Full);
            var modeWritesBeforeFull = wire.Calls.Count(c => c.Method == "session/set_config_option" && c.ConfigId == "mode");

            // Switch mid-session from default -> full. Must NOT send "auto" (which fails on non-sandbox hosts).
            vm.Composer.SelectedPermissionId = PermissionModes.Full;
            await WaitUntilAsync(
                () => item.Launch?.Permission == PermissionModes.Full
                    && bots.FindBotByChatId(item.Id)!.Chats.Single(c => c.Id == item.Id).Permission == PermissionModes.Full,
                "Switching agy to Full did not update item and bot chat launch permission.");
            await PumpUiAsync();

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            Assert.False(vm.HasErrorBanner);
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/set_config_option" && c.Value == "auto");
            Assert.Equal(modeWritesBeforeFull, wire.Calls.Count(c => c.Method == "session/set_config_option" && c.ConfigId == "mode"));
            var updatedChat = Assert.Single(bots.FindBotByChatId(item.Id)!.Chats, c => c.Id == item.Id);
            Assert.Equal(PermissionModes.Full, updatedChat.Permission);

            // Server emitting "default" / "accept-edits" updates must NOT clobber user-selected Full.
            await wire.SendModeConfigUpdateAsync("default");
            await wire.SendModeConfigUpdateAsync("accept-edits");
            await PumpUiAsync();
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);

            // Regular tool permission request must be auto-approved via AcpPermissionCoordinator under Full.
            var normalReply = await wire.SendPermissionRequestAsync("tool-exec-1", "execute", "Run git status");
            Assert.Equal("selected", normalReply.Outcome);
            Assert.Equal("allow_once", normalReply.OptionId);

            // Interaction questions must still require manual approval even under Full.
            var questionReplyTask = wire.SendPermissionRequestAsync("interaction_q1", "other", "Choose an option");
            await WaitUntilAsync(
                () => vm.Timeline.OfType<QuestionCardItem>().Any(q => !q.IsResolved),
                "Antigravity interaction_ request did not surface a manual question card in Full mode.");
            var questionCard = Assert.Single(vm.Timeline.OfType<QuestionCardItem>(), q => !q.IsResolved);
            questionCard.CancelCommand.Execute(null);
            var questionReply = await questionReplyTask;
            Assert.Equal("cancelled", questionReply.Outcome);

            // Switching back from Full -> AcceptEdits -> Default must send native mode writes cleanly.
            vm.Composer.SelectedPermissionId = PermissionModes.AcceptEdits;
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/set_config_option" && c.ConfigId == "mode" && c.Value == "accept-edits")
                    && item.Launch?.Permission == PermissionModes.AcceptEdits,
                "Switching agy from Full to AcceptEdits did not complete.");
            Assert.Equal(PermissionModes.AcceptEdits, vm.Composer.SelectedPermissionId);
            Assert.False(vm.HasErrorBanner);

            vm.Composer.SelectedPermissionId = PermissionModes.Default;
            await WaitUntilAsync(
                () => wire.Calls.Count(c => c.Method == "session/set_config_option" && c.ConfigId == "mode" && c.Value == "default") >= 2
                    && item.Launch?.Permission == PermissionModes.Default
                    && bots.FindBotByChatId(item.Id)!.Chats.Single(c => c.Id == item.Id).Permission == PermissionModes.Default,
                "Switching agy back to Default did not complete.");
            Assert.Equal(PermissionModes.Default, vm.Composer.SelectedPermissionId);
            Assert.Equal(PermissionModes.Default, bots.FindBotByChatId(item.Id)!.Chats.Single(c => c.Id == item.Id).Permission);

            // Back in Default mode, regular execute tool permission requests must NOT be auto-approved.
            var defaultReplyTask = wire.SendPermissionRequestAsync("tool-exec-2", "execute", "Run rm -rf build");
            await WaitUntilAsync(
                () => vm.Timeline.OfType<PermissionCardItem>().Any(p => !p.IsResolved),
                "Execute permission request was auto-approved after switching back to Default.");
            var permCard = Assert.Single(vm.Timeline.OfType<PermissionCardItem>(), p => !p.IsResolved);
            permCard.CancelCommand.Execute(null);
            var defaultReply = await defaultReplyTask;
            Assert.Equal("cancelled", defaultReply.Outcome);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("agy").Permission = prevProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Agy_switch_from_plan_to_full_exits_plan_via_default_and_switches_back()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-agy-plan-full-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevProfilePerm = settings.Current.Agents.ProfileOf("agy").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.ProfileOf("agy").Permission = null;
        });

        var wire = new AgyWireSession.Server(initialMode: "default", rejectAutoMode: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new AgyWireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "agy", Path = "/usr/local/bin/agy" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "agy-plan-full");
        var item = AppHost.Get<IItemOpener>().OpenAgent("agy", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Permission = PermissionModes.Plan,
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Plan,
                "Agy tab did not reach Ready in Plan mode.");
            Assert.Equal("plan", wire.CurrentMode);

            // Switch from read-only Plan -> Full: must exit native "plan" to "default", NEVER call "auto".
            vm.Composer.SelectedPermissionId = PermissionModes.Full;
            await WaitUntilAsync(
                () => wire.CurrentMode == "default" && item.Launch?.Permission == PermissionModes.Full,
                "Switching agy from Plan to Full did not exit Plan via Default.");
            await PumpUiAsync();

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            Assert.False(vm.HasErrorBanner);
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/set_config_option" && c.Value == "auto");
            Assert.Equal(
                ["plan", "default"],
                wire.Calls.Where(c => c.Method == "session/set_config_option" && c.ConfigId == "mode").Select(c => c.Value ?? "").ToArray());

            // Switching back from Full -> Plan must work cleanly.
            vm.Composer.SelectedPermissionId = PermissionModes.Plan;
            await WaitUntilAsync(
                () => wire.CurrentMode == "plan" && item.Launch?.Permission == PermissionModes.Plan,
                "Switching agy back from Full to Plan did not complete.");
            Assert.Equal(PermissionModes.Plan, vm.Composer.SelectedPermissionId);
            Assert.False(vm.HasErrorBanner);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("agy").Permission = prevProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Agy_switch_from_auto_to_full_exits_native_auto_via_default_and_stays_full()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-agy-auto-full-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevProfilePerm = settings.Current.Agents.ProfileOf("agy").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.ProfileOf("agy").Permission = null;
        });

        // Simulate a host where native "auto" IS available (e.g. macOS / Win11 24H2+).
        var wire = new AgyWireSession.Server(initialMode: "default", rejectAutoMode: false);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new AgyWireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "agy", Path = "/usr/local/bin/agy" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "agy-auto-full");
        var item = AppHost.Get<IItemOpener>().OpenAgent("agy", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Permission = PermissionModes.Auto,
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Auto && wire.CurrentMode == "auto",
                "Agy tab did not reach Ready in native Auto mode.");

            // Switch Auto -> Full: must exit native "auto" to "default" so Full isn't reverted on subsequent config updates.
            vm.Composer.SelectedPermissionId = PermissionModes.Full;
            await WaitUntilAsync(
                () => wire.CurrentMode == "default" && item.Launch?.Permission == PermissionModes.Full,
                "Switching agy from Auto to Full did not exit native auto mode to default.");
            await wire.SendModeConfigUpdateAsync("default");
            await PumpUiAsync();

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            Assert.False(vm.HasErrorBanner);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("agy").Permission = prevProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Agy_turn_permission_override_between_plan_and_full_round_trips_without_auto_mode_rpc()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-agy-turn-perm-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevProfilePerm = settings.Current.Agents.ProfileOf("agy").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.ProfileOf("agy").Permission = null;
        });

        var wire = new AgyWireSession.Server(initialMode: "default", rejectAutoMode: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new AgyWireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "agy", Path = "/usr/local/bin/agy" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "agy-turn-perm");
        var item = AppHost.Get<IItemOpener>().OpenAgent("agy", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Permission = PermissionModes.Plan,
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Plan,
                "Agy tab did not reach Ready in Plan mode.");

            // Turn override: Plan -> Full -> Plan (must switch native plan -> default -> plan, never "auto").
            var turn1Done = new TaskCompletionSource<(bool Cancelled, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.TurnFinished += (_, opId, _, cancelled, error) =>
            {
                if (opId == "op-plan-to-full") turn1Done.TrySetResult((cancelled, error));
            };
            Assert.True(await vm.DeliverPromptAsync("run with full", opId: "op-plan-to-full", permissionOverride: PermissionModes.Full));
            await WaitUntilAsync(() => turn1Done.Task.IsCompleted && vm.State == AgentGuiState.Ready, "Turn 1 did not finish.");
            var turn1 = await turn1Done.Task;
            Assert.False(turn1.Cancelled);
            Assert.Null(turn1.Error);
            // The composer and wire restore run in a continuation after the turn completes; on a slow or busy
            // worker they can lag the Ready state by a beat.
            await WaitUntilAsync(
                () => vm.Composer.SelectedPermissionId == PermissionModes.Plan && wire.CurrentMode == "plan",
                "the plan permission was not restored after the full-override turn.");
            Assert.Equal(PermissionModes.Plan, vm.Composer.SelectedPermissionId);
            Assert.False(vm.HasErrorBanner);

            // Switch tab to Full, then run a Plan-override turn: Full -> Plan -> Full.
            vm.Composer.SelectedPermissionId = PermissionModes.Full;
            await WaitUntilAsync(
                () => wire.CurrentMode == "default" && item.Launch?.Permission == PermissionModes.Full,
                "Switching agy to Full before turn 2 did not complete.");

            var turn2Done = new TaskCompletionSource<(bool Cancelled, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.TurnFinished += (_, opId, _, cancelled, error) =>
            {
                if (opId == "op-full-to-plan") turn2Done.TrySetResult((cancelled, error));
            };
            Assert.True(await vm.DeliverPromptAsync("run read-only", opId: "op-full-to-plan", permissionOverride: PermissionModes.Plan));
            await WaitUntilAsync(() => turn2Done.Task.IsCompleted && vm.State == AgentGuiState.Ready, "Turn 2 did not finish.");
            var turn2 = await turn2Done.Task;
            Assert.False(turn2.Cancelled);
            Assert.Null(turn2.Error);
            await PumpUiAsync();

            await WaitUntilAsync(
                () => vm.Composer.SelectedPermissionId == PermissionModes.Full && wire.CurrentMode == "default",
                "the full permission was not restored after the plan-override turn.");
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            Assert.False(vm.HasErrorBanner);
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/set_config_option" && c.Value == "auto");
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("agy").Permission = prevProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    private sealed class AgyWireSession : IAcpSession
    {
        private readonly AcpSessionRuntime _runtime;

        public AgyWireSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks, Server server)
        {
            var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
            var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
            var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
            var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);
            server.Attach(clientToAgentServer, agentToClientServer);
            _runtime = new AcpSessionRuntime(
                agentToClientClient,
                clientToAgentClient,
                new AcpSessionRuntimeOptions
                {
                    Dialect = new AcpDialectRegistry().Resolve(plan.DialectId),
                    PermissionStrategy = plan.PermissionStrategy,
                    GetActivePermissionMode = callbacks.GetActivePermissionMode,
                    OnPermissionRequest = callbacks.OnPermissionRequest,
                    OnQuestionRequest = callbacks.OnQuestionRequest,
                    OnFormElicitationRequest = callbacks.OnFormElicitationRequest,
                    OnUrlElicitationRequest = callbacks.OnUrlElicitationRequest,
                });
            _runtime.EventReceived += evt => EventReceived?.Invoke(evt);
        }

        public event Action<AcpRuntimeEvent>? EventReceived;
        public bool IsConnected => !_runtime.IsClosed;
        public string? SessionId => _runtime.SessionId;
        public AcpInitializeResult? Initialized => _runtime.Initialized;
        public AcpSessionModeState? Modes => _runtime.Modes;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime.ConfigOptions;
        public AcpSessionModelState? Models => _runtime.Models;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime.AvailableCommands;
        public IAcpDialect Dialect => _runtime.Dialect;
        public string SourceLabel => "agy-wire";
        public string GetStderrSnapshot() => "";
        public Task<AcpSessionStartResult> StartAsync(string workingDirectory, IReadOnlyList<string>? additionalDirectories = null, string? resumeSessionId = null, CancellationToken cancellationToken = default) =>
            _runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken);
        public Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
            _runtime.PromptAsync(text, attachments, cancellationToken);
        public Task CancelAsync() => _runtime.CancelAsync();
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => _runtime.SetModeAsync(modeId, cancellationToken);
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => _runtime.SetModelAsync(modelId, cancellationToken);
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => _runtime.SetConfigOptionAsync(configId, value, cancellationToken);
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => _runtime.SetBooleanConfigOptionAsync(configId, value, cancellationToken);
        public async ValueTask DisposeAsync() => await _runtime.DisposeAsync();

        public sealed record Call(string Method, string? ConfigId, string? Value);
        public sealed record PermissionReply(string Outcome, string? OptionId);

        public sealed class Server : IAsyncDisposable
        {
            private readonly bool _rejectAutoMode;
            private readonly object _gate = new();
            private readonly SemaphoreSlim _writeGate = new(1, 1);
            private readonly List<Call> _calls = [];
            private readonly Dictionary<int, TaskCompletionSource<PermissionReply>> _pendingPermissionReplies = [];
            private int _serverRequestId = 1000;
            private string _mode;
            private AnonymousPipeServerStream? _input;
            private AnonymousPipeServerStream? _output;
            private StreamWriter? _writer;
            private Task? _task;

            public Server(string initialMode = "default", bool rejectAutoMode = true)
            {
                _mode = initialMode;
                _rejectAutoMode = rejectAutoMode;
            }

            public string CurrentMode
            {
                get { lock (_gate) return _mode; }
            }

            public IReadOnlyList<Call> Calls
            {
                get { lock (_gate) return _calls.ToArray(); }
            }

            public void Attach(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                _input = input;
                _output = output;
                _task = Task.Run(() => RunAsync(input, output));
            }

            public async Task SendModeConfigUpdateAsync(string modeValue)
            {
                lock (_gate) _mode = modeValue;
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "agy-wire-session",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "config_option_update",
                            ["configOptions"] = BuildConfigOptions(modeValue),
                        },
                    },
                }).ConfigureAwait(false);
            }

            public async Task<PermissionReply> SendPermissionRequestAsync(string toolCallId, string kind, string title)
            {
                var reqId = Interlocked.Increment(ref _serverRequestId);
                var tcs = new TaskCompletionSource<PermissionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_gate) _pendingPermissionReplies[reqId] = tcs;

                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = reqId,
                    ["method"] = "session/request_permission",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "agy-wire-session",
                        ["toolCall"] = new JsonObject
                        {
                            ["toolCallId"] = toolCallId,
                            ["kind"] = kind,
                            ["title"] = title,
                        },
                        ["options"] = new JsonArray(
                            new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow once", ["kind"] = "allow_once" },
                            new JsonObject { ["optionId"] = "reject_once", ["name"] = "Reject", ["kind"] = "reject_once" }),
                    },
                }).ConfigureAwait(false);

                return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            private static JsonArray BuildConfigOptions(string currentMode) => new(
                new JsonObject
                {
                    ["id"] = "mode",
                    ["category"] = "mode",
                    ["name"] = "Mode",
                    ["type"] = "select",
                    ["currentValue"] = currentMode,
                    ["options"] = new JsonArray(
                        new JsonObject { ["value"] = "default", ["name"] = "Default" },
                        new JsonObject { ["value"] = "accept-edits", ["name"] = "Accept edits" },
                        new JsonObject { ["value"] = "auto", ["name"] = "Auto" },
                        new JsonObject { ["value"] = "plan", ["name"] = "Plan" }),
                });

            private async Task SendAsync(JsonObject payload)
            {
                await _writeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_writer is not null)
                    {
                        await _writer.WriteLineAsync(payload.ToJsonString()).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _writeGate.Release();
                }
            }

            private async Task RunAsync(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                try
                {
                    using var reader = new StreamReader(input, Encoding.UTF8);
                    await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true };
                    _writer = writer;
                    while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("method", out var methodEl) || methodEl.GetString() is not { } method)
                        {
                            if (root.TryGetProperty("id", out var replyIdEl) && replyIdEl.TryGetInt32(out var replyId))
                            {
                                TaskCompletionSource<PermissionReply>? pending;
                                lock (_gate)
                                {
                                    _pendingPermissionReplies.Remove(replyId, out pending);
                                }
                                if (pending is not null && root.TryGetProperty("result", out var resultEl)
                                    && resultEl.TryGetProperty("outcome", out var outcomeEl))
                                {
                                    var outcome = outcomeEl.TryGetProperty("outcome", out var oEl) ? oEl.GetString() ?? "" : "";
                                    var optionId = outcomeEl.TryGetProperty("optionId", out var optEl) ? optEl.GetString() : null;
                                    pending.TrySetResult(new PermissionReply(outcome, optionId));
                                }
                            }
                            continue;
                        }

                        if (!root.TryGetProperty("id", out var idEl))
                        {
                            lock (_gate) _calls.Add(new Call(method, null, null));
                            continue;
                        }

                        var id = idEl.GetInt32();
                        string? configId = null;
                        string? value = null;
                        if (method == "session/set_config_option")
                        {
                            var p = root.GetProperty("params");
                            configId = p.GetProperty("configId").GetString();
                            value = p.GetProperty("value").GetString();
                        }
                        lock (_gate) _calls.Add(new Call(method, configId, value));

                        JsonObject response;
                        if (method == "initialize")
                        {
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject
                                {
                                    ["protocolVersion"] = 1,
                                    ["agentInfo"] = new JsonObject { ["name"] = "agy-wire", ["version"] = "1.5.19" },
                                    ["agentCapabilities"] = new JsonObject(),
                                },
                            };
                        }
                        else if (method == "session/new")
                        {
                            string current;
                            lock (_gate) current = _mode;
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject
                                {
                                    ["sessionId"] = "agy-wire-session",
                                    ["configOptions"] = BuildConfigOptions(current),
                                },
                            };
                        }
                        else if (method == "session/set_config_option")
                        {
                            if (configId == "mode" && _rejectAutoMode && string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
                            {
                                response = new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["id"] = id,
                                    ["error"] = new JsonObject
                                    {
                                        ["code"] = -32602,
                                        ["message"] = "Auto mode is not available: it needs the OS terminal sandbox.",
                                    },
                                };
                            }
                            else
                            {
                                string current;
                                lock (_gate)
                                {
                                    if (configId == "mode" && !string.IsNullOrWhiteSpace(value))
                                    {
                                        _mode = value;
                                    }
                                    current = _mode;
                                }
                                response = new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["id"] = id,
                                    ["result"] = new JsonObject
                                    {
                                        ["configOptions"] = BuildConfigOptions(current),
                                    },
                                };
                            }
                        }
                        else if (method == "session/prompt")
                        {
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                            };
                        }
                        else
                        {
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                            };
                        }

                        await SendAsync(response).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
                finally
                {
                    _writer = null;
                }
            }

            public async ValueTask DisposeAsync()
            {
                try { _input?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                try { _output?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                if (_task is not null)
                {
                    try { await _task.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
                }
            }
        }
    }
}
