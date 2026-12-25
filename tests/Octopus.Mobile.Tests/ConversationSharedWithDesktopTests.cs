using Octopus.Mobile.Conversations;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>A conversation the desktop app uses too, and one longer or larger than what one attach returns.</summary>
public sealed class ConversationSharedWithDesktopTests
{
    [Fact]
    public async Task Opening_while_the_desktop_works_says_so_and_opens_by_itself_when_it_is_done()
    {
        await using var fixture = await Fixture.StartAsync(static workspace => workspace.UsedByDesktop = true);
        var page = fixture.Page;

        Assert.True(Phone.Until(() => page.StatusDetail == "电脑正在使用，结束后自动载入"), "the page says why: " + page.StatusDetail);
        Assert.True(page.IsWaitingForComputer);
        Assert.False(page.HasError);
        Assert.True(page.ShowInitialLoading);
        Assert.Null(fixture.Phone.Screen.Find("SlowRetryButton"));

        fixture.Workspace.UsedByDesktop = false;
        Assert.True(Phone.Until(() => page.IsLoaded && page.Entries.Count == 3, 10_000), "it opens without a tap");
        Assert.False(page.IsWaitingForComputer);
        Assert.False(page.HasError);
    }

    [Fact]
    public async Task A_resync_attaches_again_and_shows_what_was_said_on_the_desktop()
    {
        await using var fixture = await Fixture.StartAsync();
        Assert.True(Phone.Until(() => fixture.Page.Entries.Count == 3));

        fixture.Conversation.SetEntries([Said("u1", AcpEntryKinds.User, "from the desktop"), Said("a1", AcpEntryKinds.Assistant, "the desktop's reply")]);
        fixture.Conversation.Push(new AcpUpdateMessage { ItemId = fixture.ItemId, Resync = true });

        Assert.True(Phone.Until(() => fixture.Page.Entries.Count == 2));
        Assert.Equal("the desktop's reply", Assert.IsType<ConversationAssistantEntry>(fixture.Page.Entries[1]).Text);
        Assert.False(fixture.Page.HasError);
    }

    [Fact]
    public async Task A_resync_while_the_desktop_works_keeps_what_is_shown_and_catches_up_later()
    {
        await using var fixture = await Fixture.StartAsync();
        Assert.True(Phone.Until(() => fixture.Page.Entries.Count == 3));

        fixture.Workspace.UsedByDesktop = true;
        fixture.Conversation.Push(new AcpUpdateMessage { ItemId = fixture.ItemId, Resync = true });
        Assert.True(Phone.Until(() => fixture.Page.StatusDetail == "电脑正在使用，结束后自动载入"));
        Assert.Equal(3, fixture.Page.Entries.Count);
        Assert.False(fixture.Page.HasError);

        fixture.Conversation.SetEntries(Numbered(5));
        fixture.Workspace.UsedByDesktop = false;
        Assert.True(Phone.Until(() => fixture.Page.Entries.Count == 5, 10_000));
    }

    [Fact]
    public async Task The_line_about_the_desktop_taking_over_is_in_the_phones_language()
    {
        await using var fixture = await Fixture.StartAsync();
        Assert.True(Phone.Until(() => fixture.Page.Entries.Count == 3));

        // The text itself, not the constant: hosts already out there send exactly this.
        fixture.Conversation.Push(new AcpUpdateMessage { ItemId = fixture.ItemId, StatusDetail = "This session continued in the desktop app." });

        Assert.True(Phone.Until(() => fixture.Page.StatusDetail == "已在电脑上继续"), "it says: " + fixture.Page.StatusDetail);
        Assert.Equal(3, fixture.Page.Entries.Count);
    }

