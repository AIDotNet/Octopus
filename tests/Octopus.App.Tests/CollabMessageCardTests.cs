using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabMessageCardTests
{
    private const string LongBody = "我是另一个会话，也在改 Octopus-Server 并部署生产，我们撞车了，先对齐一下：\n\n"
        + "1. 我 17:04 UTC 上线了云主机更新通道。\n"
        + "2. 你 17:09 上传的 CloudMachineService.cs 基于我上线之前的版本。\n"
        + "3. 线上源码现在缺这些改动。\n"
        + "4. 请先不要重启容器。";

    [Fact]
    public void Peer_message_renders_as_its_own_card_without_the_raw_header_or_user_actions()
    {
        using var session = AwTestApp.Fresh();
        var opened = new List<string>();
        var quoted = new List<AwQuoteChip>();
        var item = PeerItem(LongBody);
        var row = new AwAgentTimelineMessageRow
        {
            Item = item,
            OnOpenPeerSession = opened.Add,
            OnQuoteMessage = quoted.Add,
            OnEditTurn = static _ => { },
            OnReusePrompt = static _ => { },
            OnForkTurn = static _ => { },
        };
        using var mounted = session.MountNode(row, new Size(760, 260));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        Assert.Null(Find(root, "data-slot", "timeline-user-message"));
        Assert.Null(Find(root, "data-action", "edit-user-message"));
        Assert.Null(Find(root, "data-action", "reuse-user-message"));
        Assert.Null(Find(root, "data-action", "fork-user-message"));

        var card = Find(root, "data-slot", "timeline-collab-message");
        Assert.NotNull(card);
        Assert.DoesNotContain("thread=", card.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("agent-c039306a", card.TextContent, StringComparison.Ordinal);

        var sender = Find(card, "data-slot", "timeline-collab-sender");
        Assert.NotNull(sender);
        Assert.Equal("云主机更新通道", sender.TextContent);
        Click(mounted, sender);
        Assert.Equal("agent-c039306a", Assert.Single(opened));

        Click(mounted, Find(card, "data-action", "quote-collab-message")!);
        Assert.StartsWith("我是另一个会话", Assert.Single(quoted).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_peer_message_starts_collapsed_and_expands_to_the_full_body()
    {
        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(new AwAgentTimelineMessageRow { Item = PeerItem(LongBody) }, new Size(760, 320));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        Assert.DoesNotContain("请先不要重启容器", Find(root, "data-slot", "timeline-collab-body")!.TextContent, StringComparison.Ordinal);
        Click(mounted, Find(root, "data-slot", "timeline-collab-toggle")!);
        session.PumpFrames(2);
        var expanded = Find(root, "data-slot", "timeline-collab-body")!;
        Assert.DoesNotContain("collapsed", expanded.GetAttribute("class") ?? "", StringComparison.Ordinal);
        // An intro line and a four-item list: more than the three collapsed lines.
        Assert.True(expanded.GetBoundingRect().Height > 90f);
    }

    [Fact]
    public void Long_single_paragraph_fills_the_row_and_collapses_to_three_lines()
    {
        using var session = AwTestApp.Fresh();
        var body = string.Concat(Enumerable.Repeat("请独立负责零分配断言的定位和诊断修复，", 40));
        using var mounted = session.MountNode(new AwAgentTimelineMessageRow { Item = PeerItem(body) }, new Size(760, 600));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        var card = Find(root, "data-slot", "timeline-collab-message")!.GetBoundingRect();
        Assert.Equal(Find(root, "data-slot", "timeline-item")!.GetBoundingRect().Width, card.Width, 1f);
        // Three 20px lines; a fallback font may make each a little taller.
        Assert.InRange(Find(root, "data-slot", "timeline-collab-body")!.GetBoundingRect().Height, 58f, 68f);

        Click(mounted, Find(root, "data-slot", "timeline-collab-toggle")!);
        session.PumpFrames(2);
        Assert.True(Find(root, "data-slot", "timeline-collab-body")!.GetBoundingRect().Height > 100f);
    }

    [Fact]
    public void Expanded_body_renders_markdown_and_quotes_the_selected_text()
    {
        using var session = AwTestApp.Fresh();
        var quoted = new List<AwQuoteChip>();
        var item = PeerItem("**Alpha beta** gamma delta epsilon");
        using var mounted = session.MountNode(new AwAgentTimelineMessageRow { Item = item, OnQuoteMessage = quoted.Add }, new Size(760, 260));
        session.PumpFrames(5);
        var root = mounted.Root.RootElement;

        var body = Find(root, "data-slot", "timeline-collab-body")!.GetBoundingRect();
        var y = body.Y + (body.Height * 0.5f);
        Drag(mounted, new Point(body.X + 1f, y), new Point(body.Right - 4f, y));
        session.PumpFrames(2);
        Click(mounted, Find(root, "data-action", "quote-collab-message")!);

        Assert.Equal("Alpha beta gamma delta epsilon", Assert.Single(quoted).Text);
    }

    [Theory]
    [InlineData("one", "one")]
    [InlineData("one\ntwo\n\nthree", "one  \ntwo\n\nthree")]
    [InlineData("a\n```sh\nx\ny\n```\nb\nc", "a  \n```sh\nx\ny\n```\nb  \nc")]
    [InlineData("````\n```\nx\n````\nb\nc", "````\n```\nx\n````\nb  \nc")]
    [InlineData("```x``` inline\nnext", "```x``` inline  \nnext")]
    public void Single_line_breaks_survive_markdown_outside_fenced_code(string text, string expected) =>
        Assert.Equal(expected, AwMarkdownText.KeepLineBreaks(text));

    [Fact]
    public void Sender_is_plain_text_when_the_session_cannot_be_opened_and_a_typed_turn_keeps_its_bubble()
    {
        using var session = AwTestApp.Fresh();
        using var peer = session.MountNode(new AwAgentTimelineMessageRow { Item = PeerItem("hi") }, new Size(760, 200));
        Assert.DoesNotContain("clickable", Find(peer.Root.RootElement, "data-slot", "timeline-collab-sender")!.GetAttribute("class") ?? "", StringComparison.Ordinal);
        Assert.Null(Find(peer.Root.RootElement, "data-slot", "timeline-collab-toggle"));

        var typed = new AwTimelineMessageItem { Id = "typed", Kind = AwTimelineItemKind.User, Text = "hi" };
        using var user = session.MountNode(new AwAgentTimelineMessageRow { Item = typed }, new Size(760, 200));
        Assert.NotNull(Find(user.Root.RootElement, "data-slot", "timeline-user-message"));
        Assert.Null(Find(user.Root.RootElement, "data-slot", "timeline-collab-message"));
    }

    private static AwTimelineMessageItem PeerItem(string body) => new()
    {
        Id = "peer",
        Kind = AwTimelineItemKind.User,
        Text = CollabEnvelope.PeerMessage("agent-c039306a", "云主机更新通道", "thr_758a4c44da76", body),
    };

    private static Element? Find(Element root, string attribute, string value)
    {
        if (string.Equals(root.GetAttribute(attribute), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (Find(child, attribute, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void Drag(AwMountedNodeHandle handle, Point from, Point to)
    {
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, pointerId: 1, from,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var move = new RawPointerEvent(RawPointerEventType.Move, PointerType.Mouse, pointerId: 1, to,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(25));
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, pointerId: 1, to,
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(40));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in move);
        handle.Window.SendPointer(in up);
    }

    private static void Click(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, pointerId: 1, center,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, pointerId: 1, center,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }
}
