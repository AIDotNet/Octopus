using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Shell;
using Octopus.Core.Settings;
using Xunit;
using Workbench = Octopus.App.Tests.InsetLayoutTests.Workbench;

namespace Octopus.App.Tests;

public sealed class SplitPanelSlideTests
{
    [Fact]
    public void Collapsing_and_expanding_slides_only_the_middle_panel_without_moving_the_rail_or_reflowing_its_contents()
    {
        var clock = new ManualUIClock();
        using var shell = new Workbench(WindowCaptionStyle.MacOS, height: 640, preset: null, width: 1080, leftSlideClock: clock);
        var dock = shell.Runtime.ActiveProjectDock;
        var rail = Box("navigation-rail");
        var avatar = Box("navigation-device");
        var button = Projects().GetBoundingClientRect();
        var panel = Box("octopus-primary-sidebar");
        var card = Box("octopus-main-card");
        var capture = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OCTOPUS_INSET_SHOT"));
        var frame = 0;
        Capture();
        Slide(opening: false);
        Assert.Null(shell.Find("octopus-primary-sidebar"));
        Assert.Equal(rail.Right, Box("octopus-main-card").Left);
        Assert.Equal(0, Box("octopus-main-card").Top);
        Slide(opening: true);
        Assert.Equal(card, Box("octopus-main-card"));
        Assert.Equal(panel, Box("octopus-primary-sidebar"));
        Assert.Same(dock, shell.Runtime.ActiveProjectDock);
        Assert.NotNull(shell.Find("octopus-left-splitter"));

        Element Projects() => shell.Need(null, "data-nav-item", "projects");
        Rect Box(string slot) => shell.Need(slot).GetBoundingClientRect();

        void Capture()
        {
            if (capture) shell.Shot($"panel-slide-{frame++:D3}");
        }

        void Slide(bool opening)
        {
            var start = Box("octopus-main-card");
            shell.Click(Projects());
            Assert.True(clock.PendingCount > 0);
            Assert.Null(shell.Find("octopus-left-splitter"));
            Assert.InRange(Math.Abs(Box("octopus-main-card").Left - start.Left), 0, 1);
            var previous = start.Left;
            for (var step = 1; step <= 18; step++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1000d / 30));
                shell.Pump(2);
                var visible = Box("octopus-left-clip");
                var list = Box("octopus-primary-sidebar");
                var current = Box("octopus-main-card");
                Assert.Equal(rail, Box("navigation-rail"));
                Assert.Equal(button, Projects().GetBoundingClientRect());
                Assert.Equal(avatar, Box("navigation-device"));
                Assert.Equal(panel.Width, list.Width);
                Assert.InRange(Math.Abs(visible.Right - list.Right), 0, 1);
                Assert.InRange(current.Left, rail.Right, card.Left + 1);
                Assert.True(opening ? current.Left >= previous : current.Left <= previous);
                var toggle = shell.Need(null, "data-action", "toggle-sidebar").GetBoundingClientRect();
                Assert.True(toggle.Left >= AwWindowChromeController.MacTrafficLightMinimumInset);
                if (step == 3)
                {
                    Assert.InRange(current.Left, rail.Right + 1, card.Left - 1);
                    Assert.InRange(current.Top, 1, card.Top - 1);
                }

                previous = current.Left;
                Capture();
            }

            clock.Advance(TimeSpan.FromSeconds(1));
            shell.Pump();
            Assert.Equal(0, clock.PendingCount);
            Assert.Equal(rail, Box("navigation-rail"));
            Assert.Equal(button, Projects().GetBoundingClientRect());
            Capture();
        }
    }

    [Theory]
    [InlineData(WindowCaptionStyle.MacOS)]
    [InlineData(WindowCaptionStyle.Windows)]
    public void A_second_click_reverses_the_current_slide_and_returns_to_the_resized_width(WindowCaptionStyle captions)
    {
        var clock = new ManualUIClock();
        using var shell = new Workbench(captions, preset: null, leftSlideClock: clock);
        var splitter = shell.Need("octopus-left-splitter");
        var bounds = splitter.GetBoundingClientRect();
        shell.Drag(splitter, new Point(bounds.Left - 80, bounds.Top + bounds.Height / 2));
        var item = shell.Need(null, "data-nav-item", "projects");
        var panel = shell.Need("octopus-primary-sidebar");
        Assert.Equal(200, panel.GetBoundingClientRect().Width);
        var start = ClipWidth();

        shell.Click(shell.Need(null, "data-action", "toggle-sidebar"));
        Assert.Equal(start, ClipWidth());
        clock.Advance(TimeSpan.FromMilliseconds(100));
        shell.Pump();
        var mid = ClipWidth();
        Assert.InRange(mid, 53, start - 1);
        shell.Click(item);
        Assert.Equal(mid, ClipWidth());
        Assert.Same(panel, shell.Need("octopus-primary-sidebar"));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        shell.Pump();
        Assert.True(clock.PendingCount > 0);
        shell.Click(shell.Need(null, "data-status-filter", nameof(SessionStatusFilter.Working)));
        Assert.Equal(SessionStatusFilter.Working, shell.Runtime.SidebarState.StatusFilter);
        clock.Advance(TimeSpan.FromSeconds(1));
        shell.Pump();
        Assert.Equal(start, ClipWidth());
        Assert.Equal(0, clock.PendingCount);
        Assert.Same(panel, shell.Need("octopus-primary-sidebar"));

        double ClipWidth() => shell.Need("octopus-left-clip").GetBoundingClientRect().Width;
    }
}
