using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileCollabMessageCardTests
{
    private const string LongBody = "我们撞车了，先对齐一下：\n1. 第一项\n2. 第二项\n3. 第三项\n4. 请先不要重启容器。";

    [Fact]
    public void Peer_message_is_a_card_that_expands_and_opens_the_sender()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();
        var project = session.Workspace.Hosts[0].Projects[0];
        var peer = project.Sessions[1];
        Open(session, phone, project.Sessions[0], CollabEnvelope.PeerMessage(peer.Id, "云主机更新通道", "thr_1", LongBody));

        Assert.DoesNotContain(MobileAwTestSession.EnumerateElements(phone.Root.RootElement),
            static e => (e.ClassName ?? string.Empty).Contains("mob-user-bubble", StringComparison.Ordinal));
        var card = Get(phone, "conv-collab-card");
        Assert.DoesNotContain("thread=", card.TextContent, StringComparison.Ordinal);
        Assert.Equal("云主机更新通道", Get(phone, "conv-collab-sender").TextContent);
        Assert.DoesNotContain("请先不要重启容器", Get(phone, "conv-collab-body").TextContent, StringComparison.Ordinal);

        Tap(phone, Get(phone, "fold-collab"), 1);
        Pump(session, phone);
        Assert.Equal(LongBody, Get(phone, "conv-collab-body").TextContent);

        Tap(phone, Get(phone, "conv-collab-open"), 2);
        Pump(session, phone);
        var opened = phone.Shell.TopPage switch
        {
            ConversationPage page => page.Session,
            Octopus.Mobile.Terminals.TerminalPage page => page.Session,
            _ => null,
        };
        Assert.Same(peer, opened);
    }

    [Fact]
    public void Old_message_without_a_title_uses_the_listed_session_title()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();
        var project = session.Workspace.Hosts[0].Projects[0];
        var peer = project.Sessions[1];
        Open(session, phone, project.Sessions[0], $"[Message from peer session {peer.Id} | thread=thr_1]\nhi");
        Assert.Equal(peer.Title, Get(phone, "conv-collab-sender").TextContent);
        Assert.Null(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "fold-collab"));
    }

    [Fact]
    public void Sender_the_host_no_longer_lists_shows_its_id_and_cannot_be_opened()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();
        Open(session, phone, session.Workspace.Hosts[0].Projects[0].Sessions[0], "[Message from peer session agent-gone | thread=thr_1]\nhi");
        Assert.Equal("agent-gone", Get(phone, "conv-collab-sender").TextContent);
        Assert.Null(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "conv-collab-open"));
    }

    private static void Open(MobileAwTestSession session, MobileSingleViewHandle phone, RemoteSession target, string text)
    {
        var entries = (List<ConversationEntry>)session.Workspace.GetConversationEntries(target);
        entries.Clear();
        entries.Add(new ConversationEntry("peer", IsUser: true, text, DateTimeOffset.UtcNow));
        phone.Shell.ShowConversation(target);
        Pump(session, phone);
    }

    private static Element Get(MobileSingleViewHandle phone, string testId)
    {
        var element = MobileAwTestSession.FindByTestId(phone.Root.RootElement, testId);
        Assert.NotNull(element);
        return element;
    }

    private static void Pump(MobileAwTestSession session, MobileSingleViewHandle phone)
    {
        session.PumpFrames(4);
        phone.Host.RunFrame();
    }

    private static void Tap(MobileSingleViewHandle phone, Element element, long pointerId)
    {
        var rect = element.BoundingRect;
        var point = new Point(rect.Left + (rect.Width * 0.5f), rect.Top + (rect.Height * 0.5f));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, pointerId, point,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(pointerId * 1000)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, pointerId, point,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds((pointerId * 1000) + 20)));
    }
}
