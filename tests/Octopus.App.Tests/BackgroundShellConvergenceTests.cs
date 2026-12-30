using System.Text.Json;
using AwAUI;
using AwAUI.UI;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BackgroundShellConvergenceTests
{
    [Fact]
    public void Qoder_quiet_timeout_only_settles_unowned_continuations_after_tools_finish()
    {
        var clock = new FakeClock();
        var state = new AwAgentGuiTabState { AgentId = "qoder", AgentName = "Qoder" };
        using var bridge = new AwAgentTurnBridge(state, timeProvider: clock);
        bridge.BeginSession(protocolVersion: 1);
        var epoch = bridge.BeginUserTurn("Start");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Started", null));
        bridge.FlushPendingEvents();
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "read", Title = "Read", Status = "pending" }));
        bridge.FlushPendingEvents();
        var continuation = state.Messages[^1];
        clock.Advance(TimeSpan.FromSeconds(70));
        Assert.True(continuation.IsStreaming);
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "read", Status = "completed" }));
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Result", null));
        bridge.FlushPendingEvents();
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.True(continuation.IsStreaming);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(continuation.IsStreaming);
        Assert.Equal("Result", continuation.MarkdownText);

        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Late result", null));
        bridge.FlushPendingEvents();
        var late = state.Messages[^1];
        Assert.NotSame(continuation, late);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(late.IsStreaming);
        Assert.Equal("Late result", late.MarkdownText);

        var next = bridge.BeginUserTurn("Long running");
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(state.Messages[^1].IsStreaming);
        bridge.EndUserTurn(next, new AcpPromptResult { StopReason = "end_turn" });
    }

    [Fact]
    public void TaskStop_converges_running_background_shell_to_stopped_and_clears_spinner()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state);

        var view = new AwActivityTrayView { State = state.ActivityTray };
        using var mounted = session.MountNode(view, new Size(760, 240));

        var epoch = bridge.BeginUserTurn("start pnpm dev");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-bg-1",
            Name = "Bash",
            Kind = "execute",
            Status = "in_progress",
            Command = "pnpm dev",
            IsBackground = true,
        }));
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-bg-1",
            Name = "Bash",
            Kind = "execute",
            Status = "completed",
            IsBackground = true,
            BackgroundTaskId = "bg-1",
            Stdout = "Command running in background with ID: bg-1.",
        })
        {
            IsToolCallUpdate = true,
        });
        bridge.FlushPendingEvents();
        session.PumpFrames(2);

        // Single row (no duplicate created when BackgroundTaskId arrives on tool_call_update), actively running.
        var shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.True(shell.IsRunning);
        Assert.Equal("bg-1", shell.TaskId);
        Assert.True(state.ActivityTray.HasRunning);
        Assert.True(state.ActivityTray.HasBackgroundWork);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "activity-tray-spinner"));

        // TaskStop converges the running shell to stopped.
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-stop-1",
            Name = "TaskStop",
            WorkflowAction = "background_stop",
            BackgroundTaskId = "bg-1",
            Status = "completed",
            Stdout = "Task bg-1 stopped.",
        }));
        bridge.FlushPendingEvents();
        session.PumpFrames(2);

        shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.False(shell.IsRunning);
        Assert.True(shell.IsStopped);
        Assert.False(shell.IsFailed);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashStopped), shell.StatusText);
        Assert.False(state.ActivityTray.HasRunning);
        Assert.False(state.ActivityTray.HasBackgroundWork);
        Assert.True(state.ActivityTray.IsMuted);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "activity-tray-spinner"));

        bridge.EndUserTurn(epoch);
    }

    [Fact]
    public void KillShell_falls_back_to_single_untagged_running_shell_without_stopping_mismatched_tagged_shell()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state);

        bridge.BeginUserTurn("start server");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-untagged",
            Name = "Bash",
            Kind = "execute",
            Status = "in_progress",
            Command = "pnpm dev",
            IsBackground = true,
        }));
        bridge.FlushPendingEvents();

        Assert.True(Assert.Single(state.ActivityTray.BackgroundShells).IsRunning);

        // KillShell reports a shell_id even though launch only had ToolCallId: unambiguous single untagged shell converges.
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-kill-1",
            Name = "KillShell",
            WorkflowAction = "background_stop",
            BackgroundTaskId = "shell_42",
            Status = "completed",
        }));
        bridge.FlushPendingEvents();

        var first = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.False(first.IsRunning);
        Assert.True(first.IsStopped);
        Assert.Equal("shell_42", first.TaskId);

        // Launch a tagged shell ("bg-keep") and emit KillShell targeting a different id ("bg-other"): must NOT stop bg-keep.
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-keep",
            Name = "Bash",
            Kind = "execute",
            Status = "in_progress",
            Command = "npm run watch",
            IsBackground = true,
            BackgroundTaskId = "bg-keep",
        }));
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-kill-other",
            Name = "KillShell",
            WorkflowAction = "background_stop",
            BackgroundTaskId = "bg-other",
            Status = "completed",
        }));
        bridge.FlushPendingEvents();

        var kept = Assert.Single(state.ActivityTray.BackgroundShells, s => s.TaskId == "bg-keep");
        Assert.True(kept.IsRunning);
    }

    [Fact]
    public void Output_file_tail_containing_killed_converges_shell_and_clears_spinner()
    {
        using var session = AwTestApp.Fresh();
        var clock = new FakeClock();
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state, timeProvider: clock);

        var outputFile = Path.Combine(session.Paths.Root, "qoder-bg-1.output");
        File.WriteAllText(outputFile, "VITE v6.0.0 ready in 250 ms\nLocal: http://localhost:5173/\n");

        var view = new AwActivityTrayView { State = state.ActivityTray };
        using var mounted = session.MountNode(view, new Size(760, 240));

        bridge.BeginUserTurn("pnpm dev");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-dev",
            Name = "Bash",
            Kind = "execute",
            Status = "completed",
            Command = "pnpm dev",
            IsBackground = true,
            BackgroundTaskId = "qoder-1",
            OutputFilePath = outputFile,
            Stdout = $"Command running in background with ID: qoder-1. Output is being written to: {outputFile}",
        }));
        bridge.FlushPendingEvents();
        session.PumpFrames(2);

        var shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.True(shell.IsRunning);
        Assert.Equal(5173, shell.Port);
        Assert.True(bridge.BackgroundShells.IsPollerRunning);
        Assert.True(state.ActivityTray.HasRunning);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "activity-tray-spinner"));

        // External kill writes [killed] to the output file; next poll converges shell and stops spinner & poller.
        File.AppendAllText(outputFile, "[killed]\n");
        clock.Advance(AwBackgroundShellTracker.DefaultPollInterval);
        session.PumpFrames(2);

        shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.False(shell.IsRunning);
        Assert.True(shell.IsStopped);
        Assert.False(shell.IsFailed);
        Assert.Null(shell.Port);
        Assert.False(state.ActivityTray.HasRunning);
        Assert.False(state.ActivityTray.HasBackgroundWork);
        Assert.False(bridge.BackgroundShells.IsPollerRunning);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "activity-tray-spinner"));
    }

    [Theory]
    [InlineData("Server listening on :3000\n[killed]", "stopped", false)]
    [InlineData("Server listening on :3000[killed]", "stopped", false)]
    [InlineData("Shutting down\n[terminated]", "stopped", false)]
    [InlineData("Done\n[exited with code 0]", "completed", false)]
    [InlineData("Crash\n[exited with code 137]", "failed", true)]
    [InlineData("<status>killed</status>\n<output>bye</output>", "stopped", false)]
    public void Termination_markers_in_TaskOutput_converge_background_shell(
        string outputText,
        string expectedStatus,
        bool expectedFailed)
    {
        using var session = AwTestApp.Fresh();
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state);

        bridge.BeginUserTurn("check output");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-bg",
            Name = "Bash",
            Kind = "execute",
            Status = "in_progress",
            Command = "pnpm dev",
            IsBackground = true,
            BackgroundTaskId = "bg-marker",
        }));
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-out",
            Name = "TaskOutput",
            WorkflowAction = "background_output",
            BackgroundTaskId = "bg-marker",
            Status = "completed",
            Stdout = outputText,
        }));
        bridge.FlushPendingEvents();

        var shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.False(shell.IsRunning);
        Assert.Equal(expectedStatus, shell.Status);
        Assert.Equal(expectedFailed, shell.IsFailed);
        Assert.False(state.ActivityTray.HasRunning);
    }

    [Fact]
    public void Reading_output_file_ending_with_killed_converges_background_shell()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state);

        var outputPath = @"C:\Users\dev\AppData\Local\Temp\tasks\bg-read.output";
        bridge.BeginUserTurn("inspect output file");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-bg-read",
            Name = "Bash",
            Kind = "execute",
            Status = "completed",
            Command = "pnpm dev",
            IsBackground = true,
            BackgroundTaskId = "bg-read",
            OutputFilePath = outputPath,
        }));
        bridge.FlushPendingEvents();
        Assert.True(Assert.Single(state.ActivityTray.BackgroundShells).IsRunning);

        using var rawInDoc = JsonDocument.Parse($$"""{"file_path":"C:\\Users\\dev\\AppData\\Local\\Temp\\tasks\\bg-read.output"}""");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-read-file",
            Name = "Read",
            Kind = "read",
            Status = "completed",
            RawInput = rawInDoc.RootElement.Clone(),
            Stdout = "Local: http://localhost:5173/\n[killed]\n",
        }));
        bridge.FlushPendingEvents();

        var shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.False(shell.IsRunning);
        Assert.True(shell.IsStopped);
        Assert.False(state.ActivityTray.HasRunning);
    }

    [Fact]
    public void Turn_end_converges_unverified_and_dead_pid_shells_while_keeping_alive_pid_dev_server_running()
    {
        using var session = AwTestApp.Fresh();
        var clock = new FakeClock();
        var alivePids = new HashSet<int> { 2002 };
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(
            state,
            timeProvider: clock,
            isProcessAlive: pid => alivePids.Contains(pid));

        var epoch = bridge.BeginUserTurn("launch background shells");

        // 1. Unverified shell (no PID, no output file) -> should settle to "ended" on turn end.
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-unverified",
            Name = "Bash",
            Kind = "execute",
            Status = "in_progress",
            Command = "echo bg",
            IsBackground = true,
            BackgroundTaskId = "bg-unverified",
        }));

        // 2. Dead PID shell -> should converge to "stopped" on turn end.
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-dead",
            Name = "Bash",
            Kind = "execute",
            Status = "completed",
            Command = "pnpm build:watch",
            IsBackground = true,
            BackgroundTaskId = "bg-dead",
            BackgroundPid = 1001,
        }));

        // 3. Alive PID dev server -> MUST stay running across turn end!
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-alive",
            Name = "Bash",
            Kind = "execute",
            Status = "completed",
            Command = "pnpm dev",
            IsBackground = true,
            BackgroundTaskId = "bg-alive",
            BackgroundPid = 2002,
        }));
        bridge.FlushPendingEvents();

        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        var unverified = Assert.Single(state.ActivityTray.BackgroundShells, s => s.TaskId == "bg-unverified");
        var dead = Assert.Single(state.ActivityTray.BackgroundShells, s => s.TaskId == "bg-dead");
        var alive = Assert.Single(state.ActivityTray.BackgroundShells, s => s.TaskId == "bg-alive");

        Assert.False(unverified.IsRunning);
        Assert.True(unverified.IsStatusUnknown);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashTurnEnded), unverified.StatusText);

        Assert.False(dead.IsRunning);
        Assert.True(dead.IsStopped);

        Assert.True(alive.IsRunning);
        Assert.True(state.ActivityTray.HasRunning);
        Assert.True(bridge.BackgroundShells.IsPollerRunning);

        // Even after a long time, the alive PID dev server stays running.
        clock.Advance(TimeSpan.FromMinutes(5));
        alive = Assert.Single(state.ActivityTray.BackgroundShells, s => s.TaskId == "bg-alive");
        Assert.True(alive.IsRunning);

        // Once the dev server process actually exits, the poller converges it to stopped and shuts down the poller.
        alivePids.Remove(2002);
        clock.Advance(AwBackgroundShellTracker.DefaultPollInterval);

        alive = Assert.Single(state.ActivityTray.BackgroundShells, s => s.TaskId == "bg-alive");
        Assert.False(alive.IsRunning);
        Assert.True(alive.IsStopped);
        Assert.False(state.ActivityTray.HasRunning);
        Assert.False(bridge.BackgroundShells.IsPollerRunning);
    }

    [Fact]
    public void Turn_end_keeps_active_output_file_running_until_stale_and_resumes_on_later_live_TaskOutput()
    {
        using var session = AwTestApp.Fresh();
        var clock = new FakeClock();
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state, timeProvider: clock);

        var outputFile = Path.Combine(session.Paths.Root, "active-dev.output");
        File.WriteAllText(outputFile, "Starting server...\n");

        var epoch = bridge.BeginUserTurn("run dev server");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-active-file",
            Name = "Bash",
            Kind = "execute",
            Status = "completed",
            Command = "pnpm dev",
            IsBackground = true,
            BackgroundTaskId = "bg-file",
            OutputFilePath = outputFile,
        }));
        bridge.FlushPendingEvents();

        // Turn ends right after output was written -> active output keeps shell running.
        clock.Advance(TimeSpan.FromSeconds(1));
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        var shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.True(shell.IsRunning);

        // New output keeps extending the active window.
        clock.Advance(TimeSpan.FromSeconds(10));
        File.AppendAllText(outputFile, "Compiled successfully in 120ms\n");
        clock.Advance(AwBackgroundShellTracker.DefaultPollInterval);
        Assert.True(Assert.Single(state.ActivityTray.BackgroundShells).IsRunning);

        // After going silent past DefaultActiveOutputWindow with no PID and no active turn, settles to "ended".
        clock.Advance(AwBackgroundShellTracker.DefaultActiveOutputWindow + AwBackgroundShellTracker.DefaultPollInterval);
        shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.False(shell.IsRunning);
        Assert.True(shell.IsStatusUnknown);
        Assert.False(state.ActivityTray.HasRunning);
        Assert.False(bridge.BackgroundShells.IsPollerRunning);

        // In a later turn, live TaskOutput resumes tracking cleanly.
        var epoch2 = bridge.BeginUserTurn("check server");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-check",
            Name = "TaskOutput",
            WorkflowAction = "background_output",
            BackgroundTaskId = "bg-file",
            Status = "completed",
            Stdout = "GET /health 200 OK\n",
        }));
        bridge.FlushPendingEvents();

        shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.True(shell.IsRunning);
        Assert.True(state.ActivityTray.HasRunning);

        bridge.EndUserTurn(epoch2);
    }

    [Fact]
    public void Late_TaskStop_after_turn_end_converges_running_shell_without_creating_orphan_message()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state, isProcessAlive: static _ => true);

        var epoch = bridge.BeginUserTurn("start server");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-late",
            Name = "Bash",
            Kind = "execute",
            Status = "completed",
            Command = "pnpm dev",
            IsBackground = true,
            BackgroundTaskId = "bg-late",
            BackgroundPid = 3003,
        }));
        bridge.FlushPendingEvents();
        bridge.EndUserTurn(epoch);

        Assert.True(Assert.Single(state.ActivityTray.BackgroundShells).IsRunning);
        var messageCountAfterTurn = state.Messages.Count;

        // A late TaskStop arrives outside an active turn: must still converge the shell without adding a timeline bubble.
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-late-stop",
            Name = "TaskStop",
            WorkflowAction = "background_stop",
            BackgroundTaskId = "bg-late",
            Status = "completed",
        }));
        bridge.FlushPendingEvents();

        var shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.False(shell.IsRunning);
        Assert.True(shell.IsStopped);
        Assert.False(state.ActivityTray.HasRunning);
        Assert.Equal(messageCountAfterTurn, state.Messages.Count);
    }

    [Fact]
    public void Session_close_and_dismiss_clean_up_background_shells_and_poller()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateTabState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state, isProcessAlive: static _ => true);

        bridge.BeginUserTurn("start server");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-close",
            Name = "Bash",
            Kind = "execute",
            Status = "completed",
            Command = "pnpm dev",
            IsBackground = true,
            BackgroundTaskId = "bg-close",
            BackgroundPid = 4004,
        }));
        bridge.FlushPendingEvents();
        Assert.True(bridge.BackgroundShells.IsPollerRunning);

        bridge.EnqueueEvent(new AcpClosedEvent(new IOException("transport closed")));
        bridge.FlushPendingEvents();

        var shell = Assert.Single(state.ActivityTray.BackgroundShells);
        Assert.False(shell.IsRunning);
        Assert.True(shell.IsStopped);
        Assert.Equal("session_ended", shell.Status);
        Assert.False(bridge.BackgroundShells.IsPollerRunning);

        Assert.True(bridge.DismissBackgroundShell(shell.Id));
        Assert.Empty(state.ActivityTray.BackgroundShells);
        Assert.False(state.ActivityTray.HasBackgroundShells);
    }

    private static AwAgentGuiTabState CreateTabState(string cwd) => new()
    {
        AgentId = "qoder-cn",
        AgentName = "Qoder CLI CN",
        WorkingDirectory = cwd,
    };

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class FakeClock : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, _now + dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            var target = _now + delta;
            while (true)
            {
                FakeTimer? next = null;
                foreach (var timer in _timers)
                {
                    if (!timer.IsDisposed && timer.Due <= target && (next is null || timer.Due < next.Due))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    break;
                }

                _now = next.Due;
                next.Fire();
            }

            _now = target;
        }

        private sealed class FakeTimer(
            FakeClock clock,
            TimerCallback callback,
            object? state,
            DateTimeOffset due,
            TimeSpan period) : ITimer
        {
            public DateTimeOffset Due { get; private set; } = due;

            public bool IsDisposed { get; private set; }

            public void Fire()
            {
                if (IsDisposed)
                {
                    return;
                }

                if (period > TimeSpan.Zero && period != Timeout.InfiniteTimeSpan)
                {
                    Due += period;
                }
                else
                {
                    IsDisposed = true;
                    clock._timers.Remove(this);
                }

                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan nextPeriod) => false;

            public void Dispose()
            {
                IsDisposed = true;
                clock._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
