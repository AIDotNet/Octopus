using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Settings.General;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Issue #334: safe automatic recovery of interrupted turns across restarts with tool-in-flight downgrade bar.</summary>
public sealed class AutoResumeInterruptedTurnTests
{
    [AvaloniaFact]
    public async Task Restored_session_with_pending_turn_auto_resumes_once_and_clears_flag()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-auto-resume-").FullName;
        Window? window = null;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        try
        {
            var (project, item) = await CreateRestoredAgentItemAsync(tempDir, pendingTurn: true);
            var expectedPrompt = AppLangResources.Get(AppLangResourceKind.AgentGuiInterruptedTurnResumePrompt);

            fakeFactory.ConfigureNext = session =>
            {
                session.SessionId = "acp-resume-1";
                session.StartHandler = (s, _) =>
                {
                    s.Emit(new AcpUserMessageEvent("Implement issue 334", "u1") { IsReplay = true });
                    s.Emit(new AcpTextDeltaEvent("assistant", "Starting implementation...", "m1") { IsReplay = true });
                };
            };

            var registry = AppHost.Get<ITabContentRegistry>();
            var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window = new Window { Width = 1100, Height = 760, Content = view };
            window.Show();

            vm.EnsureStarted();
            await WaitUntilAsync(() => fakeFactory.Created.Count == 1 && fakeFactory.Created[0].SentPrompts.Count == 1, ct);
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive, ct);

            var firstSession = fakeFactory.Created[0];
            Assert.Single(firstSession.SentPrompts);
            Assert.Equal(expectedPrompt, firstSession.SentPrompts[0].Text);
            Assert.Empty(firstSession.SentPrompts[0].Attachments ?? []);
            Assert.False(item.PendingTurn);
            Assert.False(vm.ShowInterruptedTurnBar);

            // Reconnecting in the same app run must not auto-resume a second time.
            vm.ReconnectCommand.Execute(null);
            await WaitUntilAsync(() => fakeFactory.Created.Count == 2 && vm.State == AgentGuiState.Ready, ct);
            await PumpUiAsync(ct);

