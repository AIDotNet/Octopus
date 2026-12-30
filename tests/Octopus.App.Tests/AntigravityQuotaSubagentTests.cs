using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.Agents.Providers;
using Octopus.Agents.Subagents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for shared Antigravity quota-exhaustion detection, headless/desktop subagent turn settlement,
/// child step cleanup on interruption, and poll-race protection.
/// </summary>
public sealed class AntigravityQuotaSubagentTests
{
    private static readonly AcpDialectRegistry Dialects = new();

    [Theory]
    [InlineData("Individual quota reached.")]
    [InlineData("Individual quota reached. Resets in 64h.")]
    [InlineData("⚠ Individual quota reached. Please upgrade your subscription to increase your limits. Resets in 4h5m24s.")]
    [InlineData("⚠️ Individual quota reached. Resets in 4h5m24s.")]
    [InlineData("Review finished.\n⚠️ Individual quota reached. Resets in 4h5m24s.")]
    [InlineData("**⚠️ Individual quota reached. Resets in 4h5m24s.**")]
    [InlineData("**⚠ Individual quota reached.** Resets in 4h5m24s.")]
    [InlineData("⚠️ **Individual quota reached.** Resets in 4h5m24s.")]
    [InlineData("*⚠ Individual quota reached. Resets in 4h5m24s.*")]
    [InlineData("> ⚠️ Individual quota reached. Resets in 4h5m24s.")]
    [InlineData("> **⚠️ Individual quota reached.**\n> Please upgrade your subscription to increase your limits.\n> Resets in 4h5m24s.")]
    [InlineData("Partial answer.\r\n\r\n⚠️ Individual quota reached.\r\nResets in 2h15m.\r\n\r\n")]
    [InlineData("⚠️ Individual quota reached.\n\nResets in 4h5m24s.")]
    [InlineData("Here is the diff:\n```csharp\nvar x = 1;\n```\n⚠️ Individual quota reached. Resets in 4h5m24s.")]
    public void AntigravityQuotaNotice_matches_real_notices_across_variants(string markdown) =>
        Assert.True(AntigravityQuotaNotice.IsMatch(markdown));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t  ")]
    [InlineData("Reviewed the Individual quota reached. message.")]
    [InlineData("Here is the error output:\n```text\n⚠️ Individual quota reached. Resets in 4h5m24s.\n```")]
    [InlineData("```text\n⚠️ Individual quota reached. Resets in 4h5m24s.")]
    [InlineData("> ```\n> ⚠️ Individual quota reached. Resets in 4h5m24s.\n> ```")]
    [InlineData("`⚠️ Individual quota reached. Resets in 4h5m24s.`")]
    [InlineData("\"⚠️ Individual quota reached. Resets in 4h5m24s.\"")]
    [InlineData("'Individual quota reached. Resets in 4h5m24s.'")]
    [InlineData("- ⚠️ Individual quota reached. Resets in 4h5m24s.")]
    [InlineData("* Individual quota reached. Resets in 4h5m24s.")]
    [InlineData("Individual quota reached. That is the string Antigravity CLI prints when a user exhausts their quota.")]
    [InlineData("Here is the warning:\n> ⚠️ Individual quota reached. Resets in 4h5m24s.\n\nLet me update the parser to handle this format.")]
    [InlineData("The exact string emitted by the CLI is:\nIndividual quota reached.")]
    public void AntigravityQuotaNotice_rejects_prose_quotes_and_code_blocks(string? markdown) =>
        Assert.False(AntigravityQuotaNotice.IsMatch(markdown));

