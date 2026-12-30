using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Client;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Runtime.Headless;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression coverage for GitHub Issue #454: delegating a task to an ACP agent (e.g. CodeBuddy) via
/// <see cref="HeadlessCollabHandler"/> must keep desktop status synchronized and attach to the existing live
/// <see cref="HeadlessAcpConversation"/> when focused instead of spawning a duplicate concurrent ACP process.
/// </summary>
public sealed class CollabHeadlessAttachRegressionTests
{
    [Fact]
    public async Task DelegateTask_then_FocusCollabTask_attaches_to_live_headless_session_without_spawning_duplicate_process()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = Path.Combine(env.Root, "codebuddy-collab-repo");
        Directory.CreateDirectory(projectDir);

        var headlessFactory = new RecordingAcpSessionFactory();
        var desktopTransportFactory = new RecordingDesktopTransportFactory();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTurnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        headlessFactory.OnCreate = session =>
        {
            session.SessionIdToReturn = "codebuddy-sess-454";
            session.NextPromptHandler = async (_, _, token) =>
            {
                session.Emit(new AcpTextDeltaEvent("assistant", "Scanning files...", null));
                session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-1",
                    WorkflowTasks =
                    [
                        new AcpPlanEntry { Content = "Read", Status = "completed" },
                        new AcpPlanEntry { Content = "Inspect", Status = "in_progress" },
                    ],
                    Title = "Read foo.cs",
                    Kind = "read",
                    Status = "in_progress",
                }));
                turnStarted.TrySetResult();

                await releaseTurn.Task.WaitAsync(token).ConfigureAwait(false);

                session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-1",
                    Title = "Read foo.cs",
                    Kind = "read",
                    Status = "completed",
                    Stdout = "public class Foo {}",
                }));
                session.Emit(new AcpTextDeltaEvent("assistant", " Found 2 issues.", null));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        try
        {
            env.ConfigureHost(headlessFactory, desktopTransportFactory);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            runtime.Settings.Update(s => s.Agents.Collab.Enabled = true);
            await runtime.InitializeAsync(ct);

            var project = await runtime.AddProjectAsync(projectDir, "CodeBuddy Repo", activate: true, ct);
            var parentPane = runtime.OpenAgentTab("claude", projectDir);
            Assert.NotNull(parentPane);
            var parentId = parentPane!.Id;

            WaitUntil(() => runtime.FindAgentSession(parentId)?.IsConnected == true, ct);
            Assert.Equal(1, desktopTransportFactory.CreateCount);
            Assert.Equal(0, headlessFactory.CreateCount);

            // 1. Parent delegates a task to codebuddy via HeadlessCollabHandler.
            var collabHandler = AwAppHost.Get<HeadlessCollabHandler>();
            var delegated = ParsePayload(await collabHandler.CallToolAsync(
                parentId,
                "delegate_task",
                new JsonObject
                {
                    ["agent_id"] = "codebuddy",
                    ["title"] = "CodeBuddy Audit",
                    ["prompt"] = "Audit module X",
                },
                ct));

            var childItemId = delegated["item_id"]?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(childItemId));

            // Wait until the headless codebuddy session has connected, written AcpSessionId, and started streaming.
            await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, headlessFactory.CreateCount);
            var headlessSession = headlessFactory.LastSession!;
            var childItem = runtime.ProjectService.FindItem(childItemId!);
            Assert.NotNull(childItem);
            Assert.Equal("codebuddy-sess-454", childItem!.AcpSessionId);

            // 2. Status must already be synchronized BEFORE the user clicks into the child task.
            var activityService = AwAppHost.Get<IItemActivityService>();
            WaitUntil(() => activityService.Of(childItemId!) == ItemActivity.Working, ct);
            runtime.RefreshExplorerCollab();
            var batch = Assert.Single(runtime.ExplorerState.Collab.Batches, b => b.BatchId == parentId);
            var childRow = Assert.Single(batch.Members, m => m.TaskId == childItemId);
            Assert.Equal("Running", childRow.StatusLabel);
            Assert.True(childRow.CanCancel);

            // 3. User clicks the delegated child task in Explorer -> Collab panel.
            var desktopCreatesBeforeFocus = desktopTransportFactory.CreateCount;
            runtime.FocusCollabTask(childRow);

            // Must attach to the existing HeadlessAcpConversation — ZERO new ACP processes spawned!
            Assert.Equal(desktopCreatesBeforeFocus, desktopTransportFactory.CreateCount);
            Assert.Equal(1, headlessFactory.CreateCount);
            Assert.Null(runtime.FindAgentSession(childItemId!));
            var adapter = runtime.FindHeadlessAgentSession(childItemId!);
            Assert.NotNull(adapter);
            Assert.True(adapter!.IsAttached);
            Assert.True(adapter.State.HasCollabParent);
            Assert.True(adapter.State.IsBusy);

            // Snapshot must already contain the delegated prompt + in-progress streamed response and tool call.
            WaitUntil(
                () => adapter.State.Messages.Any(m =>
                    m.Kind == AwTimelineItemKind.Assistant
                    && m.MarkdownText.Contains("Scanning files...", StringComparison.Ordinal)),
                ct);
            var assistantMsg = adapter.State.Messages.Last(static m => m.Kind == AwTimelineItemKind.Assistant);
            Assert.Single(assistantMsg.ToolCalls, static t => t.Id == "tc-1");

            Assert.True(adapter.State.ActivityTray.WorkflowTasks[1].IsInProgress);

            // 4. Release the in-progress turn and verify live progress streams into the opened tab & status returns to Idle.
            releaseTurn.TrySetResult();
            WaitUntil(
                () => !adapter.State.IsBusy
                    && adapter.State.Messages.Any(m =>
                        m.Kind == AwTimelineItemKind.Assistant
                        && m.MarkdownText.Contains("Found 2 issues.", StringComparison.Ordinal)),
                ct);
            WaitUntil(() => activityService.Of(childItemId!) == ItemActivity.Idle, ct);
            runtime.RefreshExplorerCollab();
            var settledBatch = Assert.Single(runtime.ExplorerState.Collab.Batches, b => b.BatchId == parentId);
            var settledRow = Assert.Single(settledBatch.Members, m => m.TaskId == childItemId);
            Assert.Equal("Connected", settledRow.StatusLabel);
            Assert.False(settledRow.CanCancel);

            Assert.Equal(["completed", "pending"], adapter.State.ActivityTray.WorkflowTasks.Select(task => task.Status));
            var conversation = AwAppHost.Get<HeadlessAcpManager>().Find(childItemId);
            Assert.NotNull(conversation);
            using (var reattached = conversation.Attach(static _ => { }))
            {
                Assert.Equal(["completed", "pending"], reattached.Snapshot.Tasks?.Select(task => task.Status));
            }

            // 5. Follow-up user prompt from the opened tab must reuse the EXACT SAME single ACP session.
            headlessSession.NextPromptHandler = (_, _, _) =>
            {
                headlessSession.Emit(new AcpTextDeltaEvent("assistant", "Follow-up confirmed.", null));
                secondTurnDone.TrySetResult();
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };

            var sent = await runtime.SendAgentPromptAsync(childItemId!, CreateSendPayload("Please summarize the 2 issues"), ct);
            Assert.True(sent);
            await secondTurnDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            WaitUntil(
                () => adapter.State.Messages.Any(m =>
                    m.Kind == AwTimelineItemKind.Assistant
                    && m.MarkdownText.Contains("Follow-up confirmed.", StringComparison.Ordinal)),
                ct);
            Assert.Equal(1, headlessFactory.CreateCount);
            Assert.Equal(desktopCreatesBeforeFocus, desktopTransportFactory.CreateCount);
            Assert.Equal(2, headlessSession.Prompts.Count);

            Assert.Empty(adapter.State.ActivityTray.WorkflowTasks);
            using (var reattached = conversation.Attach(static _ => { }))
            {
                Assert.Null(reattached.Snapshot.Tasks);
            }

            // 6. Closing the child tab cleanly releases both the adapter and the underlying headless conversation.
            var headlessManager = AwAppHost.Get<HeadlessAcpManager>();
            Assert.NotNull(headlessManager.Find(childItemId!));
            Assert.True(await runtime.ActiveProjectDock!.CloseTabAsync(childItemId!, force: true));
            WaitUntil(() => headlessManager.Find(childItemId!) is null && headlessSession.IsDisposed, ct);
            Assert.Null(runtime.FindHeadlessAgentSession(childItemId!));
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task Read_session_marks_clipped_replies_and_can_read_the_tail_of_a_completed_delegation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = Path.Combine(env.Root, "long-reply");
        Directory.CreateDirectory(projectDir);
        const string marker = "… [truncated]";
        var answer = new string('x', 1200 - marker.Length - 1) + "🌍" + new string('y', 2500) + " end of review";
        var factory = new RecordingAcpSessionFactory();
        factory.OnCreate = session => session.NextPromptHandler = (_, _, _) =>
        {
            session.Emit(new AcpTextDeltaEvent("assistant", answer, null));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        try
        {
            env.ConfigureHost(factory, new RecordingDesktopTransportFactory());
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            runtime.Settings.Update(s => s.Agents.Collab.Enabled = true);
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Long reply", activate: true, ct);
            var parent = runtime.OpenAgentTab("claude", projectDir);
            Assert.NotNull(parent);
            WaitUntil(() => runtime.FindAgentSession(parent.Id)?.IsConnected == true, ct);
            var handler = AwAppHost.Get<HeadlessCollabHandler>();
            var delegated = ParsePayload(await handler.CallToolAsync(parent.Id, "delegate_task",
                new JsonObject { ["agent_id"] = "codebuddy", ["prompt"] = "Review this" }, ct));
            var id = delegated["item_id"]!.GetValue<string>();
            WaitUntil(() => factory.LastSession?.CompletedPromptCount == 1 && AwAppHost.Get<HeadlessAcpManager>().Find(id)?.IsBusy == false, ct);

            var preview = ParsePayload(await handler.CallToolAsync(parent.Id, "read_session", new JsonObject { ["item_id"] = id }, ct));
            var summary = preview["summary"]!.GetValue<string>();
            Assert.EndsWith(marker, summary, StringComparison.Ordinal);
            Assert.DoesNotContain("\uFFFD", summary, StringComparison.Ordinal);
            var expanded = ParsePayload(await handler.CallToolAsync(parent.Id, "read_session",
                new JsonObject { ["item_id"] = id, ["max_turns"] = 1, ["max_chars"] = 4096 }, ct));
            Assert.Contains(answer, expanded["summary"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Single(factory.LastSession!.Prompts);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task Local_headless_delegate_task_automatically_delivers_full_final_answer_via_await_events()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = Path.Combine(env.Root, "auto-report-repo");
        Directory.CreateDirectory(projectDir);

        var fullAnswer = "Code review summary:\n" + new string('R', 3710) + "\nFinal verdict: ready to merge.";
        var headlessFactory = new RecordingAcpSessionFactory
        {
            OnCreate = session => session.NextPromptHandler = (_, _, _) =>
            {
                session.Emit(new AcpTextDeltaEvent("assistant", fullAnswer, null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            },
        };

        try
        {
            env.ConfigureHost(headlessFactory, new RecordingDesktopTransportFactory());
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            runtime.Settings.Update(s => s.Agents.Collab.Enabled = true);
            await runtime.InitializeAsync(ct);

            await runtime.AddProjectAsync(projectDir, "Auto Report Repo", activate: true, ct);
            var parentPane = runtime.OpenAgentTab("claude", projectDir);
            Assert.NotNull(parentPane);
            WaitUntil(() => runtime.FindAgentSession(parentPane!.Id)?.IsConnected == true, ct);

            var handler = AwAppHost.Get<HeadlessCollabHandler>();
            var delegated = ParsePayload(await handler.CallToolAsync(
                parentPane!.Id,
                "delegate_task",
                new JsonObject
                {
                    ["agent_id"] = "codebuddy",
                    ["prompt"] = "Review the changes and report back.",
                },
                ct));
            var threadId = delegated["thread_id"]!.GetValue<string>();
            var taskId = delegated["task_id"]!.GetValue<string>();
            var childId = delegated["item_id"]!.GetValue<string>();

            var awaited = ParsePayload(await handler.CallToolAsync(
                parentPane.Id,
                "await_events",
                new JsonObject
                {
                    ["timeout_seconds"] = 10,
                    ["after_seq"] = 0,
                    ["thread_id"] = threadId,
                },
                ct));
            Assert.False(awaited["timed_out"]?.GetValue<bool>());
            var ev = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(awaited["events"])));
            Assert.Equal("reply_thread", ev["kind"]?.GetValue<string>());
            Assert.Equal(taskId, ev["task_id"]?.GetValue<string>());
            Assert.Equal(childId, ev["from_item_id"]?.GetValue<string>());
            Assert.Equal("agreed", ev["outcome"]?.GetValue<string>());
            Assert.Equal(fullAnswer, ev["summary"]?.GetValue<string>());
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task HeadlessCollabHandler_list_peers_read_session_and_send_message_reuse_open_desktop_controller()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = Path.Combine(env.Root, "desktop-peer-repo");
        Directory.CreateDirectory(projectDir);

        var headlessFactory = new RecordingAcpSessionFactory();
        var desktopTransportFactory = new RecordingDesktopTransportFactory();

        try
        {
            env.ConfigureHost(headlessFactory, desktopTransportFactory);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            runtime.Settings.Update(s => s.Agents.Collab.Enabled = true);
            await runtime.InitializeAsync(ct);

            var project = await runtime.AddProjectAsync(projectDir, "Peer Repo", activate: true, ct);
            var desktopPane = runtime.OpenAgentTab("claude", projectDir);
            Assert.NotNull(desktopPane);
            var desktopItemId = desktopPane!.Id;
            WaitUntil(() => runtime.FindAgentSession(desktopItemId)?.IsConnected == true, ct);

            // Seed one turn on the desktop tab so read_session has content.
            var prompt = "Inspect build config " + new string('x', 500);
            Assert.True(await runtime.SendAgentPromptAsync(desktopItemId, CreateSendPayload(prompt), ct));

            Assert.Equal(SessionName.FromPrompt(prompt, 60), runtime.ProjectService.FindItem(desktopItemId)?.Title);

            var callerItem = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "codebuddy",
                Title = "CodeBuddy Worker",
                Surface = AgentSurface.Gui,
            };
            runtime.ProjectService.AddItem(project, callerItem);

            var collabHandler = AwAppHost.Get<HeadlessCollabHandler>();

            // list_peers sees the open desktop AwAcpSessionController as connected.
            var peersPayload = ParsePayload(await collabHandler.CallToolAsync(callerItem.Id, "list_peers", null, ct));
            var sessions = Assert.IsType<JsonArray>(peersPayload["sessions"]);
            var desktopPeer = sessions.OfType<JsonObject>()
                .FirstOrDefault(s => string.Equals(s["item_id"]?.GetValue<string>(), desktopItemId, StringComparison.Ordinal));
            Assert.NotNull(desktopPeer);
            Assert.True(desktopPeer!["connected"]?.GetValue<bool>());

            // read_session reads from the open desktop controller without spawning a headless conversation.
            var readPayload = ParsePayload(await collabHandler.CallToolAsync(
                callerItem.Id,
                "read_session",
                new JsonObject { ["item_id"] = desktopItemId, ["max_turns"] = 1 },
                ct));
            Assert.True(readPayload["connected"]?.GetValue<bool>());
            Assert.Contains(prompt, readPayload["summary"]?.GetValue<string>() ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("[User]", readPayload["summary"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.DoesNotContain(prompt, runtime.FindAgentSession(desktopItemId)!.ReadRecentSummary(), StringComparison.Ordinal);

            // send_message delivers directly to the open desktop controller without spawning a duplicate headless ACP session.
            var sendPayload = ParsePayload(await collabHandler.CallToolAsync(
                callerItem.Id,
                "send_message",
                new JsonObject
                {
                    ["item_id"] = desktopItemId,
                    ["message"] = "Status update from CodeBuddy",
                },
                ct));
            Assert.True(sendPayload["delivered"]?.GetValue<bool>());
            Assert.Equal(0, headlessFactory.CreateCount);
            Assert.Null(AwAppHost.Get<HeadlessAcpManager>().Find(desktopItemId));
            Assert.Contains(
                desktopTransportFactory.Prompts,
                static p => p.Contains("Status update from CodeBuddy", StringComparison.Ordinal));
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task Headless_collab_permission_approval_and_cancel_sync_through_explorer_collab_panel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = Path.Combine(env.Root, "collab-approval-repo");
        Directory.CreateDirectory(projectDir);

        var headlessFactory = new RecordingAcpSessionFactory();
        var desktopTransportFactory = new RecordingDesktopTransportFactory();
        var approvalRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? resolvedOptionId = null;

        headlessFactory.OnCreate = session =>
        {
            session.SessionIdToReturn = "codebuddy-sess-approval";
            session.NextPromptHandler = async (_, _, token) =>
            {
                var reqTask = session.Callbacks.OnPermissionRequest!(new AcpPermissionRequest
                {
                    ToolCall = new AcpToolCallUpdate
                    {
                        ToolCallId = "perm-1",
                        Title = "Run dotnet test",
                        Command = "dotnet test",
                        Kind = "execute",
                    },
                    Options =
                    [
                        new AcpPermissionOption { OptionId = "allow_once", Name = "Allow once", Kind = "allow_once" },
                        new AcpPermissionOption { OptionId = "reject_once", Name = "Deny", Kind = "reject_once" },
                    ],
                }, token);
                approvalRequested.TrySetResult();
                resolvedOptionId = await reqTask.ConfigureAwait(false);
                session.Emit(new AcpTextDeltaEvent("assistant", $"Approved with {resolvedOptionId}.", null));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        try
        {
            env.ConfigureHost(headlessFactory, desktopTransportFactory);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            runtime.Settings.Update(s => s.Agents.Collab.Enabled = true);
            await runtime.InitializeAsync(ct);

            var project = await runtime.AddProjectAsync(projectDir, "Approval Repo", activate: true, ct);
            var parentPane = runtime.OpenAgentTab("claude", projectDir);
            Assert.NotNull(parentPane);
            var parentId = parentPane!.Id;

            var collabHandler = AwAppHost.Get<HeadlessCollabHandler>();
            var delegated = ParsePayload(await collabHandler.CallToolAsync(
                parentId,
                "delegate_task",
                new JsonObject
                {
                    ["agent_id"] = "codebuddy",
                    ["prompt"] = "Run test suite",
                },
                ct));
            var childItemId = delegated["item_id"]!.GetValue<string>();

            await approvalRequested.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var activityService = AwAppHost.Get<IItemActivityService>();
            WaitUntil(() => activityService.Of(childItemId) == ItemActivity.Waiting, ct);

            runtime.RefreshExplorerCollab();
            var approvalRow = Assert.Single(runtime.ExplorerState.Collab.PendingApprovals);
            Assert.Equal("Run dotnet test", approvalRow.Detail);

            // Resolve approval from Explorer Collab panel and confirm the headless turn finishes with allow_once.
            runtime.HandleCollabApprovalDecision(approvalRow, approve: true);
            var headlessSession = headlessFactory.LastSession!;
            WaitUntil(() => headlessSession.CompletedPromptCount >= 1, ct);
            Assert.Equal("allow_once", resolvedOptionId);
            Assert.Empty(runtime.ExplorerState.Collab.PendingApprovals);

            // The approval row must not displace either message in a one-turn read.
            var read = ParsePayload(await collabHandler.CallToolAsync(parentId, "read_session",
                new JsonObject { ["item_id"] = childItemId, ["max_turns"] = 1 }, ct));
            var summary = read["summary"]!.GetValue<string>();
            Assert.Contains("Run test suite", summary, StringComparison.Ordinal);
            Assert.Contains("Approved with allow_once.", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("Run dotnet test", summary, StringComparison.Ordinal);

            // Start a second long-running turn and cancel it via Explorer Collab panel without creating a duplicate process.
            headlessSession.NextPromptHandler = async (_, _, token) =>
            {
                secondTurnStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                return new AcpPromptResult { StopReason = "cancelled" };
            };

            var conversation = AwAppHost.Get<HeadlessAcpManager>().Find(childItemId);
            Assert.NotNull(conversation);
            await conversation!.DeliverCollabPromptAsync("Long running follow-up", cancellationToken: ct);
            await secondTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            runtime.RefreshExplorerCollab();
            var batch = Assert.Single(runtime.ExplorerState.Collab.Batches, b => b.BatchId == parentId);
            var runningRow = Assert.Single(batch.Members, m => m.TaskId == childItemId);
            Assert.True(runningRow.CanCancel);

            runtime.CancelCollabTask(runningRow);
            WaitUntil(() => headlessSession.CancelCalled && !conversation.IsBusy, ct);
            Assert.Equal(1, headlessFactory.CreateCount);

            // The stopped turn is not confirmed by the agent yet, so a delivery that needs an idle session is refused (#486).
            var commits = 0;
            var whenIdle = new CollabDeliveryRequest("Result", ShouldCommit: () => ++commits > 0, RequireIdle: true);
            headlessSession.NextPromptHandler = null;
            headlessSession.IsAwaitingIdle = true;
            Assert.False(await conversation.DeliverCollabPromptAsync(whenIdle, ct));
            Assert.Equal(0, commits);

            headlessSession.IsAwaitingIdle = false;
            Assert.True(await conversation.DeliverCollabPromptAsync(whenIdle, ct));
            Assert.Equal(1, commits);
            WaitUntil(() => headlessSession.Prompts.Contains("Result"), ct);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    private static JsonObject ParsePayload(JsonObject toolResult)
    {
        var isError = toolResult["isError"]?.GetValue<bool>() ?? false;
        var text = toolResult["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty;
        Assert.False(isError, $"Collab tool returned error: {text}");
        return Assert.IsType<JsonObject>(JsonNode.Parse(text));
    }

    private static AwComposerSendPayload CreateSendPayload(string text) => new(
        Text: text,
        Attachments: [],
        ModeId: "default",
        CustomAgentId: null,
        ModelId: "model-a",
        PermissionId: "default",
        EffortIndex: 1,
        FastMode: false,
        ThinkingEnabled: true);

    internal static void WaitUntil(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(20);
        }

        Assert.True(predicate(), "Timed out waiting for collaboration state synchronization.");
    }

    internal sealed class IsolatedHostEnv : IDisposable
    {
        public IsolatedHostEnv()
        {
            Paths = new TempAppPaths();
            Directory.CreateDirectory(Paths.DataDirectory);
            Directory.CreateDirectory(Paths.CacheDirectory);
            Directory.CreateDirectory(Paths.Home);
        }

        public TempAppPaths Paths { get; }

        public string Root => Paths.Root;

        public void ConfigureHost(
            RecordingAcpSessionFactory headlessFactory,
            RecordingDesktopTransportFactory desktopTransportFactory)
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new StubScanner(
                [
                    new AgentInstallation { AgentId = "claude", Path = "/usr/local/bin/claude", Version = "2.1.0" },
                    new AgentInstallation { AgentId = "codebuddy", Path = "/usr/local/bin/codebuddy", Version = "2.185.0" },
                ])));
                services.Replace(ServiceDescriptor.Singleton<IExecutableLocator, StubExecutableLocator>());
                services.Replace(ServiceDescriptor.Singleton<ILoginEnvironment, StubLoginEnvironment>());
                services.Replace(ServiceDescriptor.Singleton<IAgentBackendResolver, StubBackendResolver>());
                services.Replace(ServiceDescriptor.Singleton<IAcpSessionFactory>(headlessFactory));
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(desktopTransportFactory));
            };
        }

        public void Dispose() => Paths.Dispose();
    }

    internal sealed class RecordingAcpSessionFactory : IAcpSessionFactory
    {
        private int _createCount;

        public int CreateCount => Volatile.Read(ref _createCount);

        public FakeAcpSession? LastSession { get; private set; }

        public Action<FakeAcpSession>? OnCreate { get; set; }

        public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
        {
            Interlocked.Increment(ref _createCount);
            var session = new FakeAcpSession(plan, callbacks);
            OnCreate?.Invoke(session);
            LastSession = session;
            return session;
        }
    }

    internal sealed class FakeAcpSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks) : IAcpSession
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _completedPrompts;

        public AcpSessionCallbacks Callbacks { get; } = callbacks;

        public string SessionIdToReturn { get; set; } = "sess-headless-1";

        public bool CancelCalled { get; private set; }

        public bool IsAwaitingIdle { get; set; }

        public bool IsDisposed { get; private set; }

        public List<string> Prompts { get; } = [];

        public Func<string, IReadOnlyList<AcpPromptAttachment>?, CancellationToken, Task<AcpPromptResult>>? NextPromptHandler { get; set; }

        public int CompletedPromptCount => Volatile.Read(ref _completedPrompts);

        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }

        public Task ProcessExited => _exited.Task;

        public string? SessionId { get; private set; }

        public AcpInitializeResult? Initialized { get; private set; }

        public AcpSessionModeState? Modes => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public AcpSessionModelState? Models => new()
        {
            CurrentModelId = "model-a",
            AvailableModels = [new AcpModelInfo { ModelId = "model-a", Name = "Model A" }],
        };

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public IAcpDialect Dialect => GenericAcpDialect.Instance;

        public string SourceLabel => plan.SourceLabel;

        public void Emit(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);

        public Task<AcpSessionStartResult> StartAsync(
            string workingDirectory,
            IReadOnlyList<string>? additionalDirectories = null,
            string? resumeSessionId = null,
            CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            SessionId = SessionIdToReturn;
            Initialized = new AcpInitializeResult();
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
                Models = Models,
            });
        }

        public async Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
        {
            Prompts.Add(text);
            var handler = NextPromptHandler;
            NextPromptHandler = null;
            AcpPromptResult result;
            if (handler is not null)
            {
                result = await handler(text, attachments, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Emit(new AcpTextDeltaEvent("assistant", $"Echo: {text}", null));
                result = new AcpPromptResult { StopReason = "end_turn" };
            }

            Interlocked.Increment(ref _completedPrompts);
            return result;
        }

        public Task CancelAsync()
        {
            CancelCalled = true;
            return Task.CompletedTask;
        }

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogoutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpSessionListResult());

        public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(string sourceSessionId, string workingDirectory, IReadOnlyDictionary<string, string?> environmentOverrides, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CloseSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) => null;

        public string GetStderrSnapshot() => string.Empty;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            IsDisposed = true;
            _exited.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class RecordingDesktopTransportFactory : IAwAgentTransportFactory
    {
        private int _createCount;

        public int CreateCount => Volatile.Read(ref _createCount);

        public ConcurrentQueue<string> Prompts { get; } = new();

        public IAwAgentTransport Create(string agentId)
        {
            Interlocked.Increment(ref _createCount);
            return new FakeDesktopTransport(this, agentId);
        }

        private sealed class FakeDesktopTransport(RecordingDesktopTransportFactory owner, string agentId) : IAwAgentTransport
        {
            private bool _connected;

            public event Action<AcpRuntimeEvent>? EventReceived;

            public bool IsConnected => _connected;

            public string? SessionId => _connected ? "desktop-sess-" + agentId : null;

            public int ProtocolVersion => 2;

            public string SourceLabel => "FakeDesktopACP";

            public AcpSessionModeState? Modes => null;

            public AcpSessionModelState? Models => new()
            {
                CurrentModelId = "model-a",
                AvailableModels = [new AcpModelInfo { ModelId = "model-a", Name = "Model A" }],
            };

            public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

            public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

            public Task<AcpSessionStartResult> StartAsync(
                AwAgentTransportStartRequest request,
                AcpSessionCallbacks callbacks,
                CancellationToken cancellationToken = default)
            {
                _connected = true;
                return Task.FromResult(new AcpSessionStartResult
                {
                    SessionId = "desktop-sess-" + agentId,
                    Models = Models,
                });
            }

            public Task<AcpPromptResult> PromptAsync(
                string text,
                IReadOnlyList<AcpPromptAttachment>? attachments = null,
                Action? onPromptWritten = null,
                CancellationToken cancellationToken = default)
            {
                owner.Prompts.Enqueue(text);
                onPromptWritten?.Invoke();
                EventReceived?.Invoke(new AcpTextDeltaEvent("message", $"Desktop reply: {text}", "dm-1"));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            }

            public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                _connected = false;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StubScanner(IReadOnlyList<AgentInstallation> installs) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new() { Installations = [.. installs] };

        public bool IsScanning => false;

        public event EventHandler? Changed { add { } remove { } }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) =>
            installs.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }

    internal sealed class StubExecutableLocator : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) => [$"/usr/local/bin/{name}"];
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = "/usr/local/bin:/usr/bin" });
    }

    private sealed class StubBackendResolver : IAgentBackendResolver
    {
        public string? ResolvePreferredBackendRef(AgentDefinition definition, AgentProfile profile, Project? project = null) => null;

        public string? DescribeBackend(AgentDefinition definition, string? backendRef) => null;

        public string? ResolveEffectiveAccountId(AgentDefinition definition, AgentProfile profile, Project? project = null, AgentLaunchOptions? launch = null) => null;

        public Task<ResolvedAgentBackend> ResolveAsync(
            AgentDefinition definition,
            AgentProfile profile,
            Project? project = null,
            AgentLaunchOptions? launch = null,
            CancellationToken cancellationToken = default,
            string? defaultModel = null) =>
            Task.FromResult(new ResolvedAgentBackend(string.Empty, false, definition.Name, null, null, new Dictionary<string, string>(), [], null, []));
    }
}
