using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Regression tests for GUI chat edit-and-resend (#215): editing a sent user turn replaces the original message and
/// everything after it in both the visible timeline and the agent's backend session context.
/// </summary>
public sealed class EditAndResendTests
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

    private static (AgentGuiTabView View, AgentGuiTabViewModel Vm, Window Window, string TempDir, FakeAcpSessionFactory Factory) OpenGuiTab()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-edit-resend-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "edit-resend-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();

        var item = opener.OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 920, Height = 640, Content = view };
        window.Show();
        return (view, vm, window, tempDir, fakeFactory);
    }

    [AvaloniaFact]
    public async Task Editing_first_message_replaces_it_and_starts_fresh_session_without_old_context()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var promptsBySession = new List<(FakeAcpSession Session, string Prompt)>();
        var startResumeIds = new List<string?>();

        void Configure(FakeAcpSession session)
        {
            session.StartHandler = (_, resumeId) => startResumeIds.Add(resumeId);
            session.PromptHandler = (s, prompt, _, _) =>
            {
                promptsBySession.Add((s, prompt));
                s.Emit(new AcpTextDeltaEvent("assistant", $"Reply to: {prompt}", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = Configure;
        var (_, vm, window, tempDir, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var firstSession = fakeFactory.Created[^1];

            // Send original message A.
            vm.InputText = "Original message A";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            var originalUser = Assert.IsType<UserTurnItem>(vm.Timeline[0]);
            Assert.Equal("Original message A", originalUser.PromptText);

            // Enter edit mode on message A.
            originalUser.ReuseCommand.Execute(null);
            Assert.True(vm.IsEditingTurn);
            Assert.True(originalUser.IsBeingEdited);
            Assert.Equal("Original message A", vm.InputText);

            // Edit to A' and resend; the next ConnectAsync starts a clean session.
            fakeFactory.ConfigureNext = Configure;
            vm.InputText = "Edited message A prime";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && promptsBySession.Count == 2);

            Assert.False(vm.IsEditingTurn);
            Assert.False(originalUser.IsBeingEdited);

            // Original message A and its reply must be completely removed from Timeline.
            var users = vm.Timeline.OfType<UserTurnItem>().ToList();
            var assistants = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Single(users);
            Assert.Single(assistants);
            Assert.Equal("Edited message A prime", users[0].PromptText);
            Assert.Contains("Reply to: Edited message A prime", assistants[0].MarkdownText);
            Assert.DoesNotContain(vm.Timeline, item => ReferenceEquals(item, originalUser));

            // Backend session must be a brand-new session (resumeId == null) that only saw A'.
            var secondSession = fakeFactory.Created[^1];
            Assert.NotSame(firstSession, secondSession);
            Assert.Null(startResumeIds[^1]);
            Assert.Same(secondSession, promptsBySession[1].Session);
            Assert.Equal("Edited message A prime", promptsBySession[1].Prompt);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Editing_later_message_preserves_prior_turns_removes_subsequent_turns_and_syncs_context()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var promptsBySession = new List<(FakeAcpSession Session, string Prompt)>();

        void Configure(FakeAcpSession session)
        {
            session.PromptHandler = (s, prompt, _, _) =>
            {
                promptsBySession.Add((s, prompt));
                var reply = prompt.Contains("Turn 1") && !prompt.Contains("Turn 2")
                    ? "Answer 1"
                    : prompt.Contains("Turn 2 edited")
                        ? "Answer 2 edited"
                        : $"Reply to: {prompt}";
                s.Emit(new AcpTextDeltaEvent("assistant", reply, null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = Configure;
        var (_, vm, window, tempDir, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var initialSession = fakeFactory.Created[^1];

            // Build a 3-turn conversation: U1/A1, U2/A2, U3/A3.
            vm.InputText = "Turn 1";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            vm.InputText = "Turn 2 original";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 4);

            vm.InputText = "Turn 3 follow-up";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 6);

            // Edit Turn 2 -> Turn 2 edited.
            var turn2 = Assert.IsType<UserTurnItem>(vm.Timeline[2]);
            turn2.ReuseCommand.Execute(null);
            Assert.True(vm.IsEditingTurn);

            fakeFactory.ConfigureNext = Configure;
            vm.InputText = "Turn 2 edited";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && promptsBySession.Count == 4);

            // Timeline keeps [U1, A1] and replaces [U2, A2, U3, A3] with [U2', A2'].
            var users = vm.Timeline.OfType<UserTurnItem>().ToList();
            var assistants = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Equal(2, users.Count);
            Assert.Equal(2, assistants.Count);
            Assert.Equal("Turn 1", users[0].PromptText);
            Assert.Equal("Turn 2 edited", users[1].PromptText);
            Assert.Equal("Turn 2 edited", users[1].DisplayText);
            Assert.Contains("Answer 1", assistants[0].MarkdownText);
            Assert.Contains("Answer 2 edited", assistants[1].MarkdownText);

            // New backend session receives preserved Turn 1 / Answer 1 context + Turn 2 edited, never Turn 2 original or Turn 3.
            var rebuiltSession = fakeFactory.Created[^1];
            Assert.NotSame(initialSession, rebuiltSession);
            var sentPrompt = promptsBySession[^1].Prompt;
            Assert.Contains(UserTurnItem.EditedContextOpen, sentPrompt);
            Assert.Contains("Turn 1", sentPrompt);
            Assert.Contains("Answer 1", sentPrompt);
            Assert.EndsWith("Turn 2 edited", sentPrompt);
            Assert.DoesNotContain("Turn 2 original", sentPrompt);
            Assert.DoesNotContain("Turn 3 follow-up", sentPrompt);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Editing_later_message_uses_native_cursor_fork_when_supported()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var prompts = new List<string>();
        var startResumeIds = new List<string?>();
        string? forkedCursorId = null;

        void Configure(FakeAcpSession session)
        {
            session.Initialized = new AcpInitializeResult
            {
                ProtocolVersion = 1,
                AgentCapabilities = new()
                {
                    SessionCapabilities = new() { SupportsFork = true },
                },
            };
            session.StartHandler = (_, resumeId) => startResumeIds.Add(resumeId);
            session.ForkSessionHandler = (_, _, cursorId, _) =>
            {
                forkedCursorId = cursorId;
                return Task.FromResult(new AcpSessionStartResult
                {
                    Kind = "fork",
                    SessionId = "forked-at-turn-1",
                });
            };
            session.PromptHandler = (s, prompt, _, _) =>
            {
                prompts.Add(prompt);
                s.Emit(new AcpTextDeltaEvent("assistant", $"Reply: {prompt}", null));
                if (prompts.Count == 1)
                {
                    s.Emit(new AcpCursorUpdatedEvent(new AcpCursorUpdate { CursorId = "cursor-after-turn-1" }));
                }
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        fakeFactory.ConfigureNext = Configure;
        var (_, vm, window, tempDir, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "First turn";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            vm.InputText = "Second turn wrong";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 4);

            var secondTurn = Assert.IsType<UserTurnItem>(vm.Timeline[2]);
            Assert.Equal("cursor-after-turn-1", secondTurn.BeforeTurnCursorId);

            secondTurn.ReuseCommand.Execute(null);
            fakeFactory.ConfigureNext = Configure;
            vm.InputText = "Second turn fixed";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && prompts.Count == 3);

            Assert.Equal("cursor-after-turn-1", forkedCursorId);
            Assert.Equal("forked-at-turn-1", startResumeIds[^1]);
            // Native cursor fork already has Turn 1 in backend history, so no hidden preamble is injected.
            Assert.Equal("Second turn fixed", prompts[^1]);
            var users = vm.Timeline.OfType<UserTurnItem>().ToList();
            Assert.Equal(["First turn", "Second turn fixed"], users.Select(u => u.PromptText).ToArray());
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Cancelling_edit_restores_previous_draft_without_modifying_timeline()
    {
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, prompt, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("assistant", $"Reply: {prompt}", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var (_, vm, window, tempDir, _) = OpenGuiTab();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "Sent message";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Timeline.Count == 2);

            vm.InputText = "Unsent draft";
            var sentTurn = Assert.IsType<UserTurnItem>(vm.Timeline[0]);
            sentTurn.ReuseCommand.Execute(null);

            Assert.True(vm.IsEditingTurn);
            Assert.True(sentTurn.IsBeingEdited);
            Assert.Equal("Sent message", vm.InputText);

            vm.CancelEditTurnCommand.Execute(null);

            Assert.False(vm.IsEditingTurn);
            Assert.False(sentTurn.IsBeingEdited);
            Assert.Equal("Unsent draft", vm.InputText);
            Assert.Equal(2, vm.Timeline.Count);
            Assert.Same(sentTurn, vm.Timeline[0]);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void UserTurnItem_strips_replayed_edited_context_wrapper()
    {
        var replayed = $"{UserTurnItem.EditedContextOpen}\n[User]\nOld prior\n{UserTurnItem.EditedContextClose}\n\nActual edited prompt";
        var item = new UserTurnItem(replayed);

        Assert.Equal("Actual edited prompt", item.DisplayText);
        Assert.Equal("Actual edited prompt", item.PromptText);
    }
}