    [Fact]
    public void Desktop_bridge_handles_chunked_markdown_trailing_empty_segments_and_code_block_quotes()
    {
        var dataDir = Directory.CreateTempSubdirectory("octopus-agy-quota-bridge-").FullName;
        try
        {
            var (state, bridge) = StartBridge("agy", "agy-root", dataDir);
            using var _ = bridge;

            // Keep a parent transcript on disk so OnTurnEnded does not finalize missing transcripts on normal end_turn.
            var parentPath = AgySubagentTranscript.TranscriptPathFor("agy-root", dataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(parentPath) ?? dataDir);
            File.WriteAllText(parentPath, string.Empty);

            // 1. Quoting the quota notice inside a fenced code block must NOT interrupt running Antigravity subagents.
            var epoch1 = bridge.BeginUserTurn("Explain the quota notice");
            bridge.EnqueueEvent(AgyLaunch("sub-quote", "Code Reviewer"));
            bridge.EnqueueEvent(new AcpTextDeltaEvent(
                "message",
                "Antigravity prints this when quota runs out:\n```text\n⚠️ Individual quota reached. Resets in 4h5m24s.\n```",
                "m-quote"));
            bridge.EndUserTurn(epoch1, new AcpPromptResult { StopReason = "end_turn" });

            Assert.True(Assert.Single(state.ActivityTray.Subagents).IsRunning);

            // 2. Chunked markdown bold/multi-line quota notice + trailing empty markdown segment DOES interrupt.
            var epoch2 = bridge.BeginUserTurn("Continue");
            bridge.EnqueueEvent(new AcpTextDeltaEvent("message", "**⚠ Individual quota ", "m-quota"));
            bridge.EnqueueEvent(new AcpTextDeltaEvent("message", "reached.**\n", "m-quota"));
            bridge.EnqueueEvent(new AcpTextDeltaEvent("message", "Resets in 4h5m24s.", "m-quota"));
            var activeAssistant = state.Messages.Last(static m => m.Kind == AwTimelineItemKind.Assistant);
            activeAssistant.Segments.Add(new AwMarkdownSegment { Id = "seg-trailing-empty", Text = "   " });
            bridge.EndUserTurn(epoch2, new AcpPromptResult { StopReason = "end_turn" });

            var settled = Assert.Single(state.ActivityTray.Subagents);
            Assert.True(settled.IsInterrupted);
            Assert.False(state.ActivityTray.HasRunning);
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public void Desktop_bridge_settles_subagents_when_busy_autonomous_turn_ends_via_session_state()
    {
        var dataDir = Directory.CreateTempSubdirectory("octopus-agy-quota-busy-").FullName;
        try
        {
            var (state, bridge) = StartBridge("agy", "agy-busy", dataDir);
            using var _ = bridge;

            // Async turn task marks the bridge busy without setting _v2AutonomousTurnActive.
            bridge.EnqueueEvent(new AcpAsyncTaskEvent("turn-1", "Autonomous turn", null, "running", null) { TaskType = "turn" });
            Assert.True(state.IsBusy);

            bridge.EnqueueEvent(AgyLaunch("sub-busy", "Audit Worker"));
            Assert.True(Assert.Single(state.ActivityTray.Subagents).IsRunning);

            bridge.EnqueueEvent(new AcpTextDeltaEvent("message", "> ⚠️ Individual quota reached.\n> Resets in 1h30m.", "m-auto"));
            bridge.EnqueueEvent(new AcpSessionStateEvent("idle", "end_turn"));

            var item = Assert.Single(state.ActivityTray.Subagents);
            Assert.True(item.IsInterrupted);
            Assert.False(state.IsBusy);

            bridge.EnqueueEvent(new AcpAsyncTaskEvent("turn-1", "Autonomous turn", null, "completed", null) { TaskType = "turn" });
            Assert.False(state.ActivityTray.HasRunning);
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task InterruptRunning_settles_in_progress_steps_and_ignores_late_poll_spawns()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Directory.CreateTempSubdirectory("octopus-agy-poll-race-").FullName;
        try
        {
            var owner = new ControlledTrackerOwner("agy");
            using var tracker = new AwSubagentTracker(owner, TimeProvider.System)
            {
                ReadsAntigravityTranscripts = true,
                AntigravityDataDir = dataDir,
            };
            tracker.Attach("agy-race-parent");

            var parentPath = AgySubagentTranscript.TranscriptPathFor("agy-race-parent", dataDir);
            var child1Path = AgySubagentTranscript.TranscriptPathFor("agy-child-1", dataDir);
            var child2Path = AgySubagentTranscript.TranscriptPathFor("agy-child-2", dataDir);
            var child3Path = AgySubagentTranscript.TranscriptPathFor("agy-child-3", dataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(parentPath) ?? dataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(child1Path) ?? dataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(child2Path) ?? dataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(child3Path) ?? dataDir);

            // Launch child 1 (bound with 1 completed step + 1 in_progress step) and child 2 (still unbound).
            tracker.TryHandleToolCall(AgyLaunch("c1", "Bound Worker").Update, sessionId: null, out _);
            await File.WriteAllLinesAsync(parentPath, [Spawned("agy-child-1", child1Path)], ct);
            await File.WriteAllLinesAsync(
                child1Path,
                [
                    """{"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"read_file","args":{"Path":"\"/repo/A.cs\""}},{"name":"run_command","args":{"CommandLine":"\"dotnet test\"","toolSummary":"\"Run tests\""}}],"content":""}""",
                    """{"type":"GENERIC","status":"DONE","content":"ok"}""",
                ],
                ct);
            await tracker.PollAsync(finalizeMissing: false);

            Assert.Equal([false, true], owner.Items[0].Steps.Select(static s => s.IsRunning));

            tracker.TryHandleToolCall(AgyLaunch("c2", "Unbound Worker").Update, sessionId: null, out _);
            await File.AppendAllLinesAsync(parentPath, [Spawned("agy-child-2", child2Path)], ct);

            // Pause PollCoreAsync right before it applies the parent delta on the owner thread, then call InterruptRunning().
            owner.PauseNextInvoke();
            var inFlightPoll = tracker.PollAsync(finalizeMissing: false);
            await owner.WaitUntilInvokePausedAsync(ct);

            tracker.InterruptRunning();
            owner.ResumePausedInvoke();
            await inFlightPoll;

            // Both items must be interrupted; child 1's in_progress step must be settled, and child 2 must stay unbound.
            Assert.Equal(2, owner.Items.Count);
            Assert.True(owner.Items[0].IsInterrupted);
            Assert.Equal(["completed", "failed"], owner.Items[0].Steps.Select(static s => s.Status));
            Assert.All(owner.Items[0].Steps, static s => Assert.False(s.IsRunning));

            Assert.True(owner.Items[1].IsInterrupted);
            Assert.Null(owner.Items[1].ConversationId);
            Assert.Null(owner.Items[1].TranscriptPath);

            // Now launch child 3 in a fresh turn while child 2 remains interrupted with ConversationId == null.
            // A new spawn written to the parent transcript must bind ONLY to running child 3, never to interrupted child 2.
            tracker.TryHandleToolCall(AgyLaunch("c3", "Fresh Worker").Update, sessionId: null, out _);
            await File.AppendAllLinesAsync(parentPath, [Spawned("agy-child-3", child3Path)], ct);
            await tracker.PollAsync(finalizeMissing: false);

            Assert.Null(owner.Items[1].ConversationId);
            Assert.True(owner.Items[2].IsRunning);
            Assert.Equal("agy-child-3", owner.Items[2].ConversationId);
            Assert.Equal(child3Path, owner.Items[2].TranscriptPath);
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task HeadlessAcpConversation_interrupts_running_subagents_on_quota_exhaustion_and_error_stop()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempRoot = Directory.CreateTempSubdirectory("octopus-headless-agy-quota-").FullName;
        var projectDir = Path.Combine(tempRoot, "repo");
        var agyDataDir = Path.Combine(tempRoot, "agy-data");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(agyDataDir);

        try
        {
            var agyDefinition = AgentCatalog.FindBuiltInDefinition("agy")
                ?? throw new InvalidOperationException("Built-in 'agy' agent definition not found.");
            var sessionFactory = new CollabHeadlessAttachRegressionTests.RecordingAcpSessionFactory();
            sessionFactory.OnCreate = session => session.SessionIdToReturn = "agy-headless-root";

            var project = new Project
            {
                Id = "proj-1",
                Name = "Quota Repo",
                Path = projectDir,
            };
            var item = new ProjectItem
            {
                Id = "item-1",
                Kind = ProjectItemKind.Agent,
                AgentId = "agy",
                Title = "Antigravity Headless",
            };
            var installation = new AgentInstallation
            {
                AgentId = "agy",
                Path = "/usr/local/bin/agy",
                Version = "1.5.15",
            };

            var parentTranscript = AgySubagentTranscript.TranscriptPathFor("agy-headless-root", agyDataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(parentTranscript) ?? agyDataDir);
            await File.WriteAllTextAsync(parentTranscript, string.Empty, ct);

            await using var conversation = new HeadlessAcpConversation(
                project,
                item,
                agyDefinition,
                installation,
                new InMemorySettingsStore(),
                new StubBackendResolver(),
                new McpConfigInjector(Path.Combine(tempRoot, "codex-config.toml")),
                new AcpLaunchResolver(new CollabHeadlessAttachRegressionTests.StubExecutableLocator(), new StubLoginEnvironment(), dialects: Dialects),
                sessionFactory,
                static _ => true);
            conversation.Subagents.AntigravityDataDir = agyDataDir;

            var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            conversation.TurnFinished += (_, _, _, _, _) => turnDone.TrySetResult();

            using var attachment = conversation.Attach(static _ => { });
            await WaitUntilAsync(() => sessionFactory.LastSession?.IsConnected == true, ct);
            var session = sessionFactory.LastSession;
            Assert.NotNull(session);

            // 1. Quota exhaustion emitted as chunked markdown + end_turn must interrupt running Antigravity subagents.
            session.NextPromptHandler = (_, _, _) =>
            {
                session.Emit(AgyLaunch("sub-quota", "Blind Auditor"));
                session.Emit(new AcpTextDeltaEvent("message", "**⚠️ Individual quota ", "m1"));
                session.Emit(new AcpTextDeltaEvent("message", "reached.**\nResets in 4h5m24s.", "m1"));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            await conversation.EnqueuePromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "Run audit" });
            await turnDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            using (var snap1 = conversation.Attach(static _ => { }))
            {
                var subagents1 = snap1.Snapshot.Subagents;
                Assert.NotNull(subagents1);
                var sub1 = Assert.Single(subagents1);
                Assert.Equal("sub-quota", sub1.Id);
                Assert.Equal("interrupted", sub1.Status);
                Assert.NotNull(sub1.EndedAt);
            }

            // 2. stopReason == "error" (without throwing an exception) must interrupt running subagents and settle child steps.
            turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.NextPromptHandler = (_, _, _) =>
            {
                session.Emit(AgyLaunch("sub-err", "Error Worker"));
                session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "child-step-1",
                    ParentToolCallId = "sub-err",
                    Name = "run_command",
                    Kind = "execute",
                    Title = "dotnet test",
                    Status = "in_progress",
                }));
                session.Emit(new AcpTextDeltaEvent("message", "Starting checks.", "m2"));
                return Task.FromResult(new AcpPromptResult { StopReason = "error" });
            };
            await conversation.EnqueuePromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "Run tests" });
            await turnDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            using (var snap2 = conversation.Attach(static _ => { }))
            {
                var subagents2 = snap2.Snapshot.Subagents;
                Assert.NotNull(subagents2);
                var subErr = Assert.Single(subagents2, static s => s.Id == "sub-err");
                Assert.Equal("interrupted", subErr.Status);
                var steps = subErr.Steps;
                Assert.NotNull(steps);
                var step = Assert.Single(steps);
                Assert.Equal("failed", step.Status);
            }

