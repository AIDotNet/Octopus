using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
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
