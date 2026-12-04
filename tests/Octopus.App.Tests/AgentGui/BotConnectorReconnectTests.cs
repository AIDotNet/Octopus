using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Regression tests verifying that updating a Bot's MCP connector configuration/credentials automatically
/// refreshes live ACP sessions belonging to that Bot so new Bearer tokens take effect immediately instead
/// of failing with stale 401 credentials until the tab is manually reopened.
/// </summary>
public sealed class BotConnectorReconnectTests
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

    private static (AgentGuiTabView View, AgentGuiTabViewModel Vm, Window Window) OpenBotHomeChat(IBotService bots, BotDefinition bot)
    {
        var backing = bots.GetBackingProject(bot);
        var homeItem = backing.Items.Single(i => i.Id == bot.HomeChatId);
        var registry = AppHost.Get<ITabContentRegistry>();
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(backing, homeItem));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 920, Height = 640, Content = view };
        window.Show();
        return (view, vm, window);
    }

    private static string? FindConnectorAuthHeader(FakeAcpSession session, string serverName)
    {
        var srv = session.Callbacks.McpServers?.FirstOrDefault(s => string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase));
        if (srv is null) return null;
        return srv.Headers.TryGetValue("Authorization", out var header) ? header : null;
    }

    [AvaloniaFact, FreshApp]
    public async Task Updating_bot_connector_token_reconnects_idle_acp_session_with_new_authorization_header()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();

        var bot = bots.CreateBot(new NewBotRequest("小李", "opencode", "#c4b5fd", "blank", null));
        var connector = bots.AddConnector(bot.Id, "luckin")!;
        await bots.ConfigureConnectorAsync(bot.Id, connector.Id, connector.Url, "http", null, "expired-token-1");

        var resumeIds = new List<string?>();
        fakeFactory.ConfigureNext = session =>
        {
            session.SessionId = "luckin-acp-session";
            session.StartHandler = (_, resumeId) => resumeIds.Add(resumeId);
        };

        var (_, vm, window) = OpenBotHomeChat(bots, bot);
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && fakeFactory.Created.Count == 1);
            var firstSession = fakeFactory.Created[0];
            Assert.Equal("Bearer expired-token-1", FindConnectorAuthHeader(firstSession, "luckin"));

            // Update the connector's Bearer token while the Home Chat session is idle.
            await bots.ConfigureConnectorAsync(bot.Id, connector.Id, connector.Url, "http", null, "fresh-token-2");

            await WaitUntilAsync(() => fakeFactory.Created.Count == 2 && vm.State == AgentGuiState.Ready);
            var secondSession = fakeFactory.Created[1];
            Assert.NotSame(firstSession, secondSession);
            Assert.Equal("Bearer fresh-token-2", FindConnectorAuthHeader(secondSession, "luckin"));
            // Reconnect resumes the same ACP session id instead of wiping conversation context.
            Assert.Equal("luckin-acp-session", resumeIds[^1]);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Updating_bot_connector_mid_turn_waits_for_turn_to_finish_then_reconnects_before_queued_prompt()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();

        var bot = bots.CreateBot(new NewBotRequest("小李", "opencode", "#c4b5fd", "blank", null));
        var connector = bots.AddConnector(bot.Id, "luckin")!;
        await bots.ConfigureConnectorAsync(bot.Id, connector.Id, connector.Url, "http", null, "old-token");

        var firstTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptsBySession = new List<(FakeAcpSession Session, string Prompt)>();

        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = async (s, prompt, _, _) =>
            {
                promptsBySession.Add((s, prompt));
                if (promptsBySession.Count == 1)
                {
                    firstTurnStarted.TrySetResult();
                    await releaseFirstTurn.Task;
                }
                s.Emit(new AcpTextDeltaEvent("assistant", $"OK: {prompt}", null));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var (_, vm, window) = OpenBotHomeChat(bots, bot);
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && fakeFactory.Created.Count == 1);
            var firstSession = fakeFactory.Created[0];
            Assert.Equal("Bearer old-token", FindConnectorAuthHeader(firstSession, "luckin"));

            // Start turn 1 and wait until it is actively running.
            vm.InputText = "点一杯生椰拿铁";
            var turn1Task = vm.SendPromptAsync();
            await firstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));

            // Update connector token mid-turn AND queue a follow-up prompt.
            await bots.ConfigureConnectorAsync(bot.Id, connector.Id, connector.Url, "http", null, "fresh-token");
            vm.InputText = "再试试看";
            await vm.SendPromptAsync();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            // Active turn must NOT be aborted by the connector change.
            Assert.Single(fakeFactory.Created);

            // Finish turn 1; tab should reconnect with the new token BEFORE dispatching the queued follow-up.
            releaseFirstTurn.TrySetResult();
            await turn1Task;

            await WaitUntilAsync(() => fakeFactory.Created.Count == 2 && promptsBySession.Count == 2 && vm.State == AgentGuiState.Ready);
            var secondSession = fakeFactory.Created[1];
            Assert.Equal("Bearer fresh-token", FindConnectorAuthHeader(secondSession, "luckin"));
            Assert.Same(firstSession, promptsBySession[0].Session);
            Assert.Same(secondSession, promptsBySession[1].Session);
            Assert.Equal("再试试看", promptsBySession[1].Prompt);
        }
        finally
        {
            releaseFirstTurn.TrySetResult();
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Updating_another_bots_connector_does_not_reconnect_unrelated_bot_chat()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();

        var botA = bots.CreateBot(new NewBotRequest("Bot A", "opencode", "#c4b5fd", "blank", null));
        var botB = bots.CreateBot(new NewBotRequest("Bot B", "opencode", "#5b5bd6", "blank", null));
        var connB = bots.AddConnector(botB.Id, "luckin")!;

        var (_, vmA, window) = OpenBotHomeChat(bots, botA);
        try
        {
            await WaitUntilAsync(() => vmA.State == AgentGuiState.Ready && fakeFactory.Created.Count == 1);

            await bots.ConfigureConnectorAsync(botB.Id, connB.Id, connB.Url, "http", null, "bot-b-token");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(fakeFactory.Created);
        }
        finally
        {
            await vmA.CloseAsync();
            vmA.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Updating_bot_connector_while_connect_is_in_flight_triggers_follow_up_reconnect()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();

        var bot = bots.CreateBot(new NewBotRequest("小李", "opencode", "#c4b5fd", "blank", null));
        var connector = bots.AddConnector(bot.Id, "luckin")!;
        await bots.ConfigureConnectorAsync(bot.Id, connector.Id, connector.Url, "http", null, "initial-token");

        var firstStartEntered = new ManualResetEventSlim(false);
        var releaseFirstStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var createdCount = 0;
        fakeFactory.ConfigureNext = session =>
        {
            if (Interlocked.Increment(ref createdCount) == 1)
            {
                session.StartEntered = firstStartEntered;
                session.StartGate = releaseFirstStart;
            }
        };

        var (_, vm, window) = OpenBotHomeChat(bots, bot);
        try
        {
            // Wait until the first session is inside StartAsync (after BuildAcpMcpServersAsync already captured initial-token).
            await WaitUntilAsync(() => firstStartEntered.IsSet);
            Assert.Equal("Bearer initial-token", FindConnectorAuthHeader(fakeFactory.Created[0], "luckin"));

            // Update token while StartAsync is still in flight.
            await bots.ConfigureConnectorAsync(bot.Id, connector.Id, connector.Url, "http", null, "updated-during-connect");
            Dispatcher.UIThread.RunJobs();

            // Release the first StartAsync; ConnectAsync should detect the pending connector change and reconnect immediately.
            releaseFirstStart.TrySetResult();

            await WaitUntilAsync(() => fakeFactory.Created.Count == 2 && vm.State == AgentGuiState.Ready);
            Assert.Equal("Bearer updated-during-connect", FindConnectorAuthHeader(fakeFactory.Created[1], "luckin"));
        }
        finally
        {
            releaseFirstStart.TrySetResult();
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