            Assert.Empty(fakeFactory.Created[1].SentPrompts);
            Assert.False(vm.ShowInterruptedTurnBar);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            CloseWindowAndDeleteTemp(window, tempDir);
        }
    }

    [AvaloniaFact]
    public async Task Auto_resume_off_shows_bar_and_continue_preserves_draft_input_and_attachments()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-auto-resume-off-").FullName;
        Window? window = null;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s => s.Terminal.AutoResumeInterruptedTurns = false);

            var (project, item) = await CreateRestoredAgentItemAsync(tempDir, pendingTurn: true);
            var expectedPrompt = AppLangResources.Get(AppLangResourceKind.AgentGuiInterruptedTurnResumePrompt);

            fakeFactory.ConfigureNext = session =>
            {
                session.SessionId = "acp-resume-off";
                session.StartHandler = (s, _) =>
                {
                    s.Emit(new AcpUserMessageEvent("Refactor service", "u1") { IsReplay = true });
                    s.Emit(new AcpTextDeltaEvent("assistant", "Halfway done.", "m1") { IsReplay = true });
                };
            };

            var registry = AppHost.Get<ITabContentRegistry>();
            var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window = new Window { Width = 1100, Height = 760, Content = view };
            window.Show();

            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.ShowInterruptedTurnBar, ct);
            await PumpUiAsync(ct);

            var session = Assert.Single(fakeFactory.Created);
            Assert.Empty(session.SentPrompts);
            Assert.True(item.PendingTurn);
            Assert.False(vm.InterruptedTurnHasInFlightTool);
            var strip = view.FindControl<Control>("InterruptedTurnStrip");
            Assert.NotNull(strip);
            Assert.True(strip.IsEffectivelyVisible);

            // Stage unsent user draft text and attachment before clicking Continue turn.
            var draftFile = Path.Combine(tempDir, "draft.txt");
            await File.WriteAllTextAsync(draftFile, "draft note", ct);
            vm.InputText = "my unsent draft";
            vm.AddAttachment(new AcpPromptAttachment
            {
                Kind = "file",
                Path = draftFile,
                DisplayName = "draft.txt",
            });
            Assert.Single(vm.Attachments);

            Assert.True(vm.ContinueInterruptedTurnCommand.CanExecute(null));
            await vm.ContinueInterruptedTurnCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => session.SentPrompts.Count == 1 && vm.State == AgentGuiState.Ready && !vm.IsTurnActive, ct);

            // Resume prompt goes through the dedicated text-only path without touching InputText or Attachments.
            Assert.Equal(expectedPrompt, session.SentPrompts[0].Text);
            Assert.Empty(session.SentPrompts[0].Attachments ?? []);
            Assert.Equal("my unsent draft", vm.InputText);
            Assert.Single(vm.Attachments);
            Assert.False(vm.ShowInterruptedTurnBar);
            Assert.False(item.PendingTurn);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            CloseWindowAndDeleteTemp(window, tempDir);
        }
    }

    [AvaloniaFact]
    public async Task Dismiss_and_manual_send_each_clear_interrupted_turn_bar_and_pending_flag()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-auto-resume-dismiss-").FullName;
        Window? window1 = null;
        Window? window2 = null;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s => s.Terminal.AutoResumeInterruptedTurns = false);

            var (project1, item1) = await CreateRestoredAgentItemAsync(tempDir, pendingTurn: true, sessionId: "acp-dismiss-1");
            fakeFactory.ConfigureNext = session =>
            {
                session.SessionId = "acp-dismiss-1";
                session.StartHandler = (s, _) =>
                {
                    s.Emit(new AcpUserMessageEvent("First task", "u1") { IsReplay = true });
                    s.Emit(new AcpTextDeltaEvent("assistant", "Partial output", "m1") { IsReplay = true });
                };
            };

            var registry = AppHost.Get<ITabContentRegistry>();
            var view1 = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project1, item1));
            var vm1 = Assert.IsType<AgentGuiTabViewModel>(view1.DataContext);
            window1 = new Window { Width = 1100, Height = 760, Content = view1 };
            window1.Show();

            vm1.EnsureStarted();
            await WaitUntilAsync(() => vm1.State == AgentGuiState.Ready && vm1.ShowInterruptedTurnBar, ct);

            vm1.DismissInterruptedTurnCommand.Execute(null);
            Assert.False(vm1.ShowInterruptedTurnBar);
            Assert.False(item1.PendingTurn);
            Assert.Empty(fakeFactory.Created[0].SentPrompts);

            // Second restored item: sending a manual prompt dismisses the bar automatically.
            var (project2, item2) = await CreateRestoredAgentItemAsync(tempDir, pendingTurn: true, sessionId: "acp-manual-2");
            fakeFactory.ConfigureNext = session =>
            {
                session.SessionId = "acp-manual-2";
                session.StartHandler = (s, _) =>
                {
                    s.Emit(new AcpUserMessageEvent("Second task", "u1") { IsReplay = true });
                    s.Emit(new AcpTextDeltaEvent("assistant", "Partial output 2", "m1") { IsReplay = true });
                };
            };

            var view2 = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project2, item2));
            var vm2 = Assert.IsType<AgentGuiTabViewModel>(view2.DataContext);
            window2 = new Window { Width = 1100, Height = 760, Content = view2 };
            window2.Show();

            vm2.EnsureStarted();
            await WaitUntilAsync(() => vm2.State == AgentGuiState.Ready && vm2.ShowInterruptedTurnBar, ct);

            vm2.InputText = "Actually do something else";
            await vm2.SendPromptAsync();
            await WaitUntilAsync(() => fakeFactory.Created[1].SentPrompts.Count == 1 && vm2.State == AgentGuiState.Ready, ct);

            Assert.False(vm2.ShowInterruptedTurnBar);
            Assert.False(item2.PendingTurn);
            Assert.Equal("Actually do something else", fakeFactory.Created[1].SentPrompts[0].Text);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            CloseWindowAndDeleteTemp(window1, null);
            CloseWindowAndDeleteTemp(window2, tempDir);
        }
    }

    [AvaloniaFact]
    public async Task In_flight_tool_call_in_last_turn_downgrades_auto_resume_to_bar()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-auto-resume-tool-").FullName;
        Window? window = null;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s => s.Terminal.AutoResumeInterruptedTurns = true);

            var (project, item) = await CreateRestoredAgentItemAsync(tempDir, pendingTurn: true, sessionId: "acp-tool-1");
            fakeFactory.ConfigureNext = session =>
            {
                session.SessionId = "acp-tool-1";
                session.StartHandler = (s, _) =>
                {
                    s.Emit(new AcpUserMessageEvent("Deploy database migration", "u1") { IsReplay = true });
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-inflight-1",
                        Kind = "execute",
                        Title = "Run migration script",
                        Status = "in_progress",
                    })
                    {
                        IsReplay = true,
                    });
                };
            };

            var registry = AppHost.Get<ITabContentRegistry>();
            var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window = new Window { Width = 1100, Height = 760, Content = view };
            window.Show();

            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.ShowInterruptedTurnBar, ct);
            await PumpUiAsync(ct);

            var lastAssistant = vm.Timeline.OfType<AssistantTurnItem>().Last();
            Assert.Contains(lastAssistant.ToolCalls, tc => tc.IsRunning);
            Assert.Empty(fakeFactory.Created.Single().SentPrompts);
            Assert.True(vm.ShowInterruptedTurnBar);
            Assert.True(vm.InterruptedTurnHasInFlightTool);
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.AgentGuiInterruptedTurnToolInFlightMessage),
                vm.InterruptedTurnMessage);
            var strip = view.FindControl<Control>("InterruptedTurnStrip");
            Assert.NotNull(strip);
            Assert.True(strip.IsEffectivelyVisible);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            CloseWindowAndDeleteTemp(window, tempDir);
        }
    }

    [AvaloniaFact]
    public async Task Collab_child_and_fresh_non_resumed_session_do_not_auto_send()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-auto-resume-skip-").FullName;
        Window? childWindow = null;
        Window? freshWindow = null;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(tempDir, "skip-resume-project");
            var parent = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "opencode",
                Title = "Parent",
                Surface = AgentSurface.Gui,
                AcpSessionId = "acp-parent",
            };
            var child = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "opencode",
                Title = "Collab worker",
                Surface = AgentSurface.Gui,
                AcpSessionId = "acp-child",
                ParentItemId = parent.Id,
                PendingTurn = true,
            };
            var fallbackNew = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "opencode",
                Title = "Expired session",
                Surface = AgentSurface.Gui,
                AcpSessionId = "acp-expired",
                PendingTurn = true,
            };
            projects.AddItem(project, parent);
            projects.AddItem(project, child, activate: false);
            projects.AddItem(project, fallbackNew, activate: false);
            await projects.FlushAsync();
            await projects.LoadAsync();

            var restoredProject = projects.Projects.Single(p => p.Id == project.Id);
            var restoredChild = restoredProject.Items.Single(i => i.Id == child.Id);
            var restoredFallback = restoredProject.Items.Single(i => i.Id == fallbackNew.Id);
            Assert.True(projects.WasRestored(restoredChild.Id));
            Assert.True(projects.WasRestored(restoredFallback.Id));

            // 1) Collab child must never auto-resume or show the recovery bar even when session/load replays history.
            fakeFactory.ConfigureNext = session =>
            {
                session.SessionId = "acp-child";
                session.StartHandler = (s, _) =>
                {
                    s.Emit(new AcpUserMessageEvent("Delegated task", "u1") { IsReplay = true });
                    s.Emit(new AcpTextDeltaEvent("assistant", "Working on delegation", "m1") { IsReplay = true });
                };
            };

            var registry = AppHost.Get<ITabContentRegistry>();
            var childView = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(restoredProject, restoredChild));
            var childVm = Assert.IsType<AgentGuiTabViewModel>(childView.DataContext);
            childWindow = new Window { Width = 1100, Height = 760, Content = childView };
            childWindow.Show();

            childVm.EnsureStarted();
            await WaitUntilAsync(() => childVm.State == AgentGuiState.Ready, ct);
            await PumpUiAsync(ct);

            Assert.Empty(fakeFactory.Created[0].SentPrompts);
            Assert.False(childVm.ShowInterruptedTurnBar);
            Assert.False(restoredChild.PendingTurn);

            // 2) Fresh non-resumed session (session/load fell back to session/new with empty Timeline) must not auto-send.
            fakeFactory.ConfigureNext = session =>
            {
                session.StartAsyncHandler = (_, _, _) => Task.FromResult(new AcpSessionStartResult
                {
                    Kind = "new",
                    SessionId = "acp-fresh-new",
                });
            };

            var freshView = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(restoredProject, restoredFallback));
            var freshVm = Assert.IsType<AgentGuiTabViewModel>(freshView.DataContext);
            freshWindow = new Window { Width = 1100, Height = 760, Content = freshView };
            freshWindow.Show();

            freshVm.EnsureStarted();
            await WaitUntilAsync(() => freshVm.State == AgentGuiState.Ready, ct);
            await PumpUiAsync(ct);

            Assert.Empty(freshVm.Timeline);
            Assert.Empty(fakeFactory.Created[1].SentPrompts);
            Assert.False(freshVm.ShowInterruptedTurnBar);
            Assert.False(restoredFallback.PendingTurn);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            CloseWindowAndDeleteTemp(childWindow, null);
            CloseWindowAndDeleteTemp(freshWindow, tempDir);
        }
    }

    [AvaloniaFact]
    public async Task Disposing_mid_turn_preserves_pending_turn_while_manual_cancel_clears_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-auto-resume-dispose-").FullName;
        Window? window1 = null;
        Window? window2 = null;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(tempDir, "dispose-mid-turn");
            var opener = AppHost.Get<IItemOpener>();
            var registry = AppHost.Get<ITabContentRegistry>();

            // 1) Disposing mid-turn (simulated app shutdown/restart) must keep PendingTurn == true.
            var promptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var promptExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fakeFactory.ConfigureNext = session =>
            {
                session.PromptHandler = async (_, _, _, token) =>
                {
                    promptEntered.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, token);
                        return new AcpPromptResult { StopReason = "end_turn" };
                    }
                    finally
                    {
                        promptExited.TrySetResult();
                    }
                };
            };

            var item1 = opener.OpenAgent("opencode")!;
            var view1 = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item1));
            var vm1 = Assert.IsType<AgentGuiTabViewModel>(view1.DataContext);
            window1 = new Window { Width = 1100, Height = 760, Content = view1 };
            window1.Show();

            vm1.EnsureStarted();
            await WaitUntilAsync(() => vm1.State == AgentGuiState.Ready, ct);

            vm1.InputText = "Long running task";
            var sendTask = vm1.SendPromptAsync();
            await promptEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(item1.PendingTurn);

            // Dispose mid-turn (mirrors ShellViewModel.ShutDownAsync -> Workspace.CloseAllAsync -> Dispose).
            vm1.Dispose();
            await promptExited.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await sendTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await PumpUiAsync(ct);

            Assert.True(item1.PendingTurn);

            // 2) User-cancelled turn must clear PendingTurn == false so cancelled turns never resume.
            var cancelPromptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelSignalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fakeFactory.ConfigureNext = session =>
            {
                session.CancelHandler = _ =>
                {
                    cancelSignalled.TrySetResult();
                    return Task.CompletedTask;
                };
                session.PromptHandler = async (_, _, _, token) =>
                {
                    cancelPromptEntered.TrySetResult();
                    await cancelSignalled.Task.WaitAsync(token);
                    return new AcpPromptResult { StopReason = "cancelled" };
                };
            };

            var item2 = opener.OpenAgent("opencode")!;
            var view2 = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item2));
            var vm2 = Assert.IsType<AgentGuiTabViewModel>(view2.DataContext);
            window2 = new Window { Width = 1100, Height = 760, Content = view2 };
            window2.Show();

            vm2.EnsureStarted();
            await WaitUntilAsync(() => vm2.State == AgentGuiState.Ready, ct);

            vm2.InputText = "Task I will cancel";
            var cancelTurnTask = vm2.SendPromptAsync();
            await cancelPromptEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(item2.PendingTurn);

            await vm2.CancelTurnAsync();
            await cancelTurnTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await WaitUntilAsync(() => vm2.State == AgentGuiState.Ready && !vm2.IsTurnActive, ct);

            Assert.False(item2.PendingTurn);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            CloseWindowAndDeleteTemp(window1, null);
            CloseWindowAndDeleteTemp(window2, tempDir);
        }
    }

    [AvaloniaFact]
    public void General_settings_auto_resume_switch_depends_on_restore_and_resume_settings()
    {
        var settings = AppHost.Get<ISettingsStore>();
        var vm = new GeneralSettingsViewModel(settings, AppHost.Get<IAutoStartService>());

        Assert.True(vm.AutoResumeInterruptedTurns);
        Assert.True(vm.CanAutoResumeInterruptedTurns);

        vm.ResumeAgentsOnRestart = false;
        Assert.False(vm.CanAutoResumeInterruptedTurns);

        vm.ResumeAgentsOnRestart = true;
        Assert.True(vm.CanAutoResumeInterruptedTurns);

        vm.RestoreItemsOnStartup = false;
        Assert.False(vm.CanAutoResumeInterruptedTurns);

        vm.RestoreItemsOnStartup = true;
        vm.AutoResumeInterruptedTurns = false;
        Assert.False(settings.Current.Terminal.AutoResumeInterruptedTurns);
    }

    [AvaloniaFact]
    public async Task Resume_agents_off_clears_pending_turn_and_set_pending_turn_raises_silent_layout_change()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-auto-resume-noresume-").FullName;
        Window? window = null;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s => s.Terminal.ResumeAgentsOnRestart = false);

            var (project, item) = await CreateRestoredAgentItemAsync(tempDir, pendingTurn: true, sessionId: "acp-noresume-1");
            var projects = AppHost.Get<IProjectService>();
            var observedKinds = new List<ProjectChangeKind>();
            void OnChanged(object? sender, ProjectChangedEventArgs e)
            {
                if (ReferenceEquals(e.Item, item)) observedKinds.Add(e.Kind);
            }
            projects.Changed += OnChanged;
            try
            {
                fakeFactory.ConfigureNext = session =>
                {
                    session.SessionId = "acp-fresh-when-off";
                };

                var registry = AppHost.Get<ITabContentRegistry>();
                var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
                var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
                window = new Window { Width = 1100, Height = 760, Content = view };
                window.Show();

                vm.EnsureStarted();
                await WaitUntilAsync(() => vm.State == AgentGuiState.Ready, ct);
                await PumpUiAsync(ct);

                Assert.Empty(fakeFactory.Created.Single().SentPrompts);
                Assert.False(vm.ShowInterruptedTurnBar);
                Assert.False(item.PendingTurn);
                Assert.Contains(ProjectChangeKind.Layout, observedKinds);
                Assert.DoesNotContain(ProjectChangeKind.Items, observedKinds);
            }
            finally
            {
                projects.Changed -= OnChanged;
            }
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            CloseWindowAndDeleteTemp(window, tempDir);
        }
    }

    private static async Task<(Project Project, ProjectItem Item)> CreateRestoredAgentItemAsync(
        string tempDir,
        bool pendingTurn,
        string sessionId = "acp-resume-1")
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "auto-resume-project");
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "opencode",
            Title = "Interrupted task",
            Surface = AgentSurface.Gui,
            AcpSessionId = sessionId,
            PendingTurn = pendingTurn,
        };
        projects.AddItem(project, item);
        await projects.FlushAsync();

        await projects.LoadAsync();
        var restoredProject = projects.Projects.Single(p => p.Id == project.Id);
        var restoredItem = restoredProject.Items.Single(i => i.Id == item.Id);
        Assert.True(projects.WasRestored(restoredItem.Id));
        Assert.Equal(pendingTurn, restoredItem.PendingTurn);
        return (restoredProject, restoredItem);
    }

    private static void CloseWindowAndDeleteTemp(Window? window, string? tempDir)
    {
        if (window is not null)
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        if (tempDir is not null && Directory.Exists(tempDir))
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task PumpUiAsync(CancellationToken ct)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20, ct);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for headless UI condition.");
            }
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15, ct);
        }
    }
}
