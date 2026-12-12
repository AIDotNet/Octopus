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

namespace Octopus.App.Tests;

/// <summary>Issue #341: fork a new conversation starting from any specific user or assistant turn in the timeline.</summary>
public sealed class ForkFromTurnTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), "Timed out waiting for condition.");
    }

    private static void ConfigureSession(
        FakeAcpSession session,
        bool supportsFork,
        Action<string, FakeAcpSession>? onPrompt = null,
        Func<FakeAcpSession, string?, string?, CancellationToken, Task<AcpSessionStartResult>>? onFork = null)
    {
        session.Initialized = new AcpInitializeResult
        {
            ProtocolVersion = 1,
            AgentCapabilities = new AcpAgentCapabilities
            {
                SessionCapabilities = new AcpSessionCapabilities { SupportsFork = supportsFork },
            },
        };
        session.PromptHandler = (s, text, _, _) =>
        {
            onPrompt?.Invoke(text, s);
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };
        if (onFork is not null)
        {
            session.ForkSessionHandler = onFork;
        }
    }

    [AvaloniaFact]
    public async Task Fork_earlier_assistant_turn_uses_native_cursor_when_available()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-fork-turn-cursor-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var turnIndex = 0;
        string? capturedCursor = null;
        fakeFactory.ConfigureNext = s => ConfigureSession(
            s,
            supportsFork: true,
            onPrompt: (text, sess) =>
            {
                turnIndex++;
                sess.Emit(new AcpTextDeltaEvent("message", $"Reply {turnIndex} for {text}", null));
                sess.Emit(new AcpCursorUpdatedEvent(new AcpCursorUpdate { CursorId = $"cur-{turnIndex}" }));
            },
            onFork: (_, _, cursorId, _) =>
            {
                capturedCursor = cursorId;
                return Task.FromResult(new AcpSessionStartResult { Kind = "fork", SessionId = "sess-fork-cur-1" });
            });

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "fork-turn-cursor");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.CanForkSession);

            vm.InputText = "First question";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.Timeline.OfType<AssistantTurnItem>().Count() == 1);

            vm.InputText = "Second question";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.Timeline.OfType<AssistantTurnItem>().Count() == 2);

            var firstAssistant = vm.Timeline.OfType<AssistantTurnItem>().First();
            Assert.True(firstAssistant.CanFork);
            Assert.Equal("cur-1", firstAssistant.AfterTurnCursorId);

            await vm.ForkFromTurnAsync(firstAssistant);

            Assert.Equal("cur-1", capturedCursor);
            var forkedItem = project.Items[^1];
            Assert.NotEqual(item.Id, forkedItem.Id);
            Assert.Equal("sess-fork-cur-1", forkedItem.Launch?.SessionId);
            Assert.Null(forkedItem.Launch?.DraftText);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            window.Content = null;
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAllAsync();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Fork_earlier_assistant_turn_without_cursor_hydrates_sliced_prefix_and_carries_fork_handoff()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-fork-turn-portable-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var turnIndex = 0;
        fakeFactory.ConfigureNext = s => ConfigureSession(
            s,
            supportsFork: false,
            onPrompt: (text, sess) =>
            {
                turnIndex++;
                sess.Emit(new AcpTextDeltaEvent("message", $"Answer {turnIndex}: {text}", null));
            });

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "fork-turn-portable");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        Window? forkedWindow = null;
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "Step one alpha";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.Timeline.OfType<AssistantTurnItem>().Count() == 1);

            vm.InputText = "Step two beta";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.Timeline.OfType<AssistantTurnItem>().Count() == 2);

            fakeFactory.ConfigureNext = s => ConfigureSession(
                s,
                supportsFork: false,
                onPrompt: (_, sess) => sess.Emit(new AcpTextDeltaEvent("message", "Branched answer", null)));

            var firstAssistant = vm.Timeline.OfType<AssistantTurnItem>().First();
            await vm.ForkFromTurnAsync(firstAssistant);

            var forkedItem = project.Items[^1];
            Assert.NotEqual(item.Id, forkedItem.Id);
            Assert.Null(forkedItem.Launch?.SessionId);

            var forkedView = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, forkedItem));
            var forkedVm = Assert.IsType<AgentGuiTabViewModel>(forkedView.DataContext);
            forkedWindow = new Window { Width = 960, Height = 640, Content = forkedView };
            forkedWindow.Show();
            await WaitUntilAsync(() => forkedVm.State == AgentGuiState.Ready);

            // Only the first turn (U1 + A1) is hydrated; Step two beta is excluded.
            var users = forkedVm.Timeline.OfType<UserTurnItem>().ToList();
            var assistants = forkedVm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Single(users);
            Assert.Equal("Step one alpha", users[0].PromptText);
            Assert.Single(assistants);
            Assert.Contains("Answer 1: Step one alpha", assistants[0].MarkdownText);
            Assert.True(forkedVm.HasPendingHandoff);
            Assert.True(forkedVm.PendingHandoff?.IsFork);

            var forkedSession = fakeFactory.Created[^1];
            forkedVm.InputText = "Explore branch B";
            await forkedVm.SendPromptAsync();
            await WaitUntilAsync(() => !forkedVm.IsTurnActive && forkedSession.SentPrompts.Count == 1);

            var sent = forkedSession.SentPrompts[0].Text;
            Assert.Contains("Step one alpha", sent);
            Assert.Contains("Answer 1: Step one alpha", sent);
            Assert.DoesNotContain("Step two beta", sent);
            Assert.Contains("Explore branch B", sent);
            Assert.False(forkedVm.HasPendingHandoff);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            if (forkedWindow is not null)
            {
                forkedWindow.Content = null;
                forkedWindow.Close();
            }
            window.Content = null;
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAllAsync();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Fork_latest_assistant_turn_uses_native_head_fork_when_supported()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-fork-turn-head-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var forkCalled = false;
        var capturedCursor = (string?)"unset";
        fakeFactory.ConfigureNext = s => ConfigureSession(
            s,
            supportsFork: true,
            onPrompt: (text, sess) => sess.Emit(new AcpTextDeltaEvent("message", $"Echo: {text}", null)),
            onFork: (_, _, cursorId, _) =>
            {
                forkCalled = true;
                capturedCursor = cursorId;
                return Task.FromResult(new AcpSessionStartResult { Kind = "fork", SessionId = "sess-head-fork" });
            });

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "fork-turn-head");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("claude", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.CanForkSession);

            vm.InputText = "Only turn";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.Timeline.OfType<AssistantTurnItem>().Count() == 1);

            var latestAssistant = vm.Timeline.OfType<AssistantTurnItem>().Single();
            await vm.ForkFromTurnAsync(latestAssistant);

            Assert.True(forkCalled);
            Assert.Null(capturedCursor);
            var forkedItem = project.Items[^1];
            Assert.Equal("sess-head-fork", forkedItem.Launch?.SessionId);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            window.Content = null;
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAllAsync();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Fork_user_turn_branches_before_turn_and_prefills_prompt_as_draft()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-fork-user-turn-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var turnIndex = 0;
        fakeFactory.ConfigureNext = s => ConfigureSession(
            s,
            supportsFork: false,
            onPrompt: (text, sess) =>
            {
                turnIndex++;
                sess.Emit(new AcpTextDeltaEvent("message", $"Reply {turnIndex}: {text}", null));
            });

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "fork-user-turn");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        Window? forkedWindow = null;
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "First prompt";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.Timeline.OfType<AssistantTurnItem>().Count() == 1);

            vm.InputText = "Second prompt to revise";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.Timeline.OfType<AssistantTurnItem>().Count() == 2);

            fakeFactory.ConfigureNext = s => ConfigureSession(s, supportsFork: false);

            var secondUser = vm.Timeline.OfType<UserTurnItem>().ElementAt(1);
            Assert.True(secondUser.CanFork);
            await vm.ForkFromTurnAsync(secondUser);

            var forkedItem = project.Items[^1];
            Assert.NotEqual(item.Id, forkedItem.Id);

            var forkedView = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, forkedItem));
            var forkedVm = Assert.IsType<AgentGuiTabViewModel>(forkedView.DataContext);
            forkedWindow = new Window { Width = 960, Height = 640, Content = forkedView };
            forkedWindow.Show();
            await WaitUntilAsync(() => forkedVm.State == AgentGuiState.Ready);

            // Prior turn (U1 + A1) is kept; U2 is staged in the composer as a draft to edit and resend.
            Assert.Equal("Second prompt to revise", forkedVm.InputText);
            var users = forkedVm.Timeline.OfType<UserTurnItem>().ToList();
            Assert.Single(users);
            Assert.Equal("First prompt", users[0].PromptText);
            Assert.True(forkedVm.HasPendingHandoff);
            Assert.True(forkedVm.PendingHandoff?.IsFork);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            if (forkedWindow is not null)
            {
                forkedWindow.Content = null;
                forkedWindow.Close();
            }
            window.Content = null;
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAllAsync();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
