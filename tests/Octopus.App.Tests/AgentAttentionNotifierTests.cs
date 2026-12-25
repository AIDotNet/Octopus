using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentAttentionNotifierTests
{
    [Fact]
    public async Task Opening_and_closing_historical_acp_session_does_not_notify_completion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        HostDispatcher.Configure(null);

        var projects = new ProjectService(new JsonProjectStore(session.Paths), new PathComparer(!OperatingSystem.IsLinux()), session.Settings);
        var project = projects.AddProject(session.Paths.Root, "Demo");
        var otherItem = new ProjectItem { Id = "other-tab", Kind = ProjectItemKind.Terminal, Title = "Shell" };
        var historyItem = new ProjectItem
        {
            Id = "hist-session-1",
            Kind = ProjectItemKind.Agent,
            Title = "Past Chat",
            AgentId = "claude",
            Surface = AgentSurface.Gui,
            AcpSessionId = "past-sess-42",
        };
        projects.AddItem(project, otherItem, activate: true);
        projects.AddItem(project, historyItem, activate: false);

        using var activity = new ItemActivityService(projects, new AgentCatalog(session.Paths));
        using var toasts = new AwToastService();
        using var notifier = new AwAgentAttentionNotifier(
            toasts: toasts,
            activity: activity,
            projects: projects,
            settings: session.Settings,
            platformServices: session.PlatformServices,
            isWindowFocused: static () => false);
        notifier.Start();

        var transport = new StubAcpTransport
        {
            OnStart = (_, emit) =>
            {
                // Many ACP backends emit an initial idle state and replayed historical turns during session/load.
                emit(new AcpUserMessageEvent("Earlier question", "hist-u1") { IsReplay = true });
                emit(new AcpTextDeltaEvent("message", "Earlier answer", "hist-m1") { IsReplay = true });
                emit(new AcpSessionStateEvent("idle", null));
                emit(new AcpAsyncTaskEvent("turn-old", "Old turn", null, "completed", null) { TaskType = "turn" });
            },
        };

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };
        var controller = new AwAcpSessionController(
            state,
            transport,
            itemId: historyItem.Id,
            activityService: activity)
        {
            ConfiguredResumeSessionId = "past-sess-42",
        };

        // Open and load the historical session.
        await controller.StartAsync(resumeSessionId: "past-sess-42", cancellationToken: ct);
        Assert.Equal(ItemActivity.Idle, activity.Of(historyItem.Id));
        Assert.Empty(toasts.Items);

        // Close the historical session (including if the backend emits idle on close/cancel).
        transport.OnCancel = emit => emit(new AcpSessionStateEvent("idle", "cancelled"));
        await controller.DisposeAsync();
        Assert.Equal(ItemActivity.Idle, activity.Of(historyItem.Id));
        Assert.Empty(toasts.Items);
        Assert.Equal(0, transport.CancelCount);
    }

    [Fact]
    public async Task Closing_working_session_via_ReportExit_or_clean_disconnect_does_not_notify_completion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        HostDispatcher.Configure(null);

        var projects = new ProjectService(new JsonProjectStore(session.Paths), new PathComparer(!OperatingSystem.IsLinux()), session.Settings);
        var project = projects.AddProject(session.Paths.Root, "Demo");
        var item = new ProjectItem
        {
            Id = "agent-exit-1",
            Kind = ProjectItemKind.Agent,
            Title = "Working Session",
            AgentId = "claude",
            Surface = AgentSurface.Gui,
        };
        projects.AddItem(project, item, activate: false);

        using var activity = new ItemActivityService(projects, new AgentCatalog(session.Paths));
        using var toasts = new AwToastService();
        using var notifier = new AwAgentAttentionNotifier(
            toasts: toasts,
            activity: activity,
            projects: projects,
            settings: session.Settings,
            platformServices: session.PlatformServices,
            isWindowFocused: static () => false);
        notifier.Start();

        // Simulate a working session whose process exits or tab closes.
        activity.ReportStatus(item.Id, ItemActivity.Working);
        Assert.Equal(ItemActivity.Working, activity.Of(item.Id));

        activity.ReportExit(item.Id);
        Assert.Equal(ItemActivity.Idle, activity.Of(item.Id));
        Assert.Empty(toasts.Items);

        // Also verify clean ACP disconnect while a turn is running does not trigger completion.
        var transport = new StubAcpTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            itemId: item.Id,
            activityService: activity);
        await controller.StartAsync(cancellationToken: ct);

        transport.Emit(new AcpSessionStateEvent("running", null));
        Assert.Equal(ItemActivity.Working, activity.Of(item.Id));

        transport.Emit(new AcpClosedEvent(new IOException(string.Empty)));
        Assert.Equal(ItemActivity.Idle, activity.Of(item.Id));
        Assert.Empty(toasts.Items);
    }

    [Fact]
    public async Task Real_completed_turn_still_notifies_completion_when_offscreen_and_clears_when_viewed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        HostDispatcher.Configure(null);

        var projects = new ProjectService(new JsonProjectStore(session.Paths), new PathComparer(!OperatingSystem.IsLinux()), session.Settings);
        var project = projects.AddProject(session.Paths.Root, "Demo");
        var activeTab = new ProjectItem { Id = "active-tab", Kind = ProjectItemKind.Terminal, Title = "Shell" };
        var bgAgent = new ProjectItem
        {
            Id = "agent-done-1",
            Kind = ProjectItemKind.Agent,
            Title = "Background Task",
            AgentId = "claude",
            Surface = AgentSurface.Gui,
        };
        projects.AddItem(project, activeTab, activate: true);
        projects.AddItem(project, bgAgent, activate: false);

        using var activity = new ItemActivityService(projects, new AgentCatalog(session.Paths));
        using var toasts = new AwToastService();
        using var notifier = new AwAgentAttentionNotifier(
            toasts: toasts,
            activity: activity,
            projects: projects,
            settings: session.Settings,
            platformServices: session.PlatformServices,
            isWindowFocused: static () => true);
        notifier.Start();

        var transport = new StubAcpTransport
        {
            OnPrompt = emit =>
            {
                emit(new AcpTextDeltaEvent("message", "Finished work.", "done-m1"));
                return new AcpPromptResult { StopReason = "end_turn" };
            },
        };
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            itemId: bgAgent.Id,
            activityService: activity);

        await controller.StartAsync(cancellationToken: ct);
        Assert.Empty(toasts.Items);

        await controller.SendPromptAsync("Do the task", cancellationToken: ct);

        Assert.Equal(ItemActivity.Done, activity.Of(bgAgent.Id));
        var toast = Assert.Single(toasts.Items);
        Assert.Equal(AwToastSeverity.Success, toast.Severity);
        Assert.Contains("Background Task", toast.Message, StringComparison.Ordinal);

        // Viewing the completed tab clears both the Done activity state and the completion toast.
        projects.ActivateItem(bgAgent.Id);
        Assert.Equal(ItemActivity.Idle, activity.Of(bgAgent.Id));
        Assert.Empty(toasts.Items);
    }

    [Fact]
    public async Task Turn_that_leaves_a_background_task_running_notifies_once_the_follow_up_turn_ends()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new BackgroundFixture(AgentSurface.Gui);
        var transport = PromptThatSpawnsTask();
        await using var controller = fixture.CreateController(transport);
        await controller.StartAsync(cancellationToken: ct);

        await controller.SendPromptAsync("Run the tests in the background", cancellationToken: ct);
        Assert.Equal(ItemActivity.Done, fixture.Activity.Of(BackgroundFixture.ItemId));
        Assert.True(fixture.Activity.HasBackgroundWork(BackgroundFixture.ItemId));
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(fixture.Toasts.Items);

        // The task ends and the agent answers its result with a turn of its own.
        transport.Emit(new AcpAsyncTaskEvent("bash-1", null, null, "completed", "All green"));
        transport.Emit(new AcpAsyncTaskEvent("turn-1", "Claude is working", null, "running", null) { TaskType = "turn" });
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(fixture.Toasts.Items);

        transport.Emit(new AcpAsyncTaskEvent("turn-1", null, null, "completed", null) { TaskType = "turn" });
        Assert.Single(fixture.Toasts.Items);

        fixture.Toasts.Dismiss(fixture.Toasts.Items[0].Id);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(fixture.Toasts.Items);
    }

    [Fact]
    public async Task Background_task_that_ends_without_a_follow_up_turn_releases_the_held_completion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new BackgroundFixture(AgentSurface.Gui);
        var transport = PromptThatSpawnsTask();
        await using var controller = fixture.CreateController(transport);
        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("Run the tests in the background", cancellationToken: ct);

        transport.Emit(new AcpAsyncTaskEvent("bash-1", null, null, "completed", "All green"));
        Assert.Empty(fixture.Toasts.Items);

        fixture.Clock.Advance(AwAgentAttentionNotifier.BackgroundFollowUpGrace);
        Assert.Equal(AwToastSeverity.Success, Assert.Single(fixture.Toasts.Items).Severity);
    }

    [Fact]
    public async Task Background_task_lost_with_its_process_does_not_notify_completion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new BackgroundFixture(AgentSurface.Gui);
        var transport = PromptThatSpawnsTask();
        await using var controller = fixture.CreateController(transport);
        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("Run the tests in the background", cancellationToken: ct);

        transport.Emit(new AcpClosedEvent(new IOException(string.Empty)));

        Assert.False(controller.State.ActivityTray.HasBackgroundWork);
        Assert.False(fixture.Activity.HasBackgroundWork(BackgroundFixture.ItemId));
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(fixture.Toasts.Items);
    }

    [Fact]
    public void Other_collab_sessions_do_not_count_as_background_work_of_this_session()
    {
        var tray = new AwActivityTrayState();
        tray.CollabSessions.Add(new AwCollabActivityItem("peer", "Peer", "codex", "running", IsRunning: true));
        tray.NotifyDerivedChanged();

        Assert.True(tray.HasRunning);
        Assert.False(tray.HasBackgroundWork);
    }

    [Theory]
    [InlineData("shell")]
    [InlineData("monitor")]
    [InlineData("subagent")]
    public void Terminal_stop_with_running_background_task_notifies_only_after_the_last_stop(string type)
    {
        using var fixture = new BackgroundFixture(AgentSurface.Terminal);
        fixture.Signal("prompt-submit", "{}");
        fixture.Activity.ReportTitle(BackgroundFixture.ItemId, "\u2810 Run tests");
        fixture.Signal("stop", $$"""{"hook_event_name":"Stop","background_tasks":[{"id":"b1","type":"{{type}}","status":"running"}]}""");
        fixture.Activity.ReportTitle(BackgroundFixture.ItemId, "\u2733 Run tests");

        Assert.Equal(ItemActivity.Done, fixture.Activity.Of(BackgroundFixture.ItemId));
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(fixture.Toasts.Items);

        fixture.Signal("prompt-submit", "{}");
        fixture.Signal("stop", """{"hook_event_name":"Stop","background_tasks":[]}""");
        Assert.Single(fixture.Toasts.Items);
    }

    [Fact]
    public void Platform_system_notification_service_sends_and_activates_when_unfocused()
    {
        using var session = AwTestApp.Fresh();
        HostDispatcher.Configure(null);

        var projects = new ProjectService(new JsonProjectStore(session.Paths), new PathComparer(!OperatingSystem.IsLinux()), session.Settings);
        var project = projects.AddProject(session.Paths.Root, "Demo");
        var item = new ProjectItem
        {
            Id = "agent-sys-1",
            Kind = ProjectItemKind.Agent,
            Title = "Build Fix",
            AgentId = "claude",
            Surface = AgentSurface.Gui,
        };
        projects.AddItem(project, item, activate: true);

        using var activity = new ItemActivityService(projects, new AgentCatalog(session.Paths));
        using var toasts = new AwToastService();
        var sysNotif = new RecordingSystemNotificationService();
        var navigated = new List<(string ProjectId, string ItemId)>();
        var broughtToFront = 0;

        using var notifier = new AwAgentAttentionNotifier(
            toasts: toasts,
            activity: activity,
            projects: projects,
            settings: session.Settings,
            platformServices: session.PlatformServices,
            systemNotifications: sysNotif,
            isWindowFocused: static () => false,
            onNavigateToItem: (pid, iid) => navigated.Add((pid, iid)),
            onBringWindowToFront: () => broughtToFront++,
            dispatchUi: static action => action());
        notifier.Start();

        Assert.Equal(1, sysNotif.InitializeCount);

        activity.ReportStatus(item.Id, ItemActivity.Working);
        activity.ReportStatus(item.Id, ItemActivity.Waiting);
        Assert.Single(sysNotif.Sent);
        Assert.Equal("Demo", sysNotif.Sent[0].Title);
        Assert.Equal($"item\n{project.Id}\n{item.Id}", sysNotif.Sent[0].ActionId);

        activity.ReportStatus(item.Id, ItemActivity.Working);
        activity.ReportStatus(item.Id, ItemActivity.Idle);
        Assert.Equal(2, sysNotif.Sent.Count);

        sysNotif.SimulateActivate(sysNotif.Sent[1].ActionId);
        Assert.Single(navigated);
        Assert.Equal((project.Id, item.Id), navigated[0]);
        Assert.Equal(1, broughtToFront);
    }

    private sealed class RecordingSystemNotificationService : ISystemNotificationService
    {
        public int InitializeCount { get; private set; }

        public List<(string Title, string Body, bool PlaySound, string? ActionId)> Sent { get; } = [];

        public event EventHandler<string?>? Activated;

        public void Initialize() => InitializeCount++;

        public void Send(string title, string body, bool playSound = true, string? actionId = null) =>
            Sent.Add((title, body, playSound, actionId));

        public void SimulateActivate(string? actionId) => Activated?.Invoke(this, actionId);
    }

    private static StubAcpTransport PromptThatSpawnsTask() => new()
    {
        OnPrompt = emit =>
        {
            emit(new AcpAsyncTaskEvent("bash-1", "Run tests", "dotnet test", "running", null) { TaskType = "local_bash" });
            emit(new AcpTextDeltaEvent("message", "Started the tests.", "bg-m1"));
            return new AcpPromptResult { StopReason = "end_turn" };
        },
    };

    /// <summary>An agent tab nobody looks at, with a notifier whose clock the test moves.</summary>
    private sealed class BackgroundFixture : IDisposable
    {
        public const string ItemId = "agent-bg-1";

        private readonly AwTestSession _session;
        private readonly SignalHub _hub;
        private readonly AwAgentAttentionNotifier _notifier;

        public BackgroundFixture(AgentSurface surface)
        {
            _session = AwTestApp.Fresh();
            HostDispatcher.Configure(null);
            var projects = new ProjectService(new JsonProjectStore(_session.Paths), new PathComparer(!OperatingSystem.IsLinux()), _session.Settings);
            var project = projects.AddProject(_session.Paths.Root, "Demo");
            projects.AddItem(project, new ProjectItem { Id = "active-tab", Kind = ProjectItemKind.Terminal, Title = "Shell" }, activate: true);
            projects.AddItem(
                project,
                new ProjectItem { Id = ItemId, Kind = ProjectItemKind.Agent, Title = "Run tests", AgentId = "claude", Surface = surface },
                activate: false);

            var catalog = new AgentCatalog(_session.Paths);
            _hub = new SignalHub(_session.Paths, catalog);
            Activity = new ItemActivityService(projects, catalog, _hub);
            _notifier = new AwAgentAttentionNotifier(
                toasts: Toasts,
                activity: Activity,
                projects: projects,
                settings: _session.Settings,
                platformServices: _session.PlatformServices,
                isWindowFocused: static () => true,
                dispatchUi: static action => action(),
                timeProvider: Clock);
            _notifier.Start();
        }

        public ItemActivityService Activity { get; }

        public AwToastService Toasts { get; } = new();

        public ManualClock Clock { get; } = new();

        public void Signal(string channel, string payload) =>
            _hub.Publish(new AgentSignal("claude", channel, ItemId, "", 0, 0, payload));

        public AwAcpSessionController CreateController(StubAcpTransport transport) => new(
            new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code", WorkingDirectory = _session.Paths.Root },
            transport,
            itemId: ItemId,
            activityService: Activity);

        public void Dispose()
        {
            _notifier.Dispose();
            Toasts.Dispose();
            Activity.Dispose();
            _hub.Dispose();
            _session.Dispose();
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, _now + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            _now += delta;
            foreach (var timer in _timers.Where(t => t.Due <= _now).ToList())
            {
                _timers.Remove(timer);
                timer.Fire();
            }
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            public DateTimeOffset Due => due;

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose() => clock._timers.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StubAcpTransport : IAwAgentTransport
    {
        public string SourceLabel => "stub";

        public int ProtocolVersion => 2;

        public bool IsConnected { get; private set; }

        public string? SessionId { get; private set; }

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public Action<AwAgentTransportStartRequest, Action<AcpRuntimeEvent>>? OnStart { get; set; }

        public Func<Action<AcpRuntimeEvent>, AcpPromptResult>? OnPrompt { get; set; }

        public Action<Action<AcpRuntimeEvent>>? OnCancel { get; set; }

        public int CancelCount { get; private set; }

        public event Action<AcpRuntimeEvent>? EventReceived;

        public void Emit(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            SessionId = request.ResumeSessionId ?? "stub-sess";
            OnStart?.Invoke(request, Emit);
            return Task.FromResult(new AcpSessionStartResult
            {
                SessionId = SessionId,
                Kind = string.IsNullOrWhiteSpace(request.ResumeSessionId) ? "new" : "load",
            });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            onPromptWritten?.Invoke();
            var result = OnPrompt?.Invoke(Emit) ?? new AcpPromptResult { StopReason = "end_turn" };
            return Task.FromResult(result);
        }

        public Task CancelAsync(CancellationToken cancellationToken = default)
        {
            CancelCount++;
            OnCancel?.Invoke(Emit);
            return Task.CompletedTask;
        }

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
