using System.Collections.ObjectModel;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests for GitHub #519: real touch-drag and wheel scrolling on conversations using <see cref="PinnedScroll"/>.
/// Unlike synthetic <see cref="ScrollController.JumpTo(double, double)"/> helpers, these tests drive actual touch pointer
/// drags and wheel events through AwAUI's <see cref="UIHost"/> so the real frame order (ScrollManager -> LayoutCompleted -> EndFrame)
/// is exercised.
/// </summary>
public sealed class ConversationScrollTests
{
    private static (StubWorkspace Workspace, RemoteSession Session, StubConversation Conversation) CreateOverflowingConversation(int entryCount = 14)
    {
        var host = new RemoteHost("h1", "Mac", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "/repo");
        var session = new RemoteSession(project, "s1", SessionKind.Agent, "Codex") { IsGui = true };
        var conv = new StubConversation(session);
        var workspace = new StubWorkspace(host, conv);

        conv.Timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = session.Id,
            Sequence = 1,
            State = AcpStates.Ready,
            Entries =
            [
                .. Enumerable.Range(1, entryCount).Select(i => new AcpEntryMessage
                {
                    Id = $"m-{i}",
                    Kind = i % 2 == 1 ? AcpEntryKinds.User : AcpEntryKinds.Assistant,
                    Text = $"Message {i}\nLine B of message {i} with enough content to occupy real vertical height.\nLine C of message {i}.",
                }),
            ],
        });
        return (workspace, session, conv);
    }

    private static void DragScroller(Screen screen, string name, double fromY, double toY, int steps = 12, int stepDelayMs = 16)
    {
        var scrollerHost = screen.Get(name);
        var x = scrollerHost.BoundingRect.Left + (scrollerHost.BoundingRect.Width / 2);
        var start = new Point((float)x, (float)fromY);
        var end = new Point((float)x, (float)toY);
        screen.Touch(RawPointerEventType.Down, start);
        for (var step = 1; step <= steps; step++)
        {
            var y = fromY + ((toY - fromY) * step / steps);
            screen.Touch(RawPointerEventType.Move, new Point((float)x, (float)y));
            UiThread.Platform.RunFrame();
            if (stepDelayMs > 0) Thread.Sleep(stepDelayMs);
        }
        screen.Touch(RawPointerEventType.Up, end);
        Screen.Pump();
    }

    private static void DragTimeline(Screen screen, double fromY, double toY, int steps = 12, int stepDelayMs = 16) =>
        DragScroller(screen, "TimelineScroll", fromY, toY, steps, stepDelayMs);

    [Fact]
    public void Touch_drag_scrolls_conversation_up_to_view_history_and_back_to_bottom()
    {
        var (workspace, session, conv) = CreateOverflowingConversation();
        using var nav = new NoopNavigator();
        using var vm = new ConversationViewModel(session, workspace, nav);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        try
        {
            Assert.True(Phone.Until(() => vm.IsLoaded));
            var timeline = screen.Get("TimelineScroll");
            var scroller = timeline.Scroller();
            Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 400 && scroller.LeftToScroll() <= 1),
                $"Expected overflowing timeline pinned at bottom, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}");

            var initialMax = scroller.MaxOffset.Y;
            var box = timeline.BoundingRect;

            // Drag finger downward (from upper timeline toward lower timeline) to scroll UP into history.
            DragTimeline(screen, box.Top + 120, box.Top + 420);
            Screen.Settle(300);

            Assert.True(scroller.OffsetY < initialMax - 150,
                $"Touch drag must scroll up into history, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}, pinned={page.IsPinnedToBottom}");
            Assert.False(page.IsPinnedToBottom);
            Assert.NotNull(screen.Find("ScrollToBottomButton"));

            // New incoming message while viewing history must NOT snap the user back to the bottom.
            var readingOffset = scroller.OffsetY;
            conv.Timeline.Apply(new AcpUpdateMessage
            {
                Sequence = 2,
                Upserts =
                [
                    new()
                    {
                        Id = "m-new-1",
                        Kind = AcpEntryKinds.Assistant,
                        Text = "Streaming reply while user reads earlier history.\nExtra line 1.\nExtra line 2.",
                    },
                ],
            });
            Screen.Pump();
            Assert.False(page.IsPinnedToBottom);
            Assert.InRange(scroller.OffsetY, readingOffset - 5, readingOffset + 5);

            // Drag finger upward repeatedly to scroll back down to the bottom.
            for (var attempt = 0; attempt < 6 && scroller.LeftToScroll() > 20; attempt++)
            {
                DragTimeline(screen, box.Top + 420, box.Top + 120);
                Screen.Settle(200);
            }

            Assert.True(scroller.LeftToScroll() <= 36,
                $"Expected scrolling down to reach bottom, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}");
            Assert.True(page.IsPinnedToBottom);

            // Once back at bottom, a new message must auto-scroll to stay at the bottom.
            var maxBeforeNew = scroller.MaxOffset.Y;
            var displayedBefore = vm.DisplayedEntries.Count;
            var applyResult = conv.Timeline.Apply(new AcpUpdateMessage
            {
                Sequence = 3,
                Upserts =
                [
                    new()
                    {
                        Id = "m-new-2",
                        Kind = AcpEntryKinds.Assistant,
                        Text = "Latest message that should auto-scroll into view.\n\nLine 2.\n\nLine 3.",
                    },
                ],
            });
            Assert.Equal(ConversationUpdateResult.Applied, applyResult);
            Assert.True(Phone.Until(() => scroller.MaxOffset.Y > maxBeforeNew + 20 && scroller.LeftToScroll() <= 1.5),
                $"Expected auto-scroll to bottom when pinned, before={maxBeforeNew:0.##}, displayedBefore={displayedBefore}, displayedNow={vm.DisplayedEntries.Count}, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}");
        }
        finally
        {
            page.OnClosed();
        }
    }

    [Fact]
    public void Slow_subpixel_touch_drag_still_unpins_and_scrolls_up()
    {
        var (workspace, session, _) = CreateOverflowingConversation();
        using var nav = new NoopNavigator();
        using var vm = new ConversationViewModel(session, workspace, nav);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        try
        {
            Assert.True(Phone.Until(() => vm.IsLoaded));
            var timeline = screen.Get("TimelineScroll");
            var scroller = timeline.Scroller();
            Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 400 && scroller.LeftToScroll() <= 1));

            var initialMax = scroller.MaxOffset.Y;
            var box = timeline.BoundingRect;
            var x = (float)(box.Left + (box.Width / 2));
            var startY = (float)(box.Top + 120);

            screen.Touch(RawPointerEventType.Down, new Point(x, startY));
            // Cross touch slop immediately (as a real drag does before the long-press timer fires),
            // then move very slowly (< 1px per frame) for 60px.
            screen.Touch(RawPointerEventType.Move, new Point(x, startY + 20));
            UiThread.Platform.RunFrame();
            for (var i = 1; i <= 100; i++)
            {
                screen.Touch(RawPointerEventType.Move, new Point(x, startY + 20 + (i * 0.6f)));
                UiThread.Platform.RunFrame();
            }
            screen.Touch(RawPointerEventType.Up, new Point(x, startY + 80));
            Screen.Settle(200);

            Assert.False(page.IsOptionSheetOpen);
            Assert.True(scroller.OffsetY < initialMax - 40,
                $"Slow touch drag must stay scrolled up, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}, pinned={page.IsPinnedToBottom}");
            Assert.False(page.IsPinnedToBottom);
            Assert.NotNull(screen.Find("ScrollToBottomButton"));
        }
        finally
        {
            page.OnClosed();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Wheel_scroll_up_unpins_conversation_with_and_without_smooth_scrolling(bool smoothScrolling)
    {
        var (workspace, session, _) = CreateOverflowingConversation();
        using var nav = new NoopNavigator();
        using var vm = new ConversationViewModel(session, workspace, nav);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        try
        {
            screen.Host.Pipeline.SmoothScrolling = smoothScrolling;
            Assert.True(Phone.Until(() => vm.IsLoaded));
            var timeline = screen.Get("TimelineScroll");
            var scroller = timeline.Scroller();
            Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 400 && scroller.LeftToScroll() <= 1));

            var initialMax = scroller.MaxOffset.Y;
            var center = timeline.Center();
            for (var i = 0; i < 4; i++)
            {
                var wheel = RawPointerEvent.CreateWheel(
                    center, 0f, 80f, WheelDeltaMode.Pixel, precise: false,
                    ScrollPhase.None, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
                    screen.Now);
                screen.Window.SendPointer(in wheel);
                Screen.Pump();
                Thread.Sleep(20);
            }
            Screen.Settle(250);

            Assert.True(scroller.OffsetY < initialMax - 100,
                $"Wheel scroll up (smooth={smoothScrolling}) must move into history, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}, pinned={page.IsPinnedToBottom}");
            Assert.False(page.IsPinnedToBottom);
            Assert.NotNull(screen.Find("ScrollToBottomButton"));
        }
        finally
        {
            page.OnClosed();
        }
    }

    [Fact]
    public void Touch_drag_scrolls_conversation_inside_navigation_stack()
    {
        using var phone = new Phone();
        phone.Workspace.ConversationStep = TimeSpan.FromMilliseconds(40);
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().Model() is ConversationViewModel { IsLoaded: true }));
        var page = phone.Top<ConversationPage>();
        var vm = (ConversationViewModel)page.Model();

        // Populate enough messages so the conversation overflows inside MobileNavigationStack.
        var permission = vm.Entries.OfType<ConversationPermissionEntry>().Single();
        vm.RespondCommand.Execute(permission.Options.Single(option => option.IsAllow));
        Assert.True(Phone.Until(() => permission.IsResolved && vm.State == ConversationState.Ready));
        for (var i = 1; i <= 6; i++)
        {
            vm.PromptText = $"History line {i}\nSecond line of message {i}\nThird line of message {i}";
            var count = vm.Entries.Count;
            vm.SendCommand.Execute(null);
            Assert.True(Phone.Until(() => !vm.IsSending && vm.Entries.Count > count));
            Assert.True(Phone.Until(() => vm.State == ConversationState.Ready));
        }

        Assert.True(Phone.Until(() => phone.Shell.Stack is { IsTransitioning: false } && vm.State == ConversationState.Ready));
        var timeline = phone.Screen.Get("TimelineScroll");
        var scroller = timeline.Scroller();
        Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 300 && scroller.LeftToScroll() <= 2));

        var initialOffset = scroller.OffsetY;
        var box = timeline.BoundingRect;
        DragTimeline(phone.Screen, box.Top + 100, box.Top + 380);
        Phone.Settle(300);

        Assert.True(scroller.LeftToScroll() > 120 && scroller.OffsetY < initialOffset - 120,
            $"Touch drag inside MobileNavigationStack must scroll up, initial={initialOffset:0.##}, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}");
        Assert.False(page.IsPinnedToBottom);
    }

    [Fact]
    public async Task Touch_drag_scrolls_bot_group_transcript_up_into_history()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        for (var i = 1; i <= 20; i++)
        {
            await phone.Workspace.SendBotGroupMessageAsync(
                group,
                $"Group history message {i}\nDetail line for message {i}",
                cancellationToken: TestContext.Current.CancellationToken);
        }

        phone.Shell.ShowBotGroup(group);
        var page = phone.Top<BotGroupDetailPage>();
        Assert.True(Phone.Until(() => phone.Shell.Stack is { IsTransitioning: false }));

        var area = phone.Screen.Get("TranscriptScroll");
        var scroller = area.Scroller();
        Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 300 && scroller.LeftToScroll() <= 2),
            $"Expected overflowing group transcript pinned at bottom, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}");

        var initialMax = scroller.MaxOffset.Y;
        var box = area.BoundingRect;
        DragScroller(phone.Screen, "TranscriptScroll", box.Top + 80, box.Top + 340);
        Phone.Settle(300);

        Assert.True(scroller.OffsetY < initialMax - 120,
            $"Touch drag must scroll group transcript up into history, offset={scroller.OffsetY:0.##}, max={scroller.MaxOffset.Y:0.##}");
        Assert.False(page.IsFollowingLatest);
    }

    private sealed class StubConversation(RemoteSession session) : RemoteConversation(session)
    {
        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubWorkspace(RemoteHost host, StubConversation conversation) : IRemoteWorkspace
    {
        public ObservableCollection<RemoteHost> Hosts { get; } = [host];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;
        public bool SupportsUpload(RemoteHost _) => true;
        public bool SupportsConversations(RemoteHost _) => true;
        public Task<RemoteConversation> OpenConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
            => Task.FromResult<RemoteConversation>(conversation);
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

    private sealed class NoopNavigator : INavigator, IDisposable
    {
        public void ShowHost(RemoteHost host, string? initialProjectGroupKey = null, string? initialExpandedProjectId = null) { }
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFiles(RemoteProject project, string? folder = null) { }
        public void ShowFile(RemoteProject project, string path, string? location = null) { }
        public void ShowChanges(RemoteProject project, string? workspacePath = null) { }
        public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change) { }
        public void ShowPairing(RemoteHost host) { }
        public void ShowAccessPassword(RemoteHost host) { }
        public void ShowPairing(string hostName, PairingAttempt attempt) { }
        public void ShowAddHost() { }
        public void ShowSignIn() { }
        public void ShowCustomServer() { }
        public void ShowFirst() { }
        public void Back() { }
        public void Dispose() { }
    }
}
