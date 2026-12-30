using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotGroupWorkItemMetricsAndWakeupTests
{
    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;

        public override DateTimeOffset GetUtcNow() => _now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class TestFixture : IDisposable
    {
        public AwTestSession Session { get; }
        public ManualTimeProvider Clock { get; }
        public JsonBotStore BotStore { get; }
        public JsonBotGroupStore GroupStore { get; }
        public BotHomeManager Home { get; }
        public BotService BotService { get; }
        public BotGroupService GroupService { get; }
        public BotScheduler Scheduler { get; }
        public BotScheduleMcpServer Mcp { get; }

        public TestFixture()
        {
            Session = AwTestApp.Fresh();
            Directory.CreateDirectory(Session.Paths.DataDirectory);
            Directory.CreateDirectory(Session.Paths.Home);
            Clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));
            var catalog = new AgentCatalog(Session.Paths);
            var scanner = new StubAgentScanner();
            var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
            BotStore = new JsonBotStore(Session.Paths);
            GroupStore = new JsonBotGroupStore(Session.Paths);
            Home = new BotHomeManager(new BotRootOptions(Session.Paths.Home));
            BotService = new BotService(BotStore, catalog, scanner, Session.Settings, pathComparer, Home);
            GroupService = new BotGroupService(GroupStore, BotService, static () => null, time: Clock);
            Scheduler = new BotScheduler(
                BotService,
                static () => null,
                Clock,
                activeWorkItemCheck: (botId, workItemId) => BotScheduler.BuildWorkItemActivitySnapshot(
                    BotService,
                    GroupService,
                    sessionHost: null,
                    botId,
                    workItemId));
            Mcp = new BotScheduleMcpServer(BotService, Scheduler, Clock)
            {
                GroupServiceProvider = () => GroupService,
            };
        }

        public void Dispose()
        {
            Mcp.Dispose();
            Scheduler.Dispose();
            GroupService.Dispose();
            GroupStore.Dispose();
            BotStore.Dispose();
            Session.Dispose();
        }
    }

    [Fact]
    public async Task Scheduled_followup_coalesces_when_active_and_wakes_on_blocker_stale_or_closed()
    {
        using var fx = new TestFixture();
        var bot = fx.BotService.CreateBot(new NewBotRequest(Name: "Lead", AgentId: "codex", Color: "#4F46E5", TemplateId: "blank", Soul: ""));
        var item = fx.BotService.AddWorkItem(bot.Id, "Ship #426 metrics", BotWorkItemStatus.Working);
        Assert.NotNull(item);

        var deliveredPrompts = new List<string>();
        fx.Scheduler.DeliverOverride = (_, _, prompt) =>
        {
            deliveredPrompts.Add(prompt);
            return Task.FromResult(true);
        };

        var schedule = fx.Scheduler.Create(
            bot.Id,
            "Check progress on #426",
            cron: "*/15 * * * *",
            runAt: null,
            title: "Follow-up #426",
            workItemId: item!.Id,
            coalesceWhenActive: true,
            staleAfterMinutes: 30);

        // 1. Active execution with fresh activity -> coalesced, NO redundant wakeup.
        fx.Scheduler.ActiveWorkItemCheck = (_, _) => new BotWorkItemActivitySnapshot(
            HasActiveExecution: true,
            ActiveExecutors: ["Dev", "Reviewer"],
            LastActivityAt: fx.Clock.GetUtcNow().AddMinutes(10),
            HasBlocker: false);

        fx.Clock.Advance(TimeSpan.FromMinutes(15));
        await fx.Scheduler.TickAsync();

        Assert.Empty(deliveredPrompts);
        var afterCoalesce = fx.BotService.Bots.First(b => b.Id == bot.Id).Schedules.First(s => s.Id == schedule.Id);
        Assert.Equal(BotScheduleRunStatus.Coalesced, afterCoalesce.LastRunStatus);
        Assert.Equal(0, afterCoalesce.RunCount);
        var coalescedRun = Assert.Single(afterCoalesce.RecentRuns);
        Assert.Contains("Dev", coalescedRun.Summary);
        Assert.Contains("Reviewer", coalescedRun.Summary);

        // 2. Active execution WITH a blocker -> wakes immediately with escalation summary.
        fx.Scheduler.ActiveWorkItemCheck = (_, _) => new BotWorkItemActivitySnapshot(
            HasActiveExecution: true,
            ActiveExecutors: ["Dev"],
            LastActivityAt: fx.Clock.GetUtcNow().AddMinutes(12),
            HasBlocker: true,
            BlockerSummary: "API error 429 rate limit exceeded");

        fx.Clock.Advance(TimeSpan.FromMinutes(15));
        await fx.Scheduler.TickAsync();

        Assert.Single(deliveredPrompts);
        Assert.Contains("escalation", deliveredPrompts[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("429", deliveredPrompts[0], StringComparison.Ordinal);

        // 3. Stale execution past threshold (no progress for >30m) -> wakes immediately.
        fx.Scheduler.ActiveWorkItemCheck = (_, _) => new BotWorkItemActivitySnapshot(
            HasActiveExecution: true,
            ActiveExecutors: ["Dev"],
            LastActivityAt: fx.Clock.GetUtcNow().AddMinutes(-45),
            HasBlocker: false);

        fx.Clock.Advance(TimeSpan.FromMinutes(15));
        await fx.Scheduler.TickAsync();

        Assert.Equal(2, deliveredPrompts.Count);
        Assert.Contains("no progress", deliveredPrompts[1], StringComparison.OrdinalIgnoreCase);

        // 4. Work item marked NeedsYou -> wakes even if snapshot reports no blocker.
        fx.BotService.SetWorkItemStatus(bot.Id, item.Id, BotWorkItemStatus.NeedsYou);
        fx.Scheduler.ActiveWorkItemCheck = (_, _) => new BotWorkItemActivitySnapshot(
            HasActiveExecution: true,
            ActiveExecutors: ["Dev"],
            LastActivityAt: fx.Clock.GetUtcNow().AddMinutes(10),
            HasBlocker: false);

        fx.Clock.Advance(TimeSpan.FromMinutes(15));
        await fx.Scheduler.TickAsync();

        Assert.Equal(3, deliveredPrompts.Count);
        Assert.Contains("needsYou", deliveredPrompts[2], StringComparison.Ordinal);

        // 5. Work item closed (Done) with StopWhenWorkItemClosed -> completes cleanly without waking.
        fx.BotService.SetWorkItemStatus(bot.Id, item.Id, BotWorkItemStatus.Done);
        fx.BotService.MutateSchedules(bot.Id, list =>
        {
            var s = list.First(x => x.Id == schedule.Id);
            s.Enabled = true;
            s.IsCompleted = false;
            s.NextRunAt = fx.Clock.GetUtcNow();
            return true;
        });

        await fx.Scheduler.TickAsync();

        Assert.Equal(3, deliveredPrompts.Count);
        var closedSch = fx.BotService.Bots.First(b => b.Id == bot.Id).Schedules.First(s => s.Id == schedule.Id);
        Assert.False(closedSch.Enabled);
        Assert.True(closedSch.IsCompleted);
    }

    [Fact]
    public async Task ReconcileGroupAsync_preserves_fresh_active_turns_and_flags_stale_or_orphaned_as_unconfirmed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        fx.GroupService.StaleTurnThreshold = TimeSpan.FromMinutes(30);

        var dev = fx.BotService.CreateBot(new NewBotRequest(Name: "Dev", AgentId: "claude", Color: "#16A34A", TemplateId: "blank", Soul: ""));
        var qa = fx.BotService.CreateBot(new NewBotRequest(Name: "QA", AgentId: "codex", Color: "#2563EB", TemplateId: "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest(
            Name: "Audit Group",
            BotIds: [dev.Id, qa.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions },
            CollabMode: BotGroupCollabMode.IndependentReview));

        Assert.Equal(BotGroupCollabMode.IndependentReview, group.CollabMode);

        var msgDev = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Dev build patch", cancellationToken: ct);
        var devTurn = Assert.Single(msgDev.Turns);

        var msgQa = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@QA run regression", cancellationToken: ct);
        var qaTurn = Assert.Single(msgQa.Turns);

        // Advance 35 min; stream progress only on Dev so Dev stays fresh while QA becomes stale.
        fx.Clock.Advance(TimeSpan.FromMinutes(35));
        fx.GroupService.PublishStreamingPreview(group.Id, null, devTurn.OperationId, "Running tests (12/20)...");

        // Inject an orphaned Running turn with no active operation/pending record.
        var orphanOpId = Guid.NewGuid().ToString("N");
        fx.GroupStore.UpdateRoom(group.Id, doc =>
        {
            doc.Messages.Add(new BotGroupMessage
            {
                Id = "msg:orphan",
                GroupId = group.Id,
                Sequence = doc.NextSequence++,
                IsOwner = false,
                IsMentionHandoff = true,
                Text = "Dev asked QA",
                Turns =
                [
                    new BotGroupTurn
                    {
                        OperationId = orphanOpId,
                        BotId = qa.Id,
                        BotName = qa.Name,
                        ChatId = qaTurn.ChatId,
                        Status = BotGroupTurnStatus.Running,
                        CreatedAt = fx.Clock.GetUtcNow().AddMinutes(-40),
                    },
                ],
            });
        });

        var result = await fx.GroupService.ReconcileGroupAsync(group.Id, cancellationToken: ct);

        Assert.Equal(1, result.ActiveCount);
        Assert.Contains(devTurn.OperationId, result.ActiveOperationIds);
        Assert.Equal(2, result.SettledCount);

        var room = fx.GroupService.ReadRoom(group.Id);
        var devAfter = Assert.Single(room.Messages.First(m => m.Id == msgDev.Id).Turns);
        var qaAfter = Assert.Single(room.Messages.First(m => m.Id == msgQa.Id).Turns);
        var orphanAfter = Assert.Single(room.Messages.First(m => m.Id == "msg:orphan").Turns);

        Assert.Equal(BotGroupTurnStatus.Running, devAfter.Status);
        Assert.Equal(fx.Clock.GetUtcNow(), devAfter.LastActivityAt);

        Assert.Equal(BotGroupTurnStatus.Failed, qaAfter.Status);
        Assert.Equal(BotGroupTurnVerificationState.Unconfirmed, qaAfter.VerificationState);
        Assert.Contains("stale", qaAfter.Error, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(BotGroupTurnStatus.Stopped, orphanAfter.Status);
        Assert.Equal(BotGroupTurnVerificationState.Unconfirmed, orphanAfter.VerificationState);
        Assert.NotEqual(BotGroupTurnStatus.Completed, qaAfter.Status);
        Assert.NotEqual(BotGroupTurnStatus.Completed, orphanAfter.Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Everyone_greeting_never_wakes_a_member_twice(bool automatic, bool workerFinishedFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        var deliveries = new List<string>();
        fx.GroupService.DeliverOverride = (bot, _, _, _) =>
        {
            deliveries.Add(bot.Id);
            return Task.FromResult(true);
        };
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest("Worker", "claude", "#16A34A", "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, worker.Id], AutoHandoffOnMention: automatic));
        var message = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@everyone hello", cancellationToken: ct);
        var first = message.Turns.Single(t => t.BotId == lead.Id);
        var second = message.Turns.Single(t => t.BotId == worker.Id);
        if (workerFinishedFirst)
        {
            await fx.GroupService.HandleTurnSettledAsync(second.ChatId, second.OperationId, "Hello!", false, null);
        }

        await fx.GroupService.HandleTurnSettledAsync(first.ChatId, first.OperationId, "Welcome! I work with @Worker.", false, null);
        var only = Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages);
        Assert.Equal(2, only.Turns.Count);
        Assert.Equal(2, deliveries.Count);
        Assert.Single(deliveries, id => id == worker.Id);
    }

    [Theory]
    [InlineData(false, "Please ask @Worker for help.", false)]
    [InlineData(true, "Please ask @Worker for help.", true)]
    [InlineData(false, "/handoff @Worker review the patch", true)]
    [InlineData(false, "/handoff @Worker", false)]
    [InlineData(false, "> /handoff @Worker review the patch", false)]
    [InlineData(false, "/handoff @everyone review the patch", false)]
    [InlineData(false, "/handoff @Lead review the patch", false)]
    [InlineData(false, "\u0060\u0060\u0060\n/handoff @Worker review the patch\n\u0060\u0060\u0060", false)]
    public async Task Dispatch_requires_an_explicit_assignment_unless_enabled(bool automatic, string reply, bool expected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        var prompts = new List<string>();
        fx.GroupService.DeliverOverride = (_, _, _, prompt) =>
        {
            prompts.Add(prompt);
            return Task.FromResult(true);
        };
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest("Worker", "claude", "#16A34A", "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, worker.Id]));
        Assert.False(group.AutoHandoffOnMention);
        group = await fx.GroupService.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision,
            AutoHandoffOnMention: automatic), ct);
        var message = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Lead hello", cancellationToken: ct);
        var first = Assert.Single(message.Turns);
        await fx.GroupService.HandleTurnSettledAsync(first.ChatId, first.OperationId, reply, false, null);
        await fx.GroupService.HandleTurnSettledAsync(first.ChatId, first.OperationId, reply, false, null);
        var messages = fx.GroupService.ReadRoom(group.Id).Messages;
        Assert.Equal(expected ? 2 : 1, messages.Count);
        Assert.Equal(messages.Count, prompts.Count);
        if (!expected) return;
        Assert.Equal(worker.Id, Assert.Single(messages[1].Turns).BotId);
        Assert.Equal(message.Id, messages[1].RootRequestId);
        if (!automatic)
        {
            Assert.Equal("review the patch", messages[1].HandoffContent);
            Assert.Contains("Assignment: review the patch", prompts[1], StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_one_turn_leaves_other_requests_intact_and_ignores_late_handoffs(bool stopRunning)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        fx.GroupService.StopOverride = static (_, _) => Task.CompletedTask;
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest("Worker", "claude", "#16A34A", "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, worker.Id]));
        var running = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Lead first", cancellationToken: ct);
        var queued = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Lead second", cancellationToken: ct);
        var stop = Assert.Single((stopRunning ? running : queued).Turns);
        var keep = Assert.Single((stopRunning ? queued : running).Turns);
        Assert.Equal(stop.ChatId, keep.ChatId);
        Assert.True(fx.GroupService.IsTopicWorking(group.Id, null));
        await fx.GroupService.StopTurnAsync(group.Id, "another-topic", stop.OperationId, ct);
        Assert.DoesNotContain(fx.GroupService.ReadRoom(group.Id).Messages.SelectMany(m => m.Turns), t => t.Status == BotGroupTurnStatus.Stopped);
        await fx.GroupService.StopTurnAsync(group.Id, null, stop.OperationId, ct);
        await fx.GroupService.HandleTurnSettledAsync(stop.ChatId, stop.OperationId, "/handoff @Worker too late", false, null);
        var turns = fx.GroupService.ReadRoom(group.Id).Messages.SelectMany(m => m.Turns).ToList();
        Assert.Equal(2, turns.Count);
        Assert.Equal(BotGroupTurnStatus.Stopped, turns.Single(t => t.OperationId == stop.OperationId).Status);
        Assert.Equal(BotGroupTurnStatus.Running, turns.Single(t => t.OperationId == keep.OperationId).Status);
        await fx.GroupService.HandleTurnSettledAsync(keep.ChatId, keep.OperationId, "finished", false, null);
        Assert.False(fx.GroupService.IsTopicWorking(group.Id, null));
        Assert.Equal(0, fx.GroupService.FindGroup(group.Id)?.Members.First(m => m.BotId == lead.Id).StoppedThroughSequence);
    }

    [Fact]
    public async Task Repeated_retry_of_the_same_attempt_runs_once_and_can_still_coordinate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest("Worker", "claude", "#16A34A", "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, worker.Id]));
        var root = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Lead review", cancellationToken: ct);
        var first = Assert.Single(root.Turns);
        await fx.GroupService.HandleTurnSettledAsync(first.ChatId, first.OperationId, null, false, "offline");
        Assert.True(await fx.GroupService.RetryTurnAsync(group.Id, root.Id, first.OperationId, cancellationToken: ct));
        Assert.False(await fx.GroupService.RetryTurnAsync(group.Id, root.Id, first.OperationId, cancellationToken: ct));
        var retry = Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages[0].Turns, t => t.RetryOfOperationId == first.OperationId);
        await fx.GroupService.HandleTurnSettledAsync(retry.ChatId, retry.OperationId, "/handoff @Worker review", false, null);
        var assigned = Assert.Single(Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages, m => m.IsExplicitAssignment).Turns);
        await fx.GroupService.HandleTurnSettledAsync(assigned.ChatId, assigned.OperationId, "done", false, null);
        Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages, m => m.IsCoordinatorSummary);
    }

    [Theory]
    [InlineData(BotGroupCollabMode.IndependentReview, false)]
    [InlineData(BotGroupCollabMode.ParallelByNeed, true)]
    public async Task Collaboration_policy_is_independent_of_the_audience(BotGroupCollabMode mode, bool delegateWork)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest("Worker", "claude", "#16A34A", "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, worker.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Bot, BotId = lead.Id },
            CollabMode: mode, AutoHandoffOnMention: true));
        var root = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "review", cancellationToken: ct);
        var first = Assert.Single(root.Turns);
        Assert.Equal(lead.Id, first.BotId);
        await fx.GroupService.HandleTurnSettledAsync(first.ChatId, first.OperationId, "@Worker\n/handoff @Worker review", false, null);
        if (delegateWork)
        {
            var child = Assert.Single(Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages, m => m.IsExplicitAssignment).Turns);
            await fx.GroupService.HandleTurnSettledAsync(child.ChatId, child.OperationId, "finished", false, null);
        }
        Assert.Equal(delegateWork ? 2 : 1, fx.GroupService.ReadRoom(group.Id).Messages.Count);
        var all = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@everyone review", cancellationToken: ct);
        Assert.Equal(2, all.Turns.Count);
    }

    [Fact]
    public async Task Rejoining_members_keep_separate_history_and_cannot_receive_old_requests()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest("Worker", "claude", "#16A34A", "blank", Soul: ""));
        var service = fx.GroupService;
        var group = service.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, worker.Id]));
        var initial = await service.SendMessageAsync(group.Id, group.Revision, "@everyone hello", cancellationToken: ct);
        var first = initial.Turns.Single(t => t.BotId == lead.Id);
        var previous = initial.Turns.Single(t => t.BotId == worker.Id);
        await service.HandleTurnSettledAsync(previous.ChatId, previous.OperationId, "before leaving", false, null);
        group = await service.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, BotIds: [lead.Id]), ct);
        group = await service.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, BotIds: [lead.Id, worker.Id]), ct);
        var current = group.Members.Single(m => m.BotId == worker.Id);
        Assert.NotEqual(previous.ChatId, current.ChatId);
        await service.HandleTurnSettledAsync(first.ChatId, first.OperationId, "/handoff @Worker too late", false, null);
        Assert.Single(service.ReadRoom(group.Id).Messages);
        Assert.Equal("before leaving", Assert.Single(service.ReadMemberSession(group.Id, null, worker.Id, previous.ChatId)).Turn.Reply);
        Assert.Empty(service.ReadMemberSession(group.Id, null, worker.Id, current.ChatId));
        var fresh = await service.SendMessageAsync(group.Id, group.Revision, "@Worker welcome back", cancellationToken: ct);
        Assert.Equal(current.ChatId, Assert.Single(fresh.Turns).ChatId);
        Assert.Equal(fresh.Id, Assert.Single(service.ReadMemberSession(group.Id, null, worker.Id, current.ChatId)).Message.Id);
    }

    [Fact]
    public async Task Resuming_a_paused_chain_preserves_the_task_and_skips_an_assignment_already_taken_by_another_branch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", Soul: ""));
        var dev = fx.BotService.CreateBot(new NewBotRequest("Dev", "codex", "#4F46E5", "blank", Soul: ""));
        var qa = fx.BotService.CreateBot(new NewBotRequest("QA", "claude", "#16A34A", "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest("Worker", "claude", "#16A34A", "blank", Soul: ""));
        var service = fx.GroupService;
        var group = service.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, dev.Id, qa.Id, worker.Id], MaxHops: 1));
        var root = await service.SendMessageAsync(group.Id, group.Revision, "@Lead @Dev review", cancellationToken: ct);
        var first = root.Turns.Single(t => t.BotId == lead.Id);
        var second = root.Turns.Single(t => t.BotId == dev.Id);
        await service.HandleTurnSettledAsync(first.ChatId, first.OperationId, "/handoff @QA review", false, null);
        var tester = Assert.Single(Assert.Single(service.ReadRoom(group.Id).Messages, m => m.IsExplicitAssignment).Turns);
        await service.HandleTurnSettledAsync(tester.ChatId, tester.OperationId, "/handoff @Worker tests\n/handoff @Lead notes", false, null);
        var paused = Assert.Single(service.ReadRoom(group.Id).Messages, m => m.PausedByHopLimit);
        await service.HandleTurnSettledAsync(second.ChatId, second.OperationId, "/handoff @Worker tests", false, null);
        Assert.True(await service.ContinueHandoffAsync(group.Id, paused.Id, cancellationToken: ct));
        Assert.False(await service.ContinueHandoffAsync(group.Id, paused.Id, cancellationToken: ct));
        var children = service.ReadRoom(group.Id).Messages.Where(m => m.IsExplicitAssignment).ToList();
        Assert.Equal(3, children.Count);
        Assert.Equal("tests", Assert.Single(children, m => m.Turns[0].BotId == worker.Id).HandoffContent);
        Assert.Equal("notes", Assert.Single(children, m => m.Turns[0].BotId == lead.Id).HandoffContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_planner_can_assign_the_next_step_to_the_same_coder_after_review(bool automatic)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        var service = fx.GroupService;
        var deliveries = new List<(string BotId, string Prompt)>();
        service.DeliverOverride = (bot, _, _, prompt) =>
        {
            deliveries.Add((bot.Id, prompt));
            return Task.FromResult(true);
        };
        var planner = fx.BotService.CreateBot(new NewBotRequest("@Planner-GPT", "codex", "#4F46E5", "blank", ""));
        var coder = fx.BotService.CreateBot(new NewBotRequest("@Coder-DS", "codex", "#16A34A", "blank", ""));
        var qa = fx.BotService.CreateBot(new NewBotRequest("QA", "codex", "#4F46E5", "blank", ""));
        var group = service.CreateGroup(new CreateBotGroupRequest("Team", [planner.Id, coder.Id, qa.Id], AutoHandoffOnMention: automatic));
        var root = await service.SendMessageForWorkItemAsync(group.Id, group.Revision, "@Planner-GPT work through the plan", "plan",
            cancellationToken: ct);
        Assert.DoesNotContain("@@", Assert.Single(deliveries).Prompt, StringComparison.Ordinal);

        async Task FinishAsync(BotGroupTurn turn, string reply) =>
            await service.HandleTurnSettledAsync(turn.ChatId, turn.OperationId, reply, false, null);

        await FinishAsync(Assert.Single(root.Turns), "/handoff @Coder-DS I0-B-001 check prerequisites");
        var first = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        Assert.Equal(coder.Id, first.BotId);
        await FinishAsync(first, "@@Planner-GPT I0-B-001 completed. All checks passed.");
        var review = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        Assert.Equal(planner.Id, review.BotId);
        Assert.Contains("I0-B-001 completed", deliveries.Last().Prompt, StringComparison.Ordinal);
        Assert.Contains("/handoff", deliveries.Last().Prompt, StringComparison.Ordinal);

        const string next = "@Coder-DS **I0-B-002 已正式下发，请立即开始编码，无需继续等待。**\n\n任务：独立验证。\n1. 创建探针。\n2. 输出报告。";
        await FinishAsync(review, next);
        await FinishAsync(review, next);
        var assignment = service.ReadRoom(group.Id).Messages.Last();
        Assert.True(assignment.IsExplicitAssignment);
        Assert.Equal(review.OperationId, assignment.HandoffSourceOperationId);
        Assert.Contains("输出报告", deliveries.Last().Prompt, StringComparison.Ordinal);
        var second = Assert.Single(assignment.Turns);
        Assert.Equal(coder.Id, second.BotId);
        Assert.False(second.DuplicateDispatchDetected);
        await FinishAsync(second, "I0-B-002 verified.");
        var secondReview = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        Assert.Equal(planner.Id, secondReview.BotId);
        await FinishAsync(secondReview, "I0-B-002 verified.\n/handoff @Coder-DS I0-B-003 publish the report");
        var third = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        Assert.Equal(coder.Id, third.BotId);
        await FinishAsync(third, "I0-B-003 completed.");
        var last = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        await FinishAsync(last, "Finished, thanks @Coder-DS and @QA.\n/handoff @Coder-DS I0-B-002 same step, different wording");

        var messages = service.ReadRoom(group.Id).Messages;
        Assert.Equal(7, deliveries.Count);
        Assert.Equal([1, 2, 3], messages.Where(m => m.IsExplicitAssignment).Select(m => m.HopDepth));
        Assert.All(messages, m =>
        {
            Assert.Equal(root.Id, m.EffectiveRootRequestId);
            Assert.Equal("plan", m.WorkItemId);
            Assert.Equal(BotGroupTurnStatus.Completed, Assert.Single(m.Turns).Status);
        });
    }

    [Fact]
    public async Task A_planner_invited_by_a_worker_receives_the_result_of_the_task_it_issued()
    {
        using var fx = new TestFixture();
        var service = fx.GroupService;
        service.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        var planner = fx.BotService.CreateBot(new NewBotRequest("@Planner-GPT", "codex", "#4F46E5", "blank", ""));
        var coder = fx.BotService.CreateBot(new NewBotRequest("@Coder-DS", "codex", "#16A34A", "blank", ""));
        var group = service.CreateGroup(new CreateBotGroupRequest("Team", [planner.Id, coder.Id], AutoHandoffOnMention: true));
        var root = await service.SendMessageAsync(group.Id, group.Revision, "@@Coder-DS status",
            cancellationToken: TestContext.Current.CancellationToken);
        var check = Assert.Single(root.Turns);
        await service.HandleTurnSettledAsync(check.ChatId, check.OperationId, "@@Planner-GPT I0-B-001 已验收关闭，等待派发。", false, null);
        var issuer = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        Assert.Equal(planner.Id, issuer.BotId);
        await service.HandleTurnSettledAsync(issuer.ChatId, issuer.OperationId, "@Coder-DS **I0-B-002 已正式下发，请立即开始编码。**", false, null);
        var child = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        Assert.Equal(coder.Id, child.BotId);
        await service.HandleTurnSettledAsync(child.ChatId, child.OperationId, "Done.", false, null);
        var review = Assert.Single(service.ReadRoom(group.Id).Messages, m => m.IsCoordinatorSummary);
        Assert.Equal(planner.Id, Assert.Single(review.Turns).BotId);
    }

    [Fact]
    public async Task A_new_assignment_from_review_obeys_the_hop_budget_and_resumes_only_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        var service = fx.GroupService;
        service.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", ""));
        var dev = fx.BotService.CreateBot(new NewBotRequest("Dev", "codex", "#16A34A", "blank", ""));
        var group = service.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, dev.Id], MaxHops: 1));
        var root = await service.SendMessageAsync(group.Id, group.Revision, "@Lead run both steps", cancellationToken: ct);
        var start = Assert.Single(root.Turns);
        await service.HandleTurnSettledAsync(start.ChatId, start.OperationId, "/handoff @Dev first", false, null);
        var first = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        await service.HandleTurnSettledAsync(first.ChatId, first.OperationId, "done", false, null);
        var review = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
        await service.HandleTurnSettledAsync(review.ChatId, review.OperationId, "/handoff @Dev second", false, null);
        var pause = Assert.Single(service.ReadRoom(group.Id).Messages, m => m.PausedByHopLimit);
        Assert.True(await service.ContinueHandoffAsync(group.Id, pause.Id, cancellationToken: ct));
        Assert.False(await service.ContinueHandoffAsync(group.Id, pause.Id, cancellationToken: ct));
        var second = Assert.Single(service.ReadRoom(group.Id).Messages, m => m.HandoffContent == "second");
        var turn = Assert.Single(second.Turns);
        await service.HandleTurnSettledAsync(turn.ChatId, turn.OperationId, "stopped", true, null);
        Assert.Single(service.ReadRoom(group.Id).Messages, m => m.IsCoordinatorSummary);
    }

    [Fact]
    public async Task Only_one_coordinator_review_runs_after_all_assignments_and_repeated_work_is_not_dispatched()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        var prompts = new List<string>();
        fx.GroupService.DeliverOverride = (_, _, _, prompt) =>
        {
            prompts.Add(prompt);
            return Task.FromResult(true);
        };
        var lead = fx.BotService.CreateBot(new NewBotRequest("Lead", "codex", "#4F46E5", "blank", Soul: ""));
        var dev = fx.BotService.CreateBot(new NewBotRequest("Dev", "claude", "#16A34A", "blank", Soul: ""));
        var qa = fx.BotService.CreateBot(new NewBotRequest("QA", "codex", "#4F46E5", "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest("Team", [lead.Id, dev.Id, qa.Id]));
        var root = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Lead inspect the change", cancellationToken: ct);
        var first = Assert.Single(root.Turns);
        await fx.GroupService.HandleTurnSettledAsync(first.ChatId, first.OperationId,
            "I will coordinate.\n/handoff @Dev inspect code\n/handoff @QA inspect tests", false, null);
        var children = fx.GroupService.ReadRoom(group.Id).Messages.Where(m => m.IsExplicitAssignment).SelectMany(m => m.Turns).ToList();
        Assert.Equal(2, children.Count);
        var worker = children.Single(t => t.BotId == dev.Id);
        var tester = children.Single(t => t.BotId == qa.Id);
        var longReport = "Code checked.\n" + new string('测', 8_000) + "\nBuild passed.\n/handoff @QA inspect tests";
        await fx.GroupService.HandleTurnSettledAsync(worker.ChatId, worker.OperationId, longReport, false, null);
        Assert.Equal(3, prompts.Count);
        await fx.GroupService.HandleTurnSettledAsync(tester.ChatId, tester.OperationId, "Tests passed.", false, null);
        var summary = Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages, m => m.IsCoordinatorSummary);
        var final = Assert.Single(summary.Turns);
        Assert.Equal(lead.Id, final.BotId);
        var review = prompts.Last();
        var start = review.IndexOf("<quoted_room_history>", StringComparison.Ordinal) + "<quoted_room_history>".Length;
        var end = review.IndexOf("</quoted_room_history>", StringComparison.Ordinal);
        var context = review[start..end].Trim();
        Assert.True(context.Length <= BotGroupContextBuilder.MaxContextChars);
        using var history = JsonDocument.Parse(context);
        Assert.Equal(2, history.RootElement.GetArrayLength());
        var firstResult = history.RootElement[0].GetProperty("text").GetString();
        Assert.Contains("inspect code", firstResult, StringComparison.Ordinal);
        Assert.Contains("Code checked", firstResult, StringComparison.Ordinal);
        Assert.Contains("Build passed", firstResult, StringComparison.Ordinal);
        Assert.Contains("Tests passed", history.RootElement[1].GetProperty("text").GetString(), StringComparison.Ordinal);
        await fx.GroupService.HandleTurnSettledAsync(final.ChatId, final.OperationId, null, false, "Connection lost");
        Assert.Equal(4, prompts.Count);
        Assert.True(await fx.GroupService.RetryTurnAsync(group.Id, summary.Id, final.OperationId, cancellationToken: ct));
        Assert.Contains(context, prompts.Last(), StringComparison.Ordinal);
        var retriedReview = Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages, m => m.IsCoordinatorSummary);
        var retry = Assert.Single(retriedReview.Turns, t => t.RetryOfOperationId == final.OperationId);
        await fx.GroupService.HandleTurnSettledAsync(retry.ChatId, retry.OperationId, "Finished.\n/handoff @QA inspect tests", false, null);
        Assert.Equal(5, prompts.Count);
    }

    [Fact]
    public async Task Duplicate_dispatch_guard_and_active_assignments_context_injection_work()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        var capturedPrompts = new List<(string BotName, string Prompt)>();
        fx.GroupService.DeliverOverride = (bot, _, _, prompt) =>
        {
            capturedPrompts.Add((bot.Name, prompt));
            return Task.FromResult(true);
        };

        var warnings = new List<string>();
        fx.GroupService.DuplicateDispatchWarning += (_, w) => warnings.Add(w);

        var lead = fx.BotService.CreateBot(new NewBotRequest(Name: "Lead", AgentId: "codex", Color: "#4F46E5", TemplateId: "blank", Soul: ""));
        var worker = fx.BotService.CreateBot(new NewBotRequest(Name: "Worker", AgentId: "claude", Color: "#16A34A", TemplateId: "blank", Soul: ""));
        var item = fx.BotService.AddWorkItem(lead.Id, "Refactor parser", BotWorkItemStatus.Working);
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest(
            Name: "Core Team",
            BotIds: [lead.Id, worker.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions },
            CollabMode: BotGroupCollabMode.OrchestratorLed));

        var first = await fx.GroupService.SendMessageForWorkItemAsync(group.Id, group.Revision, "@Worker fix tokenizer", item!.Id, cancellationToken: ct);
        var firstTurn = Assert.Single(first.Turns);
        Assert.False(firstTurn.DuplicateDispatchDetected);

        // Second dispatch to the SAME worker for the SAME work item while first is active -> flagged!
        var second = await fx.GroupService.SendMessageForWorkItemAsync(group.Id, group.Revision, "@Worker fix tokenizer again", item.Id, cancellationToken: ct);
        var secondTurn = Assert.Single(second.Turns);
        Assert.True(secondTurn.DuplicateDispatchDetected);
        Assert.False(string.IsNullOrWhiteSpace(secondTurn.DuplicateDispatchNote));
        Assert.Single(warnings);

        // Verify <active_assignments> block is injected into the second turn envelope.
        var deliveredSecond = capturedPrompts.Last().Prompt;
        Assert.Contains("<active_assignments>", deliveredSecond, StringComparison.Ordinal);
        Assert.Contains("@Worker: Running", deliveredSecond, StringComparison.Ordinal);
        Assert.Contains($"[work_item={item.Id}]", deliveredSecond, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reply_classifier_distinguishes_errors_evidence_and_bare_acknowledgements()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);

        var dev = fx.BotService.CreateBot(new NewBotRequest(Name: "Dev", AgentId: "claude", Color: "#16A34A", TemplateId: "blank", Soul: ""));
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest(
            Name: "Verify Team",
            BotIds: [dev.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions }));

        // Bare acknowledgement -> Completed but NeedsVerification.
        var msgBare = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Dev handle task", cancellationToken: ct);
        var bareTurn = Assert.Single(msgBare.Turns);
        await fx.GroupService.HandleTurnSettledAsync(bareTurn.ChatId, bareTurn.OperationId, "好的，收到，已处理。", cancelled: false, error: null);
        var bareAfter = Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages.First(m => m.Id == msgBare.Id).Turns);
        Assert.Equal(BotGroupTurnStatus.Completed, bareAfter.Status);
        Assert.Equal(BotGroupTurnVerificationState.NeedsVerification, bareAfter.VerificationState);

        // Evidence-bearing reply (test output + file path) -> Verified.
        var msgEv = await fx.GroupService.SendMessageAsync(group.Id, group.Revision, "@Dev implement fix", cancellationToken: ct);
        var evTurn = Assert.Single(msgEv.Turns);
        await fx.GroupService.HandleTurnSettledAsync(
            evTurn.ChatId,
            evTurn.OperationId,
            "Updated src/Octopus.Core/Bots/BotModels.cs and ran dotnet test: 14 passed.",
            cancelled: false,
            error: null);
        var evAfter = Assert.Single(fx.GroupService.ReadRoom(group.Id).Messages.First(m => m.Id == msgEv.Id).Turns);
        Assert.Equal(BotGroupTurnStatus.Completed, evAfter.Status);
        Assert.Equal(BotGroupTurnVerificationState.Verified, evAfter.VerificationState);

        // File-change evidence turns even a short reply into Verified.
        var fileAssessment = BotGroupReplyClassifier.AssessReply(
            "Done.",
            [new BotGroupFileChange { Path = "src/Foo.cs", Kind = "edit", AddedLines = 10, RemovedLines = 2 }]);
        Assert.False(fileAssessment.IsProviderError);
        Assert.Equal(BotGroupTurnVerificationState.Verified, fileAssessment.VerificationState);

        // Provider outage -> Failed, not Completed.
        var errAssessment = BotGroupReplyClassifier.AssessReply("API Error 429: Rate limit exceeded");
        Assert.True(errAssessment.IsProviderError);
        Assert.Equal(BotGroupTurnVerificationState.None, errAssessment.VerificationState);
    }

    [Fact]
    public void Metrics_aggregator_computes_non_overlapping_times_tokens_and_excludes_unattributed_sessions()
    {
        var t0 = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var item = new BotWorkItem
        {
            Id = "wi-426",
            Number = 426,
            Title = "Audit Bot group handoffs",
            Status = BotWorkItemStatus.Done,
            CreatedAt = t0,
            CompletedAt = t0.AddMinutes(30),
        };

        var turns = new List<BotGroupTurn>
        {
            // Worker A: queued 2m, ran t+2m..t+12m (10m exec), attributed claude usage.
            new()
            {
                OperationId = "op-a",
                BotId = "bot-a",
                BotName = "DevA",
                AgentId = "claude",
                Status = BotGroupTurnStatus.Failed,
                VerificationState = BotGroupTurnVerificationState.None,
                CreatedAt = t0,
                StartedAt = t0.AddMinutes(2),
                CompletedAt = t0.AddMinutes(12),
                Usage = new BotTurnTokenUsage
                {
                    ModelId = "claude-sonnet-4",
                    InputTokens = 1_000,
                    CacheReadTokens = 5_000,
                    CacheCreationTokens = 500,
                    OutputTokens = 800,
                    EstimatedCostUsd = 0.05m,
                    IsIncremental = true,
                },
            },
            // Worker B: overlaps Worker A! Ran t+6m..t+16m (10m exec), attributed codex usage.
            new()
            {
                OperationId = "op-b",
                BotId = "bot-b",
                BotName = "ReviewerB",
                AgentId = "codex",
                Status = BotGroupTurnStatus.Completed,
                VerificationState = BotGroupTurnVerificationState.Verified,
                DuplicateDispatchDetected = true,
                CreatedAt = t0.AddMinutes(5),
                StartedAt = t0.AddMinutes(6),
                CompletedAt = t0.AddMinutes(16),
                Usage = new BotTurnTokenUsage
                {
                    ModelId = "gpt-5-codex",
                    InputTokens = 2_000,
                    CacheReadTokens = 3_000,
                    CacheCreationTokens = 0,
                    OutputTokens = 1_200,
                    EstimatedCostUsd = 0.08m,
                    IsIncremental = true,
                },
            },
            // Retry of op-a: ran t+20m..t+25m (5m retry exec), shared long session (IsIncremental = false!).
            new()
            {
                OperationId = "op-a-retry",
                RetryOfOperationId = "op-a",
                BotId = "bot-a",
                BotName = "DevA",
                AgentId = "claude",
                Status = BotGroupTurnStatus.Completed,
                VerificationState = BotGroupTurnVerificationState.NeedsVerification,
                CreatedAt = t0.AddMinutes(20),
                StartedAt = t0.AddMinutes(20),
                CompletedAt = t0.AddMinutes(25),
                Usage = new BotTurnTokenUsage
                {
                    ModelId = "claude-sonnet-4",
                    InputTokens = 99_999,
                    OutputTokens = 50_000,
                    IsIncremental = false,
                    AttributionNote = "Shared long-running session; cannot isolate delta.",
                },
            },
        };

        var schedules = new List<BotSchedule>
        {
            new()
            {
                Id = "sch-1",
                WorkItemId = item.Id,
                RecentRuns =
                [
                    new() { ExecutedAt = t0.AddMinutes(8), Status = BotScheduleRunStatus.Coalesced, Summary = "Active" },
                    new() { ExecutedAt = t0.AddMinutes(14), Status = BotScheduleRunStatus.Coalesced, Summary = "Active" },
                    new() { ExecutedAt = t0.AddMinutes(18), Status = BotScheduleRunStatus.Sent, DurationMs = 1500 },
                    new() { ExecutedAt = t0.AddMinutes(28), Status = BotScheduleRunStatus.Failed, Error = "timeout" },
                ],
            },
        };

        var metrics = BotWorkItemMetricsAggregator.Aggregate(item, turns, schedules, now: t0.AddMinutes(30));

        // Execution union: [2..16] (14m) + [20..25] (5m) = 19m (NOT 10+10+5 = 25m!).
        Assert.Equal(TimeSpan.FromMinutes(30), metrics.WallElapsed);
        Assert.Equal(TimeSpan.FromMinutes(19), metrics.EffectiveExecutionTime);
        Assert.Equal(TimeSpan.FromMinutes(3), metrics.QueuedTime); // 2m (op-a) + 1m (op-b)
        Assert.Equal(TimeSpan.FromMinutes(5), metrics.RetryTime);
        Assert.Equal(TimeSpan.FromMinutes(9), metrics.WaitingTime); // 30m - union([0..16] + [20..25] = 21m) = 9m

        Assert.Equal(3, metrics.TotalTurns);
        Assert.Equal(2, metrics.CompletedTurns);
        Assert.Equal(1, metrics.VerifiedTurns);
        Assert.Equal(1, metrics.NeedsVerificationTurns);
        Assert.Equal(1, metrics.FailedTurns);
        Assert.Equal(1, metrics.RetryCount);
        Assert.Equal(1, metrics.DuplicateDispatchCount);

        Assert.Equal(1, metrics.ScheduledSentCount);
        Assert.Equal(2, metrics.CoalescedWakeupCount);
        Assert.Equal(1, metrics.ScheduledFailedCount);

        // Attributed usage excludes the 99,999 + 50,000 shared session tokens!
        Assert.Equal(3_000, metrics.AttributedUsage.NonCachedInputTokens);
        Assert.Equal(8_000, metrics.AttributedUsage.CacheReadTokens);
        Assert.Equal(500, metrics.AttributedUsage.CacheCreationTokens);
        Assert.Equal(2_000, metrics.AttributedUsage.OutputTokens);
        Assert.Equal(0.13m, metrics.AttributedUsage.EstimatedCostUsd);

        var unattrib = Assert.Single(metrics.UnattributedSessions);
        Assert.Equal("op-a-retry", unattrib.OperationId);
        Assert.Equal(149_999, unattrib.SessionTokens.TotalTokens);
        Assert.Equal(2, metrics.ByBot.Count);
        Assert.Equal(2, metrics.ByModel.Count);
    }

    [Fact]
    public async Task RetryTurnAsync_tracks_retry_separately_and_mcp_reports_metrics_and_json_roundtrips()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new TestFixture();
        fx.GroupService.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);

        var dev = fx.BotService.CreateBot(new NewBotRequest(Name: "Dev", AgentId: "claude", Color: "#16A34A", TemplateId: "blank", Soul: ""));
        var item = fx.BotService.AddWorkItem(dev.Id, "Metrics MCP check", BotWorkItemStatus.Working);
        var group = fx.GroupService.CreateGroup(new CreateBotGroupRequest(
            Name: "Metrics Room",
            BotIds: [dev.Id],
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions }));

        var msg = await fx.GroupService.SendMessageForWorkItemAsync(group.Id, group.Revision, "@Dev ship fix", item!.Id, cancellationToken: ct);
        var firstTurn = Assert.Single(msg.Turns);
        fx.Clock.Advance(TimeSpan.FromMinutes(2));
        await fx.GroupService.HandleTurnSettledAsync(
            firstTurn.ChatId,
            firstTurn.OperationId,
            "API Error 503 Service Unavailable",
            cancelled: false,
            error: null);

        var retryDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.GroupService.DeliverOverride = (_, _, _, _) =>
        {
            retryDelivered.TrySetResult();
            return Task.FromResult(true);
        };

        var retried = await fx.GroupService.RetryTurnAsync(group.Id, msg.Id, firstTurn.OperationId, cancellationToken: ct);
        Assert.True(retried);
        await retryDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var afterRetry = fx.GroupService.ReadRoom(group.Id).Messages.First(m => m.Id == msg.Id);
        Assert.Equal(2, afterRetry.Turns.Count);
        var retryTurn = afterRetry.Turns.Single(t => t.OperationId != firstTurn.OperationId);
        Assert.Equal(firstTurn.OperationId, retryTurn.RetryOfOperationId);
        Assert.Equal(item.Id, retryTurn.WorkItemId);

        fx.Clock.Advance(TimeSpan.FromMinutes(3));
        await fx.GroupService.HandleTurnSettledAsync(
            retryTurn.ChatId,
            retryTurn.OperationId,
            "Fixed in src/Octopus.Core/Bots/BotGroupModels.cs; 5 tests passed.",
            cancelled: false,
            error: null,
            usage: new BotTurnTokenUsage
            {
                ModelId = "claude-sonnet-4",
                InputTokens = 1200,
                OutputTokens = 400,
                IsIncremental = true,
            });

        // NativeAOT source-generated JSON round-trip check.
        var roomDoc = fx.GroupStore.ReadRoom(group.Id);
        var json = JsonSerializer.Serialize(roomDoc, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        var roundTripped = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        Assert.NotNull(roundTripped);
        var rtRetry = roundTripped!.Messages.First(m => m.Id == msg.Id).Turns.Single(t => t.RetryOfOperationId == firstTurn.OperationId);
        Assert.Equal(BotGroupTurnVerificationState.Verified, rtRetry.VerificationState);
        Assert.NotNull(rtRetry.Usage);
        Assert.Equal(1200, rtRetry.Usage!.InputTokens);

        // MCP work_item_metrics tool returns complete breakdown.
        var mcpResult = await fx.Mcp.CallOnUiAsync(
            dev.HomeChatId!,
            "work_item_metrics",
            new JsonObject { ["number"] = item.Number });
        Assert.Null(mcpResult["isError"]);
        var text = mcpResult["content"]?[0]?["text"]?.GetValue<string>() ?? "";
        Assert.Contains("retries=1", text, StringComparison.Ordinal);
        Assert.Contains("verified=1", text, StringComparison.Ordinal);
        Assert.Contains("claude-sonnet-4", text, StringComparison.Ordinal);
    }
}
