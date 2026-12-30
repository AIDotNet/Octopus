using System.Collections.ObjectModel;
using Octopus.Core.Agents;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileComposerControlsRegressionTests
{
    [Fact]
    public void MobileRemote_advertises_CapabilityAcpSwitchAgent_so_hosts_enable_agent_switching()
    {
        Assert.Contains(RemoteMethods.CapabilityAcpSwitchAgent, MobileRemote.Hello.Capabilities);
    }

    [Fact]
    public void Tapping_composer_StopButton_while_working_invokes_CancelAsync_without_overlay_interception()
    {
        var workspace = new StubConversationWorkspace(new StubConversation(CreateSession())
        {
            InitialSnapshot = new AcpSnapshotMessage
            {
                ItemId = "s-stop",
                State = AcpStates.Working,
                Composer = new AcpComposerMessage
                {
                    Models = [new AcpOptionMessage { Id = "m1", Label = "Model 1" }],
                    Model = "m1",
                },
            },
        });
        var shell = new MobileShell(workspace, new DemoAccount());
        using var vm = new ConversationViewModel(workspace.Session, workspace, shell);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Assert.True(Phone.Until(() => vm.IsLoaded && vm.ShowComposerStop), "composer should show StopButton while working");
        Phone.Pump();

        screen.Tap("StopButton");
        Phone.Pump();

        Assert.Equal(1, workspace.Conversation.CancelCount);
    }

    [Fact]
    public void Composer_shows_and_updates_permissions_when_host_sends_Permissions_without_Modes()
    {
        var conversation = new StubConversation(CreateSession())
        {
            InitialSnapshot = new AcpSnapshotMessage
            {
                ItemId = "s-perm",
                State = AcpStates.Ready,
                Composer = new AcpComposerMessage
                {
                    Models = [new AcpOptionMessage { Id = "claude-sonnet", Label = "Sonnet" }],
                    Model = "claude-sonnet",
                    Modes = [],
                    Permissions =
                    [
                        new AcpOptionMessage { Id = PermissionModes.Default, Label = "Default" },
                        new AcpOptionMessage { Id = PermissionModes.AcceptEdits, Label = "Accept Edits" },
                        new AcpOptionMessage { Id = PermissionModes.Full, Label = "Full Access" },
                    ],
                    Permission = PermissionModes.Default,
                },
            },
        };
        var workspace = new StubConversationWorkspace(conversation);
        var shell = new MobileShell(workspace, new DemoAccount());
        using var vm = new ConversationViewModel(workspace.Session, workspace, shell);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Assert.True(Phone.Until(() => vm.IsLoaded && vm.ShowInlinePermissionTrigger), "permission icon must appear from Composer.Permissions");
        Phone.Pump();

        // Inline lock/shield button opens the permission picker and dispatches AcpOptionKinds.Permission.
        Assert.NotNull(screen.Find("PermissionModeTrigger"));
        screen.Tap("PermissionModeTrigger");
        Phone.Pump();
        Assert.True(page.IsOptionSheetOpen);
        Assert.Equal(["Default", "Accept Edits", "Full Access"], page.OptionSheetLabels);

        // Switching inside the composer settings sheet also renders ModeSegmented and sends Permission.
        vm.IsComposerSettingsOpen = true;
        Phone.Pump();
        Assert.NotNull(screen.Find("ModeSegmented"));
        vm.SelectedModeIndex = 2;
        Phone.Pump();

        Assert.Equal((ConversationOptionKind.Permission, PermissionModes.Full), Assert.Single(conversation.OptionCalls));
        Assert.Equal(AcpOptionKinds.Permission, ConversationTimeline.KindOf(ConversationOptionKind.Permission));
    }

    private static RemoteSession CreateSession()
    {
        var host = new RemoteHost("h1", "Desktop", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus");
        var session = new RemoteSession(project, "s-1", SessionKind.Agent, "Test Chat") { IsGui = true, AgentId = "claude" };
        project.Sessions.Add(session);
        host.Projects.Add(project);
        return session;
    }

    private sealed class StubConversationWorkspace(StubConversation conversation) : IRemoteWorkspace
    {
        public RemoteSession Session { get; } = conversation.Session;
        public StubConversation Conversation { get; } = conversation;
        public ObservableCollection<RemoteHost> Hosts { get; } = [conversation.Session.Project.Host];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;
        public bool SupportsUpload(RemoteHost _) => true;
        public bool SupportsConversations(RemoteHost _) => true;

        public Task<RemoteConversation> OpenConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
        {
            Conversation.ApplyInitial();
            return Task.FromResult<RemoteConversation>(Conversation);
        }

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost h, string password, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost h) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => Task.CompletedTask;
    }

    private sealed class StubConversation(RemoteSession session) : RemoteConversation(session)
    {
        public AcpSnapshotMessage? InitialSnapshot { get; init; }
        public int CancelCount { get; private set; }
        public List<(ConversationOptionKind Kind, string Value)> OptionCalls { get; } = [];

        public void ApplyInitial()
        {
            if (InitialSnapshot is { } snap)
            {
                Timeline.ApplySnapshot(snap);
            }
        }

        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task CancelAsync(CancellationToken cancellationToken = default)
        {
            CancelCount++;
            return Task.CompletedTask;
        }

        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default)
        {
            OptionCalls.Add((kind, value));
            return Task.CompletedTask;
        }

        public override Task ReloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
