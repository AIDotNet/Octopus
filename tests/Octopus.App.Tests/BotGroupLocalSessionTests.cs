using System.Collections.Concurrent;
using Octopus.Acp.Protocol;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.Core.Bots;
using Xunit;
using static Octopus.App.Tests.CollabHeadlessAttachRegressionTests;

namespace Octopus.App.Tests;

public sealed class BotGroupLocalSessionTests
{
    [Fact]
    public async Task Member_sessions_return_results_and_accept_the_next_assignment_without_another_owner_message()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new CollabHeadlessAttachRegressionTests.IsolatedHostEnv();
        var agents = new RecordingAcpSessionFactory();
        var prompts = new ConcurrentQueue<string>();
        var replies = new ConcurrentQueue<string>(
        [
            "/handoff @Coder-DS I0-B-001 check prerequisites",
            "I0-B-001 passed.",
            "@Coder-DS **I0-B-002 已正式下发，请立即开始编码。**\n\n任务：验证独立构建。",
            "I0-B-002 passed.",
            "Both tasks verified.",
        ]);

        // Run the normal headless conversation queue and completion events, replacing only the agent process.
        void Arm(FakeAcpSession session)
        {
            session.NextPromptHandler = (prompt, _, _) =>
            {
                prompts.Enqueue(prompt);
                Arm(session);
                if (replies.TryDequeue(out var reply)) session.Emit(new AcpTextDeltaEvent("assistant", reply, null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        }

        agents.OnCreate = Arm;
        env.ConfigureHost(agents, new RecordingDesktopTransportFactory());
        try
        {
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            var bridge = runtime.BotBridge;
            Assert.NotNull(bridge);
            var planner = bridge.CreateBot(new NewBotRequest("@Planner-GPT", "claude", "#7A5DD9", "blank", "", Activate: false));
            var coder = bridge.CreateBot(new NewBotRequest("@Coder-DS", "codebuddy", "#EE7722", "blank", "", Activate: false));
            var group = Assert.IsType<BotGroupDefinition>(bridge.CreateGroup(new CreateBotGroupRequest("Plan", [planner.Id, coder.Id])));
            var service = Assert.IsType<BotGroupService>(bridge.GroupService);
            await service.SendMessageAsync(group.Id, group.Revision, "@Planner-GPT run both checks", cancellationToken: ct);
            WaitUntil(() =>
            {
                var turns = service.ReadRoom(group.Id).Messages.SelectMany(m => m.Turns).ToList();
                return turns.Any(t => t.Status is BotGroupTurnStatus.Failed or BotGroupTurnStatus.Stopped)
                    || (turns.Count >= 5 && turns.All(t => t.Status == BotGroupTurnStatus.Completed));
            }, ct);

            var room = service.ReadRoom(group.Id);
            var turns = room.Messages.SelectMany(m => m.Turns).ToList();
            Assert.All(turns, t => Assert.True(t.Status == BotGroupTurnStatus.Completed, t.Error));
            Assert.Equal([planner.Id, coder.Id, planner.Id, coder.Id, planner.Id], turns.Select(t => t.BotId));
            Assert.Equal(2, agents.CreateCount);
            Assert.Equal(5, prompts.Count);
            Assert.Contains("I0-B-001 passed", prompts.ElementAt(2), StringComparison.Ordinal);
            Assert.Contains("验证独立构建", prompts.ElementAt(3), StringComparison.Ordinal);
            Assert.Contains("I0-B-002 passed", prompts.Last(), StringComparison.Ordinal);
            Assert.Single(room.Messages, m => m.IsOwner);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }
}