            // 3. Normal end_turn quoting the quota string in a fenced code block must keep the running subagent alive.
            turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.NextPromptHandler = (_, _, _) =>
            {
                session.Emit(AgyLaunch("sub-live", "Live Worker"));
                session.Emit(new AcpTextDeltaEvent(
                    "message",
                    "Documented the notice:\n```\n⚠️ Individual quota reached. Resets in 4h5m24s.\n```",
                    "m3"));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            await conversation.EnqueuePromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "Document notice" });
            await turnDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            using (var snap3 = conversation.Attach(static _ => { }))
            {
                var subagents3 = snap3.Snapshot.Subagents;
                Assert.NotNull(subagents3);
                var subLive = Assert.Single(subagents3, static s => s.Id == "sub-live");
                Assert.Equal("running", subLive.Status);
            }

            // 4. Autonomous turn ending with a blockquoted quota notice interrupts the running subagent on headless too.
            session.Emit(new AcpSessionStateEvent("running", null));
            session.Emit(new AcpTextDeltaEvent("message", "> ⚠️ Individual quota reached. Resets in 2h.", "m4"));
            session.Emit(new AcpSessionStateEvent("idle", "end_turn"));

            using (var snap4 = conversation.Attach(static _ => { }))
            {
                var subagents4 = snap4.Snapshot.Subagents;
                Assert.NotNull(subagents4);
                var subLive = Assert.Single(subagents4, static s => s.Id == "sub-live");
                Assert.Equal("interrupted", subLive.Status);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static (AwAgentGuiTabState State, AwAgentTurnBridge Bridge) StartBridge(string agentId, string sessionId, string dataDir)
    {
        var state = new AwAgentGuiTabState { AgentId = agentId };
        var bridge = new AwAgentTurnBridge(state);
        bridge.Subagents.AntigravityDataDir = dataDir;
        bridge.BeginSession(1);
        bridge.ApplySessionStart(new AcpSessionStartResult { SessionId = sessionId });
        return (state, bridge);
    }

    private static AcpToolCallEvent AgyLaunch(string toolCallId, string role)
    {
        using var doc = JsonDocument.Parse($$"""
            {
              "toolCallId": "{{toolCallId}}",
              "name": "invoke_subagent",
              "title": "Run invoke_subagent",
              "status": "completed",
              "rawInput": { "TypeName": "research", "Role": "{{role}}" }
            }
            """);
        return new AcpToolCallEvent(AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, Dialects.Resolve("antigravity")));
    }

    private static string Spawned(string conversationId, string transcript) => JsonSerializer.Serialize(new
    {
        type = "GENERIC",
        status = "DONE",
        content = $"Created the following subagent:\n{{\n  \"conversationId\": \"{conversationId}\",\n  \"logAbsoluteUri\": \"{new Uri(transcript).AbsoluteUri}\"\n}}",
    });

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not met within timeout.");
            }

            await Task.Delay(20, ct).ConfigureAwait(false);
        }
    }

    private sealed class ControlledTrackerOwner(string agentId) : IAwSubagentTrackerOwner
    {
        private TaskCompletionSource? _paused;
        private TaskCompletionSource? _resume;
        private int _pauseArmed;

        public IList<AwSubagentActivityItem> Items { get; } = [];

        public string AgentId { get; } = agentId;

        public bool CanSchedule => false;

        public void PauseNextInvoke()
        {
            Volatile.Write(ref _resume, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref _paused, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref _pauseArmed, 1);
        }

        public Task WaitUntilInvokePausedAsync(CancellationToken ct) =>
            (Volatile.Read(ref _paused) ?? throw new InvalidOperationException("PauseNextInvoke was not called."))
                .Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        public void ResumePausedInvoke() => Interlocked.Exchange(ref _resume, null)?.TrySetResult();

        public void NotifyChanged()
        {
        }

        public void NotifyElapsedChanged()
        {
        }

        public void Post(Action action) => action();

        public async Task InvokeAsync(Action action)
        {
            if (Interlocked.Exchange(ref _pauseArmed, 0) == 1)
            {
                var paused = Volatile.Read(ref _paused);
                var resume = Volatile.Read(ref _resume);
                if (paused is not null && resume is not null)
                {
                    paused.TrySetResult();
                    await resume.Task.ConfigureAwait(false);
                }
            }

            action();
        }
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

        public string? ResolveEffectiveAccountId(
            AgentDefinition definition,
            AgentProfile profile,
            Project? project = null,
            AgentLaunchOptions? launch = null) => null;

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
