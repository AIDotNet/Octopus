using AwAUI;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>A window with nothing going on must stop drawing: frames requested forever cost CPU, GPU and battery.</summary>
public sealed partial class IdleFrameTests
{
    private static AwAgentGuiTabState CreateConversation(string workingDir, int messageCount)
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = workingDir,
        };

        for (var i = 0; i < messageCount; i++)
        {
            state.Messages.Add(new AwTimelineMessageItem
            {
                Id = $"m-{i:D2}",
                Kind = i % 2 == 0 ? AwTimelineItemKind.User : AwTimelineItemKind.Assistant,
                AuthorName = i % 2 == 0 ? "You" : "Claude Code",
                Text = i % 2 == 0 ? $"User question #{i}" : string.Empty,
                MarkdownText = i % 2 == 0 ? string.Empty : $"### Response {i}\n\nA paragraph with **markdown** and `code`.\n\n- one\n- two",
            });
        }

        return state;
    }

    [Fact]
    public void Timeline_PinnedToBottom_StopsRequestingFramesOnceSettled()
    {
        using var session = AwTestApp.Fresh();
        var timeline = new AwAgentTimelineView
        {
            State = CreateConversation(session.Paths.Root, 20),
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(880, 500));
        Assert.True(session.PumpUntil(() => !mounted.Root.NeedsFrame, maxFrames: 200), "The opened timeline never went idle.");
        Assert.True(timeline.IsPinnedToBottom);
        Assert.True(timeline.MaxScrollOffsetY > 0.0);
        Assert.InRange(timeline.ScrollOffsetY, timeline.MaxScrollOffsetY - 0.5, timeline.MaxScrollOffsetY + 0.5);

        timeline.ScrollToBottom();
        Assert.True(session.PumpUntil(() => !mounted.Root.NeedsFrame, maxFrames: 200), "Jumping to the bottom never went idle.");
    }

    [Fact]
    public void Timeline_FollowsGrowingReply_ThenGoesIdle()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateConversation(session.Paths.Root, 20);
        var timeline = new AwAgentTimelineView { State = state, MarkdownServices = AwMarkdownServicesFactory.Shared };

        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpUntil(() => !mounted.Root.NeedsFrame, maxFrames: 200);
        var before = timeline.MaxScrollOffsetY;

        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "m-new",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = "Claude Code",
            MarkdownText = string.Join("\n\n", Enumerable.Range(1, 12).Select(n => $"Paragraph {n} of the new reply.")),
        });
        session.PumpFrames(2);

        Assert.True(session.PumpUntil(() => !mounted.Root.NeedsFrame, maxFrames: 400), "The timeline never went idle after the reply.");
        Assert.True(timeline.MaxScrollOffsetY > before + 50.0);
        Assert.InRange(timeline.ScrollOffsetY, timeline.MaxScrollOffsetY - 0.5, timeline.MaxScrollOffsetY + 0.5);
    }

    [Fact]
    public void Spinner_InHiddenPanel_DoesNotRepaintTheWindow()
    {
        using var session = AwTestApp.Fresh();
        var hidden = new State<bool>(false);
        using var mounted = session.MountNode(new HiddenPanelHost { Hidden = hidden }, new Size(300, 200));
        session.PumpFrames(4);

        var version = mounted.Host.Pipeline.FrameVersion;
        PumpClock(session);
        Assert.True(mounted.Host.Pipeline.FrameVersion > version + 3, "A visible spinner must keep turning.");

        hidden.Value = true;
        session.PumpFrames(4);
        version = mounted.Host.Pipeline.FrameVersion;
        PumpClock(session);
        Assert.Equal(version, mounted.Host.Pipeline.FrameVersion);

        hidden.Value = false;
        session.PumpFrames(4);
        version = mounted.Host.Pipeline.FrameVersion;
        PumpClock(session);
        Assert.True(mounted.Host.Pipeline.FrameVersion > version + 3, "A spinner that is shown again must resume.");
    }

    /// <summary>The indicators tick on the shared clock (33 ms), which runs on real time.</summary>
    private static void PumpClock(AwTestSession session)
    {
        for (var i = 0; i < 20; i++)
        {
            Thread.Sleep(20);
            session.PumpFrames(1);
        }
    }

    private sealed partial class HiddenPanelHost : Component
    {
        public required State<bool> Hidden { get; init; }

        protected override Node Build() => new Div
        {
            Style = Hidden.Value ? "display:none;" : "display:block;",
            Children = { new AwArcSpinner { Size = 12f } },
        };
    }
}