    [Fact]
    public async Task Earlier_messages_of_a_conversation_the_desktop_took_over_say_why_in_the_phones_language()
    {
        await using var fixture = await Fixture.StartAsync(prepare: static conversation => conversation.SetEntries(Numbered(100)));
        Assert.True(Phone.Until(() => fixture.Page.Entries.Count == 40));
        fixture.Workspace.UsedByDesktop = true;

        var failure = await Assert.ThrowsAsync<IOException>(() => fixture.Page.Conversation!.LoadEarlierAsync(TestContext.Current.CancellationToken));

        Assert.Equal("对话已在电脑上继续，重新载入后可查看更早的消息", failure.Message);
    }

    [Fact]
    public async Task Earlier_messages_load_page_by_page_in_order()
    {
        await using var fixture = await Fixture.StartAsync(prepare: static conversation => conversation.SetEntries(Numbered(100)));
        var page = fixture.Page;
        Assert.True(Phone.Until(() => page.Entries.Count == 40));
        Assert.False(page.ShowLoadEarlier, "what the phone already has comes first");
        while (page.HasHiddenEarlier) page.LoadEarlierVisibleCommand.Execute(null);
        Assert.True(page.ShowLoadEarlier);
        Assert.False(page.ShowEarlierServerNotice);
        Assert.True(Phone.Until(() => fixture.Phone.Screen.Find("LoadEarlierButton") is not null));

        page.LoadEarlierCommand.Execute(null);
        Assert.True(Phone.Until(() => page.Entries.Count == 80));
        page.LoadEarlierCommand.Execute(null);
        Assert.True(Phone.Until(() => page.Entries.Count == 100));

        Assert.Equal(Enumerable.Range(0, 100).Select(static i => "e" + i), page.Entries.Select(static entry => entry.Id));
        Assert.Equal(100, page.DisplayedEntries.Count);
        Assert.False(page.ShowLoadEarlier);
    }

    [Theory]
    [InlineData(40, 60_000)] // Every entry fits, all of them together do not.
    [InlineData(1, 4_000_000)] // Not even the only entry fits.
    public async Task A_conversation_too_large_for_one_frame_opens_with_less(int count, int charsEach)
    {
        var random = new Random(7);
        var entries = Enumerable.Range(0, count).Select(i => new AcpEntryMessage
        {
            Id = "e" + i,
            Kind = AcpEntryKinds.Assistant,
            Text = "reply " + i,
            Tools =
            [
                .. Enumerable.Range(0, charsEach / 4000).Select(t => new AcpToolMessage
                {
                    Id = "t" + t,
                    Title = "run",
                    // Random, so that compression does not make it fit.
                    Output = string.Create(4000, random, static (span, r) => { foreach (ref var c in span) c = (char)r.Next('0', 'z'); }),
                }),
            ],
        }).ToList();
        await using var fixture = await Fixture.StartAsync(prepare: conversation => conversation.SetEntries(entries));

        Assert.True(Phone.Until(() => fixture.Page.IsLoaded, 10_000), "it opens: " + fixture.Page.ErrorText);
        var last = Assert.IsType<ConversationAssistantEntry>(fixture.Page.Entries[^1]);
        Assert.Equal("reply " + (count - 1), last.Text);
        Assert.Equal(charsEach / 4000, last.Tools.Count);
        Assert.Equal(count > 1, fixture.Page.HasEarlier);
        Assert.Equal(4000, entries[^1].Tools![0].Output!.Length);
    }

