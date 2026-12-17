using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Issue #404: late root-session events after a turn ends/errors must never spawn an orphan streaming turn.</summary>
public sealed class LateTurnEventTests
{
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    [AvaloniaFact]
    public async Task Late_root_turn_events_after_error_and_completion_do_not_spawn_orphan_streaming_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-late-turn-events-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        FakeAcpSession? session = null;
        var promptCount = 0;
        fakeFactory.ConfigureNext = s =>
        {
            session = s;
            s.SessionId = "codex-root-1";
            s.Initialized = new AcpInitializeResult { ProtocolVersion = 2 };
            s.PromptHandler = (sess, _, _, _) =>
            {
                promptCount++;
                if (promptCount == 1)
                {
                    sess.Emit(new AcpTextDeltaEvent("assistant", "You've hit your usage limit.", "msg-1") { SessionId = "codex-root-1" });
                    sess.Emit(new AcpSessionNoticeEvent(new AcpSessionNotice
                    {
                        Severity = "error",
                        Title = "Codex encountered a system error.",
                        Code = "systemError",
                    })
                    { SessionId = "codex-root-1" });
                    return Task.FromException<AcpPromptResult>(
                        new AcpRpcException(-32603, "You've hit your usage limit."));
                }

                sess.Emit(new AcpTextDeltaEvent("assistant", "Second turn succeeded.", "msg-2") { SessionId = "codex-root-1" });
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "late-turn-proj");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && session is not null, ct);

