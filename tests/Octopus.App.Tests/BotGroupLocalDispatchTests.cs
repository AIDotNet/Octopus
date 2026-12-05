using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Composition;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Exercises the actual local view/registry/ACP bridge rather than the delivery override used by policy tests.</summary>
public sealed class BotGroupLocalDispatchTests
{
    [AvaloniaFact]
    public async Task Background_remote_handoff_creates_the_real_local_view_and_delivers_only_once()
    {
        using var fixture = new Fixture();
        fixture.Factory.ConfigureNext = session => session.PromptHandler = (s, _, _, _) =>
        {
            s.Emit(new AcpTextDeltaEvent("assistant", "Synthetic local response", null));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };
        await fixture.Groups.SendMessageAsync(fixture.Group.Id, fixture.Group.Revision, "@Remote synthetic request",
            cancellationToken: TestContext.Current.CancellationToken);
        var callback = Assert.Single(fixture.Remote.Callbacks);

        // Remote ACP completion invokes this callback on a worker, as it does over a real paired connection.
        await Task.Run(async () =>
        {
            Assert.False(Dispatcher.UIThread.CheckAccess());
            await Task.WhenAll(callback.Settled("@Local check the synthetic fixture", false, null),
                callback.Settled("@Local duplicate completion", false, null));
        }, TestContext.Current.CancellationToken);
        Assert.True(await UntilAsync(() => fixture.LocalTurn()?.Status is BotGroupTurnStatus.Completed or BotGroupTurnStatus.Failed), fixture.Diagnostic());
        var turn = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());
        Assert.True(turn.Status == BotGroupTurnStatus.Completed, $"{turn.Status}: {turn.Error}");
        Assert.Equal("Synthetic local response", turn.Reply);
        var view = Assert.IsType<AgentGuiTabView>(fixture.Tabs.Find(turn.ChatId));
        var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        Assert.True(model.HasStarted);
        Assert.Single(model.Timeline.OfType<UserTurnItem>());
        Assert.Single(Assert.Single(fixture.Factory.Created).SentPrompts);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public async Task Stop_before_a_background_handoff_reaches_the_UI_does_not_send_a_late_prompt()
    {
        using var fixture = new Fixture();
        await fixture.Groups.SendMessageAsync(fixture.Group.Id, fixture.Group.Revision, "@Remote synthetic request",
            cancellationToken: TestContext.Current.CancellationToken);
        var callback = Assert.Single(fixture.Remote.Callbacks);
        using var scheduled = new ManualResetEventSlim();
        var handoff = Task.Run(async () =>
        {
            try { await callback.Settled("@Local do not execute after Stop", false, null); }
            finally { scheduled.Set(); }
        }, TestContext.Current.CancellationToken);

        // Hold the real UI queue briefly while the worker schedules its delivery, then apply Stop first.
        Assert.True(scheduled.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        await fixture.Groups.StopAsync(fixture.Group.Id, cancellationToken: TestContext.Current.CancellationToken);
        await handoff;
        Assert.True(await UntilAsync(() => fixture.Store.ReadRoom(fixture.Group.Id).PendingDeliveries.Count == 0));
        Assert.Equal(BotGroupTurnStatus.Stopped, fixture.LocalTurn()?.Status);
        Assert.Empty(fixture.Factory.Created);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public async Task Background_stop_cancels_a_detached_local_session_and_its_concurrent_queue_then_allows_a_new_turn()
    {
        using var fixture = new Fixture();
        var active = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Factory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                if (s.SentPrompts.Count == 1) return active.Task;
                s.Emit(new AcpTextDeltaEvent("assistant", "New turn after Stop", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            session.CancelHandler = _ =>
            {
                active.TrySetResult(new AcpPromptResult { StopReason = "cancelled" });
                return Task.CompletedTask;
            };
        };
        var first = await Task.Run(() => fixture.Groups.SendMessageAsync(fixture.Group.Id, fixture.Group.Revision,
            "@Local first synthetic request", cancellationToken: TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Assert.True(await UntilAsync(() => fixture.Factory.Created.Count == 1 && fixture.Factory.Created[0].SentPrompts.Count == 1), fixture.Diagnostic());
        var chatId = Assert.Single(first.Turns).ChatId;
        var view = Assert.IsType<AgentGuiTabView>(fixture.Tabs.Find(chatId));
        var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        await Task.WhenAll(Enumerable.Range(0, 2).Select(index => Task.Run(() => fixture.Groups.SendMessageAsync(
            fixture.Group.Id, fixture.Group.Revision, $"@Local queued synthetic request {index}",
            cancellationToken: TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)));
        Assert.True(await UntilAsync(() => model.QueuedPrompts.Count == 2));
        fixture.Tabs.Detach(chatId);

        await Task.Run(() => fixture.Groups.StopAsync(fixture.Group.Id, cancellationToken: TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        Assert.True(await UntilAsync(() => !model.IsTurnActive));
        var session = Assert.Single(fixture.Factory.Created);
        Assert.Equal(1, session.CancelCount);
        Assert.Empty(model.QueuedPrompts);
        Assert.Single(session.SentPrompts);
        Assert.All(fixture.Store.ReadRoom(fixture.Group.Id).Messages.SelectMany(message => message.Turns), turn => Assert.Equal(BotGroupTurnStatus.Stopped, turn.Status));

        await Task.Run(() => fixture.Groups.SendMessageAsync(fixture.Group.Id, fixture.Group.Revision,
            "@Local new request after Stop", cancellationToken: TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Assert.True(await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Completed));
        Assert.Equal("New turn after Stop", fixture.LocalTurn()?.Reply);
        Assert.Single(fixture.Factory.Created);
        Assert.Equal(2, session.SentPrompts.Count);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public async Task Pre_spawn_session_establishment_failure_marks_bot_group_turn_failed_instead_of_processing_forever()
    {
        using var fixture = new Fixture();
        fixture.Factory.ConfigureNext = session =>
        {
            session.StartException = new Octopus.Acp.Transport.AcpRpcException(-32603, "session/new rejected by omp");
        };

        await fixture.Groups.SendMessageAsync(
            fixture.Group.Id,
            fixture.Group.Revision,
            "@Local trigger session establishment failure",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(
            await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Failed),
            fixture.Diagnostic());
        var turn = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());
        Assert.Equal(BotGroupTurnStatus.Failed, turn.Status);
        Assert.Contains("session/new rejected by omp", turn.Error ?? "", StringComparison.Ordinal);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public async Task Retry_failed_bot_group_turn_with_fresh_session_clears_stale_session_id_and_completes()
    {
        using var fixture = new Fixture();
        var member = fixture.Group.Members.Single(m => m.BotId == fixture.Local.Id);
        fixture.Bots.SetChatSessionId(member.ChatId, "stale-omp-session-id", isAcp: true);

        var observedResumeIds = new List<string?>();
        var attempt = 0;
        fixture.Factory.ConfigureNext = session =>
        {
            var currentAttempt = Interlocked.Increment(ref attempt);
            session.StartHandler = (_, resumeId) => observedResumeIds.Add(resumeId);
            if (currentAttempt == 1)
            {
                session.StartException = new Octopus.Acp.Transport.AcpRpcException(-32603, "Internal error: stale session");
            }
            else
            {
                session.SessionId = "fresh-omp-session-2";
                session.PromptHandler = (s, _, _, _) =>
                {
                    s.Emit(new AcpTextDeltaEvent("assistant", "Recovered on fresh session", null));
                    return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
                };
            }
        };

        var msg = await fixture.Groups.SendMessageAsync(
            fixture.Group.Id,
            fixture.Group.Revision,
            "@Local recover from stale session",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(
            await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Failed),
            fixture.Diagnostic());
        var failedTurn = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());
        Assert.Equal(["stale-omp-session-id"], observedResumeIds);

        var retried = await fixture.Groups.RetryTurnAsync(
            fixture.Group.Id,
            msg.Id,
            failedTurn.OperationId,
            freshSession: true,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(retried);

        Assert.True(
            await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Completed),
            fixture.Diagnostic());
        var completedTurn = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());
        Assert.Equal("Recovered on fresh session", completedTurn.Reply);
        Assert.Null(completedTurn.Error);
        Assert.Equal(["stale-omp-session-id", null], observedResumeIds);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public async Task Retry_stopped_bot_group_turn_clears_stop_watermark_and_completes()
    {
        using var fixture = new Fixture();
        var active = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;
        fixture.Factory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                if (Interlocked.Increment(ref attempt) == 1)
                {
                    return active.Task;
                }
                s.Emit(new AcpTextDeltaEvent("assistant", "Recovered after manual stop", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            session.CancelHandler = _ =>
            {
                active.TrySetResult(new AcpPromptResult { StopReason = "cancelled" });
                return Task.CompletedTask;
            };
        };

        var msg = await fixture.Groups.SendMessageAsync(
            fixture.Group.Id,
            fixture.Group.Revision,
            "@Local start then stop",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(
            await UntilAsync(() => fixture.Factory.Created.Count == 1 && fixture.Factory.Created[0].SentPrompts.Count == 1),
            fixture.Diagnostic());

        await fixture.Groups.StopAsync(fixture.Group.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(
            await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Stopped),
            fixture.Diagnostic());
        var stoppedTurn = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());

        var retried = await fixture.Groups.RetryTurnAsync(
            fixture.Group.Id,
            msg.Id,
            stoppedTurn.OperationId,
            freshSession: true,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(retried);

        Assert.True(
            await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Completed),
            fixture.Diagnostic());
        var completedTurn = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());
        Assert.Equal("Recovered after manual stop", completedTurn.Reply);
        Assert.Null(completedTurn.Error);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public async Task Fresh_session_retry_after_paused_queue_does_not_wedge_bot_group_turn()
    {
        using var fixture = new Fixture();
        var firstTurnGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;
        fixture.Factory.ConfigureNext = session =>
        {
            var currentAttempt = Interlocked.Increment(ref attempt);
            if (currentAttempt == 1)
            {
                session.PromptHandler = (_, _, _, _) => firstTurnGate.Task;
                session.CancelHandler = _ =>
                {
                    firstTurnGate.TrySetResult(new AcpPromptResult { StopReason = "cancelled" });
                    return Task.CompletedTask;
                };
            }
            else
            {
                session.SessionId = "fresh-session-after-pause";
                session.PromptHandler = (s, _, _, _) =>
                {
                    s.Emit(new AcpTextDeltaEvent("assistant", "Unwedged after paused queue", null));
                    return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
                };
            }
        };

        var msg = await fixture.Groups.SendMessageAsync(
            fixture.Group.Id,
            fixture.Group.Revision,
            "@Local start active turn",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(
            await UntilAsync(() => fixture.Factory.Created.Count == 1 && fixture.Factory.Created[0].SentPrompts.Count == 1),
            fixture.Diagnostic());

        var chatId = Assert.Single(msg.Turns, t => t.BotId == fixture.Local.Id).ChatId;
        var view = Assert.IsType<AgentGuiTabView>(fixture.Tabs.Find(chatId));
        var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);

        // Queue a manual prompt and cancel via composer action so IsQueuePaused becomes true on the backing tab.
        model.InputText = "Paused manual item";
        await model.SendPromptAsync();
        Assert.True(await UntilAsync(() => model.QueuedPrompts.Count == 1), fixture.Diagnostic());
        await model.ComposerActionCommand.ExecuteAsync(null);
        Assert.True(await UntilAsync(() => model.IsQueuePaused && fixture.LocalTurn()?.Status == BotGroupTurnStatus.Stopped), fixture.Diagnostic());

        var stoppedTurn = Assert.IsType<BotGroupTurn>(fixture.LocalTurn());
        var retried = await fixture.Groups.RetryTurnAsync(
            fixture.Group.Id,
            msg.Id,
            stoppedTurn.OperationId,
            freshSession: true,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(retried);

        Assert.True(
            await UntilAsync(() => fixture.LocalTurn()?.Status == BotGroupTurnStatus.Completed),
            fixture.Diagnostic());
        Assert.Equal("Unwedged after paused queue", fixture.LocalTurn()?.Reply);
        Assert.False(model.IsQueuePaused);
        await fixture.Tabs.ReleaseAllAsync();
    }

    [AvaloniaFact]
    public void Turn_item_view_model_shows_retry_actions_for_failed_blank_error_and_stopped_turns()
    {
        var turn = new BotGroupTurn
        {
            OperationId = "op-1",
            BotId = "bot-1",
            BotName = "OMP Bot",
            AgentId = "omp",
            ChatId = "chat-1",
            Status = BotGroupTurnStatus.Failed,
            Error = null,
        };
        var vm = new BotGroupTurnItemViewModel(
            turn,
            new BotGroupAvatarTile("bot-1", "OMP Bot", "O", Avalonia.Media.Brushes.CornflowerBlue, null, default, false),
            "omp",
            streamingPreview: null,
            liveActivity: null,
            stopBot: _ => Task.CompletedTask,
            replyBot: _ => { },
            inspectSession: (_, _) => { },
            messageId: "msg-1",
            retryTurn: (_, _, _) => Task.CompletedTask);

        Assert.True(vm.ShowErrorRetryActions);
        Assert.True(vm.ShowErrorBanner);
        Assert.False(vm.ShowStoppedRetryActions);

        turn.Status = BotGroupTurnStatus.Stopped;
        vm.UpdateFrom(turn, streamingPreview: null);

        Assert.False(vm.ShowErrorRetryActions);
        Assert.False(vm.ShowErrorBanner);
        Assert.True(vm.ShowStoppedRetryActions);
        Assert.True(vm.CanRetry);
    }

    private static async Task<bool> UntilAsync(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (!done() && DateTime.UtcNow < deadline)
        {
            Frames.Pump();
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        return done();
    }

    private sealed class Fixture : IDisposable
    {
        public IBotService Bots { get; } = AppHost.Get<IBotService>();
        public IBotGroupStore Store { get; } = AppHost.Get<IBotGroupStore>();
        public ITabContentRegistry Tabs { get; } = AppHost.Get<ITabContentRegistry>();
        public FakeAcpSessionFactory Factory { get; } = AppHost.Get<FakeAcpSessionFactory>();
        public RemoteRuntime Remote { get; } = new();
        public BotGroupService Groups { get; }
        public BotDefinition Local { get; }
        public BotGroupDefinition Group { get; }

        public Fixture()
        {
            AppHost.Get<ISettingsStore>().Update(settings => settings.Agents.DefaultSurface = AgentSurface.Gui);
            // A native ACP harness reaches FakeAcpSession without downloading a managed CLI adapter.
            Local = Bots.CreateBot(new NewBotRequest("Local", "opencode", "#5b5bd6", null, null));
            Groups = new BotGroupService(Store, Bots, () => Tabs, Remote);
            var remote = new BotGroupMemberReference { HostId = "synthetic-peer", BotId = "remote-bot", BotName = "Remote" };
            Group = Groups.CreateGroup(new CreateBotGroupRequest("Synthetic dispatch", [Local.Id, remote.MemberId],
                new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }, Members: [remote]));
        }

        public BotGroupTurn? LocalTurn() => Store.ReadRoom(Group.Id).Messages.SelectMany(message => message.Turns).LastOrDefault(turn => turn.BotId == Local.Id);
        public string Diagnostic()
        {
            var turn = LocalTurn();
            var model = (Tabs.Find(turn?.ChatId ?? "") as AgentGuiTabView)?.DataContext as AgentGuiTabViewModel;
            return $"turn={turn?.Status} error={turn?.Error}; sessions={Factory.Created.Count}; vm={model?.State} started={model?.HasStarted} error={model?.ErrorBanner} detail={model?.StatusDetail}";
        }
        public void Dispose() => Groups.Dispose();
    }

    private sealed class RemoteRuntime : IBotGroupRemoteRuntime
    {
        public List<BotGroupRemoteCallbacks> Callbacks { get; } = [];
        public Task<bool> DeliverAsync(BotGroupRemoteTurn turn, BotGroupRemoteCallbacks callbacks, CancellationToken cancellationToken = default)
        {
            Callbacks.Add(callbacks);
            return Task.FromResult(true);
        }
        public Task StopAsync(string hostId, string botId, string chatId, string roomKey, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void OpenInspector(string hostId, string botId, string chatId) { }
    }
}