    [Fact]
    public void Updates_of_an_entry_above_the_window_neither_move_it_to_the_end_nor_ask_for_a_snapshot()
    {
        var workspace = new Octopus.Mobile.Demo.DemoWorkspace();
        var session = workspace.Hosts.SelectMany(static h => h.Projects).SelectMany(static p => p.Sessions).First();
        using var conversation = new Shown(session);
        conversation.Timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 1, Entries = Numbered(3), HasEarlier = true });

        Assert.Equal(ConversationUpdateResult.Applied, conversation.Timeline.Apply(new AcpUpdateMessage
        {
            Sequence = 2,
            Upserts = [new() { Id = "old", AfterId = "older", Text = "changed" }],
            BlockDeltas = [new() { EntryId = "old", BlockId = "b", AppendText = "more" }],
        }));
        Assert.Equal(["e0", "e1", "e2"], conversation.Entries.Select(static entry => entry.Id));

        // A new entry still goes to the end.
        conversation.Timeline.Apply(new AcpUpdateMessage { Sequence = 3, Upserts = [new() { Id = "new", AfterId = "e2" }, new() { Id = "newer" }] });
        Assert.Equal(["e0", "e1", "e2", "new", "newer"], conversation.Entries.Select(static entry => entry.Id));

        // What changed while the page was on its way wins over the page, and a page for another window is dropped.
        conversation.Timeline.ExpectEarlier();
        conversation.Timeline.Apply(new AcpUpdateMessage { Sequence = 4, Upserts = [new() { Id = "old", AfterId = "older", Text = "newest" }] });
        conversation.Timeline.PrependEarlier("e0", new AcpHistoryMessage { Entries = [new() { Id = "older" }, new() { Id = "old", Text = "changed" }] });
        Assert.Equal(["older", "old", "e0"], conversation.Entries.Take(3).Select(static entry => entry.Id));
        Assert.Equal("newest", Assert.IsType<ConversationAssistantEntry>(conversation.Entries[1]).Text);
        conversation.Timeline.PrependEarlier("e0", new AcpHistoryMessage { Entries = [new() { Id = "stray" }] });
        Assert.DoesNotContain(conversation.Entries, static entry => entry.Id == "stray");
    }

    [Fact]
    public void An_entry_after_an_unknown_one_goes_to_the_end_when_the_phone_has_everything()
    {
        var workspace = new Octopus.Mobile.Demo.DemoWorkspace();
        using var conversation = new Shown(workspace.Hosts.SelectMany(static h => h.Projects).SelectMany(static p => p.Sessions).First());
        conversation.Timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 1, Entries = Numbered(2) });

        conversation.Timeline.Apply(new AcpUpdateMessage { Sequence = 2, Upserts = [new() { Id = "new", AfterId = "missing" }] });

        Assert.Equal(["e0", "e1", "new"], conversation.Entries.Select(static entry => entry.Id));
    }

    private static AcpEntryMessage Said(string id, string kind, string text) => new() { Id = id, Kind = kind, Text = text };

    private static List<AcpEntryMessage> Numbered(int count) => [.. Enumerable.Range(0, count).Select(static i => Said("e" + i, AcpEntryKinds.Assistant, "text " + i))];

    private sealed class Shown(RemoteSession session) : RemoteConversation(session)
    {
        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Fixture(FakeRelay relay, Computer computer, RealPhone phone, string itemId) : IAsyncDisposable
    {
        public RealPhone Phone => phone;
        public string ItemId => itemId;
        public FakeHostWorkspace Workspace => computer.Workspace;
        public FakeConversation Conversation => computer.Workspace.ConversationOf(itemId);
        public ConversationViewModel Page { get; } = phone.Model<ConversationViewModel>();

        public static async Task<Fixture> StartAsync(Action<FakeHostWorkspace>? configure = null, Action<FakeConversation>? prepare = null)
        {
            var relay = new FakeRelay();
            var computer = await Computer.StartAsync(relay);
            var project = computer.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
            var item = computer.Workspace.AddItem(project, "shared", "claude", surface: ItemSurfaces.Gui);
            configure?.Invoke(computer.Workspace);
            prepare?.Invoke(computer.Workspace.ConversationOf(item.Id));
            var phone = new RealPhone(relay);
            phone.SignIn(relay);
            phone.Pair(computer);
            var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == computer.Identity.Id);
            Assert.True(Tests.Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
            phone.Shell.ShowSession(host.Projects[0].Sessions[0]);
            Assert.True(Tests.Phone.Until(() => phone.Shell.Top is ConversationPage));
            return new Fixture(relay, computer, phone, item.Id);
        }

        public async ValueTask DisposeAsync()
        {
            phone.Dispose();
            await computer.DisposeAsync();
            await relay.DisposeAsync();
        }
    }
}