            // 1. Trigger a failed turn (usage limit / system error), matching issue #404.
            vm.InputText = "Run batch check";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive, ct);

            var turnsAfterError = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Single(turnsAfterError);
            Assert.False(turnsAfterError[0].IsStreaming);
            Assert.True(turnsAfterError[0].HasSessionErrorNotice);
            Assert.True(turnsAfterError[0].HasError);
            Assert.False(vm.IsLiveTickTimerRunning);

            // 2. Emit late root-session turn-scoped events after the ACP v2 turn already errored and went idle.
            session!.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "late-tc-1",
                Status = "completed",
            })
            { SessionId = "codex-root-1" });
            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "late-tc-stdout",
                StdoutDelta = "trailing stdout",
            })
            { SessionId = "codex-root-1", IsTerminalOutput = true });
            session.Emit(new AcpTextDeltaEvent("assistant", "late zombie text", "late-msg") { SessionId = "codex-root-1" });
            session.Emit(new AcpPlanEvent([new AcpPlanEntry { Content = "Late plan", Status = "in_progress" }]) { SessionId = "codex-root-1" });
            session.Emit(new AcpImageEvent(new AcpImageContent { Base64Data = TinyPngBase64, MimeType = "image/png" }, "late-img")
            { SessionId = "codex-root-1" });
            session.Emit(new AcpCompactionEvent(new AcpCompactionUpdate { Status = "completed", Summary = "Late compact" })
            { SessionId = "codex-root-1" });
            session.Emit(new AcpTitleUpdatedEvent("sync-after-error") { SessionId = "codex-root-1" });

            await WaitUntilAsync(() => string.Equals(item.Title, "sync-after-error", StringComparison.Ordinal), ct);

            var turnsAfterLateErrorEvents = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Single(turnsAfterLateErrorEvents);
            Assert.False(turnsAfterLateErrorEvents[0].IsStreaming);
            Assert.False(vm.IsLiveTickTimerRunning);
            Assert.Equal(AgentGuiState.Ready, vm.State);

            // 3. Normal turn completion followed by late root-session events must also never spawn an orphan turn.
            vm.InputText = "Try again";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive, ct);

            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "late-tc-after-ok",
                Status = "completed",
            })
            { SessionId = "codex-root-1" });
            session.Emit(new AcpTextDeltaEvent("assistant", "late text after ok", "late-msg-2") { SessionId = "codex-root-1" });
            session.Emit(new AcpTitleUpdatedEvent("sync-after-ok") { SessionId = "codex-root-1" });

            await WaitUntilAsync(() => string.Equals(item.Title, "sync-after-ok", StringComparison.Ordinal), ct);

            var turnsAfterSecond = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Equal(2, turnsAfterSecond.Count);
            Assert.All(turnsAfterSecond, t => Assert.False(t.IsStreaming));
            Assert.False(vm.IsLiveTickTimerRunning);
            Assert.Contains("Second turn succeeded.", turnsAfterSecond[1].MarkdownText);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            window.Close();
            vm.Dispose();
            await tabs.ReleaseAsync(item.Id);
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Late_v1_tool_call_completion_after_turn_ends_does_not_spawn_orphan_streaming_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-late-v1-tool-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        FakeAcpSession? session = null;
        fakeFactory.ConfigureNext = s =>
        {
            session = s;
            s.SessionId = "v1-root-1";
            s.PromptHandler = (_, _, _, _) => Task.FromException<AcpPromptResult>(new AcpRpcException(-32603, "Rate limit reached."));
        };

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "late-v1-tool-proj");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("opencode", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && session is not null, ct);

            vm.InputText = "Run check";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive, ct);

            session!.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "late-v1-tc-1",
                Status = "completed",
            })
            { SessionId = "v1-root-1" });
            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "late-v1-stdout",
                StdoutDelta = "late stdout",
            })
            { SessionId = "v1-root-1", IsTerminalOutput = true });
            session.Emit(new AcpTitleUpdatedEvent("v1-sync-done") { SessionId = "v1-root-1" });

            await WaitUntilAsync(() => string.Equals(item.Title, "v1-sync-done", StringComparison.Ordinal), ct);

            var turns = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Single(turns);
            Assert.False(turns[0].IsStreaming);
            Assert.False(vm.IsLiveTickTimerRunning);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            window.Close();
            vm.Dispose();
            await tabs.ReleaseAsync(item.Id);
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Child_session_subagent_updates_after_parent_turn_settles_still_route_without_spawning_root_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-late-child-subagent-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        const string parentSessionId = "thread-parent-1";
        const string childSessionId = "thread-child-1";
        FakeAcpSession? session = null;
        fakeFactory.ConfigureNext = s =>
        {
            session = s;
            s.SessionId = parentSessionId;
            s.Initialized = new AcpInitializeResult { ProtocolVersion = 2 };
            s.PromptHandler = (sess, _, _, _) =>
            {
                sess.Emit(new AcpSubagentUpdatedEvent(new AcpSubagentUpdate
                {
                    ChildSessionId = childSessionId,
                    ParentSessionId = parentSessionId,
                    Title = "Explorer",
                    Description = "explorer",
                    State = "running",
                })
                { SessionId = parentSessionId });
                sess.Emit(new AcpTextDeltaEvent("assistant", "Parent finished.", "p-1") { SessionId = parentSessionId });
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir, "late-child-proj");
        var opener = AppHost.Get<IItemOpener>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && session is not null, ct);

            vm.InputText = "Launch helper";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.Subagents.Count == 1, ct);

            // Emit child-session updates AFTER the parent turn has settled (_currentTurnEpoch == 0).
            session!.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "child-step-late",
                Kind = "read",
                Title = "Read README.md",
                Status = "completed",
            })
            { SessionId = childSessionId });
            session.Emit(new AcpTextDeltaEvent("assistant", "Child late output", "child-msg-late") { SessionId = childSessionId });
            session.Emit(new AcpSubagentUpdatedEvent(new AcpSubagentUpdate
            {
                ChildSessionId = childSessionId,
                ParentSessionId = parentSessionId,
                State = "idle",
                StopReason = "end_turn",
            })
            { SessionId = parentSessionId });

            await WaitUntilAsync(() => vm.Subagents[0].IsDone && vm.Subagents[0].Steps.Any(st => st.ToolCallId == "child-step-late"), ct);

            var rootTurns = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Single(rootTurns);
            Assert.False(rootTurns[0].IsStreaming);
            Assert.False(vm.IsLiveTickTimerRunning);
            Assert.DoesNotContain("Child late output", rootTurns[0].MarkdownText);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            window.Close();
            vm.Dispose();
            await tabs.ReleaseAsync(item.Id);
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Codex_acp_v2_wire_error_followed_by_late_tool_call_update_does_not_leave_gui_running()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-codex-v2-late-wire-").FullName;
        var wire = new CodexV2LateEventWireSession.Server();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new CodexV2LateEventWireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "codex", Path = "/usr/local/bin/codex" });

        var project = AppHost.Get<IProjectService>().AddProject(dir, "codex-v2-late-wire");
        var item = AppHost.Get<IItemOpener>().OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var tabs = AppHost.Get<ITabContentRegistry>();
        var view = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready, ct);
            Assert.Equal("ACP v2", vm.AcpProtocolBadgeText);

            vm.InputText = "Run check";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive, ct);

            // 1. Push trailing ACP v2 notifications over the real pipe after state_update(idle, error) already settled the turn.
            await wire.SendLateTrailingUpdatesAsync();
            await WaitUntilAsync(() => string.Equals(item.Title, "wire-sync-done", StringComparison.Ordinal), ct);

            var turns = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Single(turns);
            Assert.False(turns[0].IsStreaming);
            Assert.True(turns[0].HasSessionErrorNotice);
            Assert.True(turns[0].HasError);
            Assert.Empty(turns[0].ToolCalls);
            Assert.False(vm.IsLiveTickTimerRunning);
            Assert.Equal(AgentGuiState.Ready, vm.State);

            // 2. An unowned ACP v2 turn (state_update running -> output -> state_update idle) must open and settle cleanly.
            await wire.SendUnownedTurnAsync("Autonomous reply.", stopReason: "end_turn", syncTitle: "wire-unowned-ok");
            await WaitUntilAsync(() => string.Equals(item.Title, "wire-unowned-ok", StringComparison.Ordinal), ct);

            var turnsAfterUnowned = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Equal(2, turnsAfterUnowned.Count);
            Assert.Contains("Autonomous reply.", turnsAfterUnowned[1].MarkdownText);
            Assert.False(turnsAfterUnowned[1].IsStreaming);
            Assert.False(vm.IsLiveTickTimerRunning);

            // 3. An unowned ACP v2 turn that fails with state_update(idle, error) must attach the error notice AND stop streaming.
            await wire.SendUnownedTurnAsync("Partial before error.", stopReason: "error", syncTitle: "wire-unowned-err");
            await WaitUntilAsync(() => string.Equals(item.Title, "wire-unowned-err", StringComparison.Ordinal), ct);

            var turnsAfterUnownedError = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Equal(3, turnsAfterUnownedError.Count);
            Assert.Contains("Partial before error.", turnsAfterUnownedError[2].MarkdownText);
            Assert.True(turnsAfterUnownedError[2].HasSessionErrorNotice);
            Assert.False(turnsAfterUnownedError[2].IsStreaming);
            Assert.False(vm.IsLiveTickTimerRunning);
        }
        finally
        {
            factory.CreateOverride = null;
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            await tabs.ReleaseAsync(item.Id);
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15, ct);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), "Condition did not become true before timeout.");
    }

    private sealed class CodexV2LateEventWireSession : IAcpSession
    {
        private readonly AcpSessionRuntime _runtime;

        public CodexV2LateEventWireSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks, Server server)
        {
            var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
            var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
            var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
            var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);
            server.Attach(clientToAgentServer, agentToClientServer);
            _runtime = new AcpSessionRuntime(
                agentToClientClient,
                clientToAgentClient,
                new AcpSessionRuntimeOptions
                {
                    Dialect = new AcpDialectRegistry().Resolve(plan.DialectId),
                    PermissionStrategy = plan.PermissionStrategy,
                    OnPermissionRequest = callbacks.OnPermissionRequest,
                    OnQuestionRequest = callbacks.OnQuestionRequest,
                    OnFormElicitationRequest = callbacks.OnFormElicitationRequest,
                    OnUrlElicitationRequest = callbacks.OnUrlElicitationRequest,
                });
            _runtime.EventReceived += evt => EventReceived?.Invoke(evt);
        }

        public event Action<AcpRuntimeEvent>? EventReceived;
        public bool IsConnected => !_runtime.IsClosed;
        public string? SessionId => _runtime.SessionId;
        public AcpInitializeResult? Initialized => _runtime.Initialized;
        public AcpSessionModeState? Modes => _runtime.Modes;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime.ConfigOptions;
        public AcpSessionModelState? Models => _runtime.Models;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime.AvailableCommands;
        public IAcpDialect Dialect => _runtime.Dialect;
        public string SourceLabel => "codex-v2-late-wire";
        public string GetStderrSnapshot() => "";

        public Task<AcpSessionStartResult> StartAsync(
            string workingDirectory,
            IReadOnlyList<string>? additionalDirectories = null,
            string? resumeSessionId = null,
            CancellationToken cancellationToken = default) =>
            _runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken);

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            CancellationToken cancellationToken = default) =>
            _runtime.PromptAsync(text, attachments, cancellationToken);

        public Task CancelAsync() => _runtime.CancelAsync();
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => _runtime.SetModeAsync(modeId, cancellationToken);
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => _runtime.SetModelAsync(modelId, cancellationToken);
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => _runtime.SetConfigOptionAsync(configId, value, cancellationToken);
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => _runtime.SetBooleanConfigOptionAsync(configId, value, cancellationToken);
        public async ValueTask DisposeAsync() => await _runtime.DisposeAsync();

        public sealed class Server : IAsyncDisposable
        {
            private const string WireSessionId = "codex-v2-wire-session";
            private readonly SemaphoreSlim _writeGate = new(1, 1);
            private AnonymousPipeServerStream? _input;
            private AnonymousPipeServerStream? _output;
            private StreamWriter? _writer;
            private Task? _task;

            public void Attach(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                _input = input;
                _output = output;
                _task = Task.Run(() => RunAsync(input, output));
            }

            public async Task SendLateTrailingUpdatesAsync()
            {
                await SendSessionUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "codex-late-call",
                    ["status"] = "completed",
                }).ConfigureAwait(false);
                await SendSessionUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "terminal_update",
                    ["terminalId"] = "codex-late-term",
                    ["exitStatus"] = new JsonObject { ["exitCode"] = 0 },
                }).ConfigureAwait(false);
                await SendSessionUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "session_info_update",
                    ["title"] = "wire-sync-done",
                }).ConfigureAwait(false);
            }

            public async Task SendUnownedTurnAsync(string text, string stopReason, string syncTitle)
            {
                await SendSessionUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "state_update",
                    ["state"] = "running",
                }).ConfigureAwait(false);
                await SendSessionUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["messageId"] = $"auto-{syncTitle}",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = text,
                    },
                }).ConfigureAwait(false);

                var idleUpdate = new JsonObject
                {
                    ["sessionUpdate"] = "state_update",
                    ["state"] = "idle",
                    ["stopReason"] = stopReason,
                };
                if (stopReason == "error")
                {
                    idleUpdate["error"] = new JsonObject
                    {
                        ["code"] = -32603,
                        ["message"] = "Unowned turn failed.",
                    };
                }
                await SendSessionUpdateAsync(idleUpdate).ConfigureAwait(false);
                await SendSessionUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "session_info_update",
                    ["title"] = syncTitle,
                }).ConfigureAwait(false);
            }

            private Task SendSessionUpdateAsync(JsonObject update) =>
                SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = WireSessionId,
                        ["update"] = update,
                    },
                });

            private async Task SendAsync(JsonObject payload)
            {
                await _writeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_writer is not null)
                    {
                        await _writer.WriteLineAsync(payload.ToJsonString()).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _writeGate.Release();
                }
            }

            private async Task RunAsync(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                try
                {
                    using var reader = new StreamReader(input, Encoding.UTF8);
                    await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true };
                    _writer = writer;
                    while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("method", out var methodEl) || methodEl.GetString() is not { } method) continue;
                        if (!root.TryGetProperty("id", out var idEl)) continue;
                        var id = idEl.GetInt32();

                        if (method == "initialize")
                        {
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject
                                {
                                    ["protocolVersion"] = 2,
                                    ["info"] = new JsonObject { ["name"] = "codex-acp", ["version"] = "1.0" },
                                    ["capabilities"] = new JsonObject(),
                                },
                            }).ConfigureAwait(false);
                        }
                        else if (method == "session/new")
                        {
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject
                                {
                                    ["sessionId"] = WireSessionId,
                                },
                            }).ConfigureAwait(false);
                        }
                        else if (method == "session/prompt")
                        {
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject { ["messageId"] = "prompt-msg-1" },
                            }).ConfigureAwait(false);

                            await SendSessionUpdateAsync(new JsonObject
                            {
                                ["sessionUpdate"] = "state_update",
                                ["state"] = "running",
                            }).ConfigureAwait(false);

                            await SendSessionUpdateAsync(new JsonObject
                            {
                                ["sessionUpdate"] = "agent_message_chunk",
                                ["messageId"] = "assistant-msg-1",
                                ["content"] = new JsonObject
                                {
                                    ["type"] = "text",
                                    ["text"] = "You've hit your usage limit.",
                                },
                            }).ConfigureAwait(false);

                            await SendSessionUpdateAsync(new JsonObject
                            {
                                ["sessionUpdate"] = "session_info_update",
                                ["_meta"] = new JsonObject
                                {
                                    ["codex"] = new JsonObject
                                    {
                                        ["threadStatus"] = "systemError",
                                    },
                                },
                            }).ConfigureAwait(false);

                            await SendSessionUpdateAsync(new JsonObject
                            {
                                ["sessionUpdate"] = "state_update",
                                ["state"] = "idle",
                                ["stopReason"] = "error",
                                ["error"] = new JsonObject
                                {
                                    ["code"] = -32603,
                                    ["message"] = "You've hit your usage limit.",
                                },
                            }).ConfigureAwait(false);
                        }
                        else
                        {
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                            }).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
                finally
                {
                    _writer = null;
                }
            }

            public async ValueTask DisposeAsync()
            {
                try { _input?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                try { _output?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                if (_task is not null)
                {
                    try { await _task.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
                }
            }
        }
    }
}
