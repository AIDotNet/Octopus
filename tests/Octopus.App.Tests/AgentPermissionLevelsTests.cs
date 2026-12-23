using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentPermissionLevelsTests
{
    private static readonly string[] AgyStops = ["default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions"];
    private static readonly string[] CodexStops = ["default", "acceptEdits", "auto", "dontAsk", "bypassPermissions"];

    [Fact]
    public async Task Slider_lists_the_levels_of_the_running_agent_and_follows_a_switch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
        await using var controller = CreateController(session, transports);
        var composer = controller.State.Composer;

        Assert.Equal(AgyStops, composer.PermissionStops.Select(s => s.Id));
        Assert.Null(composer.PreviewPermissionStops("agy"));
        Assert.Equal(CodexStops, composer.PreviewPermissionStops("codex")?.Select(s => s.Id));

        composer.SelectPermission("plan");
        await controller.SwitchAgentAsync("codex", ct);

        Assert.Equal(CodexStops, composer.PermissionStops.Select(s => s.Id));
        Assert.Equal("default", composer.SelectedPermissionId);
    }

    [Fact]
    public async Task Client_side_full_survives_the_mode_the_agent_reports_back()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
        await using var controller = CreateController(session, transports);
        await controller.EnsureStartedAsync(cancellationToken: ct);
        var composer = controller.State.Composer;

        composer.SelectPermission("bypassPermissions");
        transports[^1].Emit(new AcpModesUpdatedEvent(AgyModes("default")));
        session.PumpFrames(3);

        Assert.Equal("bypassPermissions", composer.SelectedPermissionId);

        // A mode that restricts the agent is still shown as reported.
        transports[^1].Emit(new AcpModesUpdatedEvent(AgyModes("plan")));
        session.PumpFrames(3);

        Assert.Equal("plan", composer.SelectedPermissionId);
    }

    [Fact]
    public async Task Codex_dont_ask_runs_in_the_asking_mode_and_survives_its_report()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
        await using var controller = CreateController(session, transports, "codex", static () => CodexModes("read-only"));
        await controller.EnsureStartedAsync(cancellationToken: ct);
        var composer = controller.State.Composer;

        // Leaving Full must take Codex out of its unrestricted mode, or it would never ask and nothing gets rejected.
        await controller.SelectPermissionAsync("full", ct);
        Assert.Equal("agent-full-access", transports[^1].LastSetModeId);
        await controller.SelectPermissionAsync("dontAsk", ct);
        Assert.Equal("read-only", transports[^1].LastSetModeId);

        transports[^1].Emit(new AcpModesUpdatedEvent(CodexModes("read-only")));
        session.PumpFrames(3);

        Assert.Equal("dontAsk", composer.SelectedPermissionId);
    }

    [Fact]
    public void Remote_levels_come_from_the_host_and_include_the_one_it_enforces()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwComposerState();

        state.SetSupportedPermissions(AwConversationAdapter.OfferedPermissions(new()
        {
            Permissions = [new() { Id = "default" }, new() { Id = "full" }],
            Permission = "dontAsk",
        }));

        Assert.Equal(["default", "dontAsk", "bypassPermissions"], state.PermissionStops.Select(s => s.Id));
    }

    private static AwAcpSessionController CreateController(
        AwTestSession session,
        List<LiveAcpSessionTests.InMemoryFakeAgentTransport> transports,
        string agentId = "agy",
        Func<AcpSessionModeState>? modes = null) =>
        new(
            new AwAgentGuiTabState { AgentId = agentId, AgentName = agentId, WorkingDirectory = session.Paths.Root },
            new Factory(transports, modes ?? (static () => AgyModes("default"))),
            catalog: new AgentCatalog(session.Paths));

    private static AcpSessionModeState AgyModes(string current) => new()
    {
        CurrentModeId = current,
        AvailableModes =
        [
            new AcpSessionMode { Id = "default", Name = "Default" },
            new AcpSessionMode { Id = "accept-edits", Name = "Accept Edits" },
            new AcpSessionMode { Id = "auto", Name = "Auto" },
            new AcpSessionMode { Id = "plan", Name = "Plan" },
        ],
    };

    private static AcpSessionModeState CodexModes(string current) => new()
    {
        CurrentModeId = current,
        AvailableModes =
        [
            new AcpSessionMode { Id = "read-only", Name = "Read Only" },
            new AcpSessionMode { Id = "workspace-write", Name = "Workspace Write" },
            new AcpSessionMode { Id = "agent", Name = "Agent" },
            new AcpSessionMode { Id = "agent-full-access", Name = "Full Access" },
        ],
    };

    private sealed class Factory(
        List<LiveAcpSessionTests.InMemoryFakeAgentTransport> created,
        Func<AcpSessionModeState> modes) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId)
        {
            var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport { BuildModes = modes };
            created.Add(transport);
            return transport;
        }
    }
}
