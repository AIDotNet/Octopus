using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// End-to-end tests for T3-inspired in-session agent switching, portable timeline handoffs,
/// Active-Run Guard, chain-switch collapse, slash /switch command, and failure rollback.
/// </summary>
public sealed class SwitchAgentTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Timed out after {timeoutMs}ms waiting for condition.");
    }

    private static AgentDefinition MakeAcpAgent(string id, string name, string dialect = "generic") => new()
    {
        Id = id,
        Name = name,
        Detect = new AgentDetect { Executables = [id] },
        Acp = new AgentAcpDefinition
        {
            Mode = "native",
            Args = ["acp"],
            Dialect = dialect,
            PermissionStrategy = AcpPermissionStrategy.ClientApproval,
        },
    };

    private static (AgentGuiTabView View, AgentGuiTabViewModel Vm, Window Window, string TempDir, FakeAcpSessionFactory Factory, ProjectItem Item) OpenGuiTab(string agentId = "opencode")
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-switch-agent-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "switch-agent-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();

        var item = opener.OpenAgent(agentId)!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 680, Content = view };
        window.Show();
        return (view, vm, window, tempDir, fakeFactory, item);
    }

    [AvaloniaFact]
    public async Task TimelineHandoffBuilder_sanitizes_thoughts_budgets_turns_and_writes_full_note()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-handoff-builder-").FullName;
        var handoffDir = Path.Combine(tempDir, "handoffs");
        try
        {
            var userTurn = new UserTurnItem("Refactor auth middleware to support JWT refresh", []);
            var assistantTurn = new AssistantTurnItem("claude", "Claude Code", _ => { });
            assistantTurn.AppendThought("SECRET_INTERNAL_SCRATCHPAD_DO_NOT_LEAK");
            assistantTurn.UpsertToolCall(new AcpToolCallUpdate
            {
                ToolCallId = "t1",
                Title = "Edit src/auth.cs",
                Kind = "edit",
                Status = "completed",
                Locations = [new AcpToolLocation { Path = Path.Combine(tempDir, "src", "auth.cs"), Line = 1 }],
                Diffs = [new AcpToolDiff { Path = Path.Combine(tempDir, "src", "auth.cs"), OldText = "old", NewText = "new" }],
            });
            assistantTurn.AppendMessage("Implemented JWT refresh rotation in `src/auth.cs`.");
            assistantTurn.Complete();

            var handoff = await TimelineHandoffBuilder.BuildAsync(
                [userTurn, assistantTurn],
                new TimelineHandoffRequest(
                    FromAgentId: "claude",
                    FromAgentName: "Claude Code",
                    ToAgentId: "codex",
                    ToAgentName: "Codex",
                    SessionTitle: "Auth refactor",
                    OriginalSessionId: "sess-claude-1",
                    WorkingDirectory: tempDir,
                    GitBranch: "feat/jwt-refresh",
                    GitStatusSummary: " M src/auth.cs",
                    HandoffDirectory: handoffDir,
                    Language: "en-US"));

            Assert.NotNull(handoff);
            Assert.Equal(2, handoff!.TurnCount);
            Assert.Equal(1, handoff.ChangedFileCount);
            Assert.Contains("<session_handoff>", handoff.PromptPrelude);
            Assert.Contains("Claude Code", handoff.PromptPrelude);
            Assert.Contains("Codex", handoff.PromptPrelude);
            Assert.Contains("src/auth.cs", handoff.PromptPrelude);
            Assert.Contains("Implemented JWT refresh rotation", handoff.PromptPrelude);
            Assert.DoesNotContain("SECRET_INTERNAL_SCRATCHPAD_DO_NOT_LEAK", handoff.PromptPrelude);

            Assert.NotNull(handoff.NotePath);
            Assert.True(File.Exists(handoff.NotePath));
            var noteContent = await File.ReadAllTextAsync(handoff.NotePath!);
            Assert.Contains("feat/jwt-refresh", noteContent);
            Assert.DoesNotContain("SECRET_INTERNAL_SCRATCHPAD_DO_NOT_LEAK", noteContent);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Switching_agent_mid_session_preserves_timeline_stages_handoff_and_delivers_on_next_prompt()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var sentPrompts = new List<(string AgentId, string Prompt)>();
        var resumeIds = new List<string?>();

        void Configure(FakeAcpSession session, string tag, string acpSessionId)
        {
            session.SessionId = acpSessionId;
            session.StartHandler = (_, resumeId) => resumeIds.Add(resumeId);
            session.PromptHandler = (s, prompt, _, _) =>
            {
                sentPrompts.Add((tag, prompt));
                s.Emit(new AcpTextDeltaEvent("assistant", $"[{tag}] handled.", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = s => Configure(s, "opencode", "oc-sess-1");
        var (_, vm, window, tempDir, _, item) = OpenGuiTab("opencode");
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var originalItemId = item.Id;

            // Turn 1 on OpenCode
            vm.InputText = "Draft the parser skeleton";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            var firstAssistant = Assert.IsType<AssistantTurnItem>(vm.Timeline[1]);
            Assert.Equal("opencode", firstAssistant.AgentId);
            Assert.False(firstAssistant.ShowAgentBadge);

            // Switch to another ACP agent (Codex-like fake) with carryContext=true
            var targetDef = MakeAcpAgent("codex", "Codex");
            fakeFactory.ConfigureNext = s => Configure(s, "codex", "cx-sess-2");
            var switched = await vm.SwitchAgentAsync(targetDef, carryContext: true);

            Assert.True(switched);
            Assert.Equal(originalItemId, vm.Item.Id);
            Assert.Equal("codex", vm.AgentId);
            Assert.Equal("Codex", vm.AgentName);
            Assert.Equal("codex", item.AgentId);
            Assert.Equal("cx-sess-2", item.AcpSessionId);
            Assert.True(vm.HasSwitchedAgents);
            Assert.True(firstAssistant.ShowAgentBadge);

            // Timeline preserves previous turns + adds inline divider in Pending state
            Assert.Equal(3, vm.Timeline.Count);
            var divider = Assert.IsType<AgentSwitchDividerItem>(vm.Timeline[2]);
            Assert.Equal("opencode", divider.FromAgentId);
            Assert.Equal("codex", divider.ToAgentId);
            Assert.Equal(AgentSwitchDividerStatus.Pending, divider.Status);
            Assert.True(vm.HasPendingHandoff);

            // New agent started fresh (null resume id), not resuming OpenCode's session id
            Assert.Equal(2, resumeIds.Count);
            Assert.Null(resumeIds[1]);

            // Segment history persisted on ProjectItem
            Assert.NotNull(item.AgentSegments);
            Assert.Equal(2, item.AgentSegments!.Count);
            Assert.Equal("opencode", item.AgentSegments[0].AgentId);
            Assert.Equal("oc-sess-1", item.AgentSegments[0].AcpSessionId);
            Assert.Equal("codex", item.AgentSegments[1].AgentId);
            Assert.Equal("cx-sess-2", item.AgentSegments[1].AcpSessionId);

            // Turn 2 on Codex: Deferred Piggyback injects handoff prelude transparently while keeping UserTurnItem clean
            vm.InputText = "Now write unit tests for edge cases";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 5);

            Assert.False(vm.HasPendingHandoff);
            Assert.Equal(AgentSwitchDividerStatus.Delivered, divider.Status);

            var secondUser = Assert.IsType<UserTurnItem>(vm.Timeline[3]);
            Assert.Equal("Now write unit tests for edge cases", secondUser.PromptText);

            var secondAssistant = Assert.IsType<AssistantTurnItem>(vm.Timeline[4]);
            Assert.Equal("codex", secondAssistant.AgentId);
            Assert.Equal("Codex", secondAssistant.AgentName);
            Assert.True(secondAssistant.ShowAgentBadge);

            // Verify raw wire prompt sent to Codex contained BOTH the handoff context and the new user message
            Assert.Equal(2, sentPrompts.Count);
            Assert.Equal("codex", sentPrompts[1].AgentId);
            Assert.Contains("<session_handoff>", sentPrompts[1].Prompt);
            Assert.Contains("Draft the parser skeleton", sentPrompts[1].Prompt);
            Assert.EndsWith("Now write unit tests for edge cases", sentPrompts[1].Prompt);

            // Turn 3 on Codex: handoff is NOT sent a second time
            vm.InputText = "Run the suite";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && sentPrompts.Count == 3);
            Assert.DoesNotContain("<session_handoff>", sentPrompts[2].Prompt);
            Assert.Equal("Run the suite", sentPrompts[2].Prompt);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Switching_agents_keeps_the_open_skill_picker_in_sync_with_the_new_session()
    {
        var (_, vm, window, tempDir, factory, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            factory.ConfigureNext = session =>
            {
                session.MutableCommands = [new AcpAvailableCommand { Name = "review", Description = "Initial review", IsSkill = true }];
            };
            Assert.True(await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"), carryContext: false));
            vm.InputText = "/rev";
            await WaitUntilAsync(() => vm.IsCommandPopupOpen);

            var session = factory.Created[^1];
            session.MutableCommands = [new AcpAvailableCommand { Name = "review-pr", Description = "Updated review", IsSkill = true }];
            session.Emit(new AcpCommandsUpdatedEvent(session.AvailableCommands));
            await WaitUntilAsync(() => vm.Composer.AllCommands.Any(c => c.Name == "review-pr"));
            Assert.True(vm.IsCommandPopupOpen);
            Assert.Contains(vm.FilteredCommands, c => c.Name == "review-pr");
            Assert.DoesNotContain(vm.FilteredCommands, c => c.Name == "review");
        }
        finally
        {
            factory.ConfigureNext = null;
            vm.Dispose();
            window.Close();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Switching_to_an_empty_catalog_closes_the_previous_agents_picker()
    {
        var (_, vm, window, tempDir, factory, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var session = factory.Created[^1];
            session.MutableCommands = [new AcpAvailableCommand { Name = "review", IsSkill = true }];
            session.Emit(new AcpCommandsUpdatedEvent(session.AvailableCommands));
            await WaitUntilAsync(() => vm.Composer.AllCommands.Any(c => c.Name == "review"));
            vm.InputText = "/rev";
            vm.ComposerCaretIndex = vm.InputText.Length;
            Assert.True(vm.IsCommandPopupOpen);

            factory.ConfigureNext = next => next.MutableCommands = [];
            Assert.True(await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"), carryContext: false));
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(vm.Composer.AllCommands);
            Assert.Equal("/rev", vm.InputText);
            Assert.False(vm.IsCommandPopupOpen);
            Assert.Empty(vm.FilteredCommands);
        }
        finally
        {
            factory.ConfigureNext = null;
            vm.Dispose();
            window.Close();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Late_skill_discovery_rechecks_the_current_query()
    {
        var (_, vm, window, tempDir, factory, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "/rev";
            vm.ComposerCaretIndex = vm.InputText.Length;
            Assert.False(vm.IsCommandPopupOpen);

            var session = factory.Created[^1];
            session.MutableCommands = [new AcpAvailableCommand { Name = "review", IsSkill = true }];
            session.Emit(new AcpCommandsUpdatedEvent(session.AvailableCommands));
            await WaitUntilAsync(() => vm.Composer.AllCommands.Any(c => c.Name == "review"));
            Assert.True(vm.IsCommandPopupOpen);
            Assert.Equal("review", Assert.Single(vm.FilteredCommands).Name);
        }
        finally
        {
            vm.Dispose();
            window.Close();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Active_run_guard_blocks_switching_while_turn_is_running()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var gate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        fakeFactory.ConfigureNext = s =>
        {
            s.PromptHandler = (_, _, _, _) => gate.Task;
        };

        var (_, vm, window, tempDir, _, _) = OpenGuiTab("opencode");
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "Long running task";
            var sendTask = vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.IsTurnActive);

            Assert.False(vm.CanSelectSwitchTarget);
            var switched = await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"));
            Assert.False(switched);
            Assert.Equal("opencode", vm.AgentId);
            Assert.True(vm.HasErrorBanner);

            gate.SetResult(new AcpPromptResult { StopReason = "end_turn" });
            await sendTask;
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            Assert.True(vm.CanSelectSwitchTarget);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Discarding_pending_handoff_sends_clean_prompt_and_marks_divider_clean()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var sentPrompts = new List<string>();

        void Configure(FakeAcpSession session)
        {
            session.PromptHandler = (s, prompt, _, _) =>
            {
                sentPrompts.Add(prompt);
                s.Emit(new AcpTextDeltaEvent("assistant", "ok", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = Configure;
        var (_, vm, window, tempDir, _, _) = OpenGuiTab("opencode");
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "First turn";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            fakeFactory.ConfigureNext = Configure;
            await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"), carryContext: true);
            Assert.True(vm.HasPendingHandoff);

            // User clicks "Skip context" before sending
            vm.DiscardPendingHandoffCommand.Execute(null);
            Assert.False(vm.HasPendingHandoff);
            var divider = Assert.IsType<AgentSwitchDividerItem>(vm.Timeline[2]);
            Assert.Equal(AgentSwitchDividerStatus.Clean, divider.Status);

            vm.InputText = "Independent review";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && sentPrompts.Count == 2);

            Assert.Equal("Independent review", sentPrompts[1]);
            Assert.DoesNotContain("<session_handoff>", sentPrompts[1]);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Failed_switch_marks_divider_failed_and_rollback_restores_previous_agent_and_session_id()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var resumeIds = new List<string?>();

        fakeFactory.ConfigureNext = s =>
        {
            s.SessionId = "oc-original-99";
            s.StartHandler = (_, r) => resumeIds.Add(r);
            s.PromptHandler = (sess, _, _, _) =>
            {
                sess.Emit(new AcpTextDeltaEvent("assistant", "hello", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var (_, vm, window, tempDir, _, _) = OpenGuiTab("opencode");
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "Hi";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            // Attempt switch to an agent whose startup fails
            fakeFactory.ConfigureNext = s =>
            {
                s.StartException = new InvalidOperationException("Codex binary missing");
            };
            var ok = await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"), carryContext: true);
            Assert.False(ok);

            var divider = Assert.IsType<AgentSwitchDividerItem>(vm.Timeline[2]);
            Assert.Equal(AgentSwitchDividerStatus.Failed, divider.Status);
            Assert.True(divider.CanRollback);
            Assert.Contains("Codex binary missing", divider.ErrorMessage);

            // One-click rollback reconnects previous agent and passes its original ACP session id to resume!
            fakeFactory.ConfigureNext = s =>
            {
                s.SessionId = "oc-original-99";
                s.StartHandler = (_, r) => resumeIds.Add(r);
            };
            divider.RollbackCommand.Execute(null);
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.AgentId == "opencode");

            Assert.Equal("opencode", vm.AgentId);
            Assert.Equal("oc-original-99", resumeIds[^1]);
            Assert.Equal(2, vm.Timeline.Count); // failed divider cleanly removed
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Chain_switching_before_sending_collapses_unused_intermediate_divider()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        void Configure(FakeAcpSession session)
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("assistant", "done", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = Configure;
        var (_, vm, window, tempDir, _, _) = OpenGuiTab("opencode");
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "Initial prompt";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            // Switch OpenCode -> Gemini (without sending any prompt)
            fakeFactory.ConfigureNext = Configure;
            await vm.SwitchAgentAsync(MakeAcpAgent("gemini", "Gemini CLI"), carryContext: true);
            Assert.Equal(3, vm.Timeline.Count);

            // Immediately switch again -> Codex (still without sending)
            fakeFactory.ConfigureNext = Configure;
            await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"), carryContext: true);

            // Superseded Gemini divider is collapsed so timeline cleanly shows OpenCode -> Codex!
            Assert.Equal(3, vm.Timeline.Count);
            var divider = Assert.IsType<AgentSwitchDividerItem>(vm.Timeline[2]);
            Assert.Equal("opencode", divider.FromAgentId);
            Assert.Equal("codex", divider.ToAgentId);
            Assert.Equal(AgentSwitchDividerStatus.Pending, divider.Status);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Slash_switch_command_opens_picker_or_switches_cleanly()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        fakeFactory.ConfigureNext = _ => { };
        var (_, vm, window, tempDir, _, _) = OpenGuiTab("opencode");
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            Assert.True(vm.CanSwitchAgent);

            // Bare "/switch" opens the upward Agent Switcher popover without sending a user turn.
            vm.InputText = "/switch";
            await vm.SendPromptAsync();
            Assert.True(vm.IsAgentPickerOpen);
            Assert.Empty(vm.Timeline);

            // Unknown agent shows a clear non-destructive error banner.
            vm.IsAgentPickerOpen = false;
            vm.InputText = "/switch nonexistent-agent-xyz";
            await vm.SendPromptAsync();
            Assert.True(vm.HasErrorBanner);
            Assert.Equal("opencode", vm.AgentId);
            Assert.Empty(vm.Timeline);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Returning_to_previous_agent_resumes_native_session_with_delta_handoff()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var sentPrompts = new List<(string Tag, string Prompt)>();
        var resumeIds = new List<string?>();

        void Configure(FakeAcpSession session, string tag, string acpSessionId, string startKind = "new")
        {
            session.SessionId = acpSessionId;
            session.StartAsyncHandler = (s, resumeId, _) =>
            {
                resumeIds.Add(resumeId);
                return Task.FromResult(new AcpSessionStartResult
                {
                    SessionId = acpSessionId,
                    Kind = resumeId is null ? "new" : startKind,
                });
            };
            session.PromptHandler = (s, prompt, _, _) =>
            {
                sentPrompts.Add((tag, prompt));
                s.Emit(new AcpTextDeltaEvent("assistant", $"[{tag}] ok", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = s => Configure(s, "opencode", "oc-1");
        var (_, vm, window, tempDir, _, _) = OpenGuiTab("opencode");
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            // Turn 1 on OpenCode
            vm.InputText = "TURN_ONE_OPENCODE_ONLY";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            // Switch OpenCode → Codex
            fakeFactory.ConfigureNext = s => Configure(s, "codex", "cx-2");
            Assert.True(await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"), carryContext: true));

            // Turn 2 on Codex
            vm.InputText = "TURN_TWO_CODEX_INTERIM";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 5);

            // Switch BACK Codex → OpenCode (native resume succeeds with Kind="load")
            var openCodeDef = AppHost.Get<Octopus.Agents.IAgentCatalog>().Find("opencode")!;
            fakeFactory.ConfigureNext = s => Configure(s, "opencode", "oc-1", startKind: "load");
            Assert.True(await vm.SwitchAgentAsync(openCodeDef, carryContext: true));

            // Must resume OpenCode's original session id ("oc-1") and stage a Delta handoff containing ONLY Codex's interim turn!
            Assert.Equal("oc-1", resumeIds[^1]);
            Assert.True(vm.HasPendingHandoff);
            Assert.NotNull(vm.PendingHandoff);
            Assert.True(vm.PendingHandoff!.IsDelta);
            Assert.Equal(2, vm.PendingHandoff.TurnCount);
            Assert.Contains("TURN_TWO_CODEX_INTERIM", vm.PendingHandoff.PromptPrelude);
            Assert.DoesNotContain("[opencode] ok", vm.PendingHandoff.PromptPrelude);

            var returnDivider = Assert.IsType<AgentSwitchDividerItem>(vm.Timeline[^1]);
            Assert.True(returnDivider.IsDelta);
            Assert.Equal(AgentSwitchDividerStatus.Pending, returnDivider.Status);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Returning_to_previous_agent_upgrades_delta_to_full_handoff_when_native_session_expired()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();

        void Configure(FakeAcpSession session, string tag, string acpSessionId, string startKind)
        {
            session.SessionId = acpSessionId;
            session.StartAsyncHandler = (_, _, _) =>
                Task.FromResult(new AcpSessionStartResult
                {
                    SessionId = acpSessionId,
                    Kind = startKind,
                });
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("assistant", $"[{tag}] done", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = s => Configure(s, "opencode", "oc-old", "new");
        var (_, vm, window, tempDir, _, _) = OpenGuiTab("opencode");
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "ORIGINAL_FIRST_TURN_GOAL";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            fakeFactory.ConfigureNext = s => Configure(s, "codex", "cx-mid", "new");
            Assert.True(await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"), carryContext: true));
            vm.InputText = "SECOND_TURN_BY_CODEX";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 5);

            // Simulate expired native OpenCode session: backend falls back to Kind="new" with a new session id!
            var openCodeDef = AppHost.Get<Octopus.Agents.IAgentCatalog>().Find("opencode")!;
            fakeFactory.ConfigureNext = s => Configure(s, "opencode", "oc-fresh-3", "new");
            Assert.True(await vm.SwitchAgentAsync(openCodeDef, carryContext: true));

            // Safety net must automatically upgrade Delta → Full Handoff including Turn 1!
            Assert.True(vm.HasPendingHandoff);
            Assert.NotNull(vm.PendingHandoff);
            Assert.False(vm.PendingHandoff!.IsDelta);
            Assert.Contains("ORIGINAL_FIRST_TURN_GOAL", vm.PendingHandoff.PromptPrelude);
            Assert.Contains("SECOND_TURN_BY_CODEX", vm.PendingHandoff.PromptPrelude);

            var divider = Assert.IsType<AgentSwitchDividerItem>(vm.Timeline[^1]);
            Assert.False(divider.IsDelta);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Multi_agent_timeline_persists_and_hydrates_across_reopen()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        void Configure(FakeAcpSession session, string tag, string sessionId)
        {
            session.SessionId = sessionId;
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("assistant", $"Reply from {tag}", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = s => Configure(s, "opencode", "oc-persist-1");
        var (_, vm, window, tempDir, _, item) = OpenGuiTab("opencode");
        var projects = AppHost.Get<IProjectService>();
        var project = projects.FindProjectOf(item.Id)!;
        var registry = AppHost.Get<ITabContentRegistry>();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "Persisted turn one";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            fakeFactory.ConfigureNext = s => Configure(s, "codex", "cx-persist-2");
            Assert.True(await vm.SwitchAgentAsync(MakeAcpAgent("codex", "Codex"), carryContext: true));
            vm.InputText = "Persisted turn two";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 5);
            await vm.PersistMultiAgentTimelineAsync();

            // Simulate closing/reopening the tab after app restart
            window.Close();
            await registry.ReleaseAsync(item.Id);

            // Reopen the exact same ProjectItem: must immediately hydrate all 5 mixed items!
            fakeFactory.ConfigureNext = s => Configure(s, "codex", "cx-persist-2");
            var reopenedView = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
            var reopenedVm = Assert.IsType<AgentGuiTabViewModel>(reopenedView.DataContext);
            var reopenedWindow = new Window { Width = 960, Height = 680, Content = reopenedView };
            reopenedWindow.Show();
            try
            {
                Assert.Equal(5, reopenedVm.Timeline.Count);
                Assert.Equal("Persisted turn one", Assert.IsType<UserTurnItem>(reopenedVm.Timeline[0]).PromptText);
                var restoredFirst = Assert.IsType<AssistantTurnItem>(reopenedVm.Timeline[1]);
                Assert.Equal("opencode", restoredFirst.AgentId);
                Assert.True(restoredFirst.ShowAgentBadge);
                var restoredDivider = Assert.IsType<AgentSwitchDividerItem>(reopenedVm.Timeline[2]);
                Assert.Equal("opencode", restoredDivider.FromAgentId);
                Assert.Equal("codex", restoredDivider.ToAgentId);
                Assert.Equal(AgentSwitchDividerStatus.Delivered, restoredDivider.Status);
                var restoredSecond = Assert.IsType<AssistantTurnItem>(reopenedVm.Timeline[4]);
                Assert.Equal("codex", restoredSecond.AgentId);
                Assert.True(restoredSecond.ShowAgentBadge);
            }
            finally
            {
                reopenedWindow.Close();
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public void Remote_mirror_projects_agent_switch_divider_per_turn_attribution_and_switchable_agents()
    {
        var project = new Project { Id = "p-rem", Name = "demo", Path = "/tmp/demo", RemoteHost = "dev-1" };
        var item = new ProjectItem { Id = "i-rem", Kind = ProjectItemKind.Agent, Title = "Claude Code", AgentId = "claude", Surface = AgentSurface.Gui };
        var remoteRuntime = AppHost.Get<Octopus.App.Remote.RemoteClientRuntime>();
        using var remoteVm = new RemoteAgentGuiTabViewModel(project, item, remoteRuntime);

        var applied = remoteVm.ApplySnapshot(new Octopus.Remote.Protocol.AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 1,
            State = Octopus.Remote.Protocol.AcpStates.Ready,
            AgentId = "codex",
            AgentName = "Codex",
            PendingHandoffBanner = "Switched to Codex · next message carries context from Claude Code",
            SwitchableAgents =
            [
                new Octopus.Remote.Protocol.AcpSwitchableAgentMessage { Id = "codex", Name = "Codex", IsCurrent = true, WasInSession = true },
                new Octopus.Remote.Protocol.AcpSwitchableAgentMessage { Id = "claude", Name = "Claude Code", IsCurrent = false, WasInSession = true },
            ],
            Entries =
            [
                new Octopus.Remote.Protocol.AcpEntryMessage { Id = "e1", Kind = Octopus.Remote.Protocol.AcpEntryKinds.User, Text = "Plan architecture" },
                new Octopus.Remote.Protocol.AcpEntryMessage { Id = "e2", Kind = Octopus.Remote.Protocol.AcpEntryKinds.Assistant, AgentId = "claude", AgentName = "Claude Code", Text = "Here is the plan." },
                new Octopus.Remote.Protocol.AcpEntryMessage
                {
                    Id = "e3",
                    Kind = Octopus.Remote.Protocol.AcpEntryKinds.AgentSwitch,
                    AgentSwitch = new Octopus.Remote.Protocol.AcpAgentSwitchMessage
                    {
                        FromAgentId = "claude",
                        FromAgentName = "Claude Code",
                        ToAgentId = "codex",
                        ToAgentName = "Codex",
                        Status = "pending",
                        TurnCount = 2,
                        ChangedFileCount = 1,
                    },
                },
            ],
        });

        Assert.True(applied);
        Assert.Equal("codex", remoteVm.AgentId);
        Assert.Equal("Codex", remoteVm.AgentName);
        Assert.True(remoteVm.CanSwitchAgent);
        Assert.Equal(2, remoteVm.SwitchableAgents.Count);
        Assert.True(remoteVm.HasPendingHandoff);
        Assert.Equal(3, remoteVm.Timeline.Count);

        var assistant = Assert.IsType<AssistantTurnItem>(remoteVm.Timeline[1]);
        Assert.Equal("claude", assistant.AgentId);
        Assert.Equal("Claude Code", assistant.AgentName);
        Assert.True(assistant.ShowAgentBadge);

        var divider = Assert.IsType<AgentSwitchDividerItem>(remoteVm.Timeline[2]);
        Assert.Equal("claude", divider.FromAgentId);
        Assert.Equal("codex", divider.ToAgentId);
        Assert.Equal(AgentSwitchDividerStatus.Pending, divider.Status);

        // Apply live update clearing pending banner & marking divider delivered
        var updated = remoteVm.ApplyUpdate(new Octopus.Remote.Protocol.AcpUpdateMessage
        {
            ItemId = item.Id,
            Sequence = 2,
            PendingHandoffBanner = "",
            Upserts =
            [
                new Octopus.Remote.Protocol.AcpEntryMessage
                {
                    Id = "e3",
                    Kind = Octopus.Remote.Protocol.AcpEntryKinds.AgentSwitch,
                    AgentSwitch = new Octopus.Remote.Protocol.AcpAgentSwitchMessage
                    {
                        FromAgentId = "claude",
                        FromAgentName = "Claude Code",
                        ToAgentId = "codex",
                        ToAgentName = "Codex",
                        Status = "delivered",
                        TurnCount = 2,
                        ChangedFileCount = 1,
                    },
                },
            ],
        });

        Assert.True(updated);
        Assert.False(remoteVm.HasPendingHandoff);
        Assert.Equal(AgentSwitchDividerStatus.Delivered, divider.Status);
    }
}
