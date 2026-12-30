using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileIconTooltipTests
{
    [Fact]
    public void MouseOverIcon_ShowsItsLabelUntilPointerLeaves()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var screen = phone.Screen;
        var icon = screen.Get("MainTabsSearchButton");
        Assert.False(string.IsNullOrWhiteSpace(icon.AriaLabel));
        MoveMouse(screen, Center(icon));
        Assert.Null(Tip(screen));
        Assert.True(Screen.Until(() => Tip(screen)?.TextContent == icon.AriaLabel));
        var tip = Assert.IsAssignableFrom<Element>(Tip(screen));
        Assert.True(tip.GetBoundingClientRect().Right <= screen.Root.GetBoundingClientRect().Right);

        MoveMouse(screen, Center(screen.Get("AttentionHeaderButton")));
        Assert.Null(Tip(screen));
        Assert.False(Screen.Until(() => Tip(screen) is not null, 500));

        MoveMouse(screen, Center(icon));
        Assert.True(Screen.Until(() => Tip(screen)?.TextContent == icon.AriaLabel));
    }

    [Fact]
    public void TouchOnIcon_CancelsMouseHoverAndDoesNotShowHint()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var screen = phone.Screen;
        var point = Center(screen.Get("MainTabsSearchButton"));
        MoveMouse(screen, point);
        screen.Touch(RawPointerEventType.Down, point);
        screen.Touch(RawPointerEventType.Move, point);
        Assert.False(Screen.Until(() => Tip(screen) is not null, 500));
        screen.Touch(RawPointerEventType.Up, point);
        Screen.Pump();
    }

    private static Element? Tip(Screen screen) => screen.Elements().SingleOrDefault(e => e.Role == Role.Tooltip);

    private static Point Center(Element element)
    {
        var box = element.GetBoundingClientRect();
        return new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2));
    }

    private static void MoveMouse(Screen screen, Point point)
    {
        var move = new RawPointerEvent(RawPointerEventType.Move, PointerType.Mouse, 0, point,
            PointerButtons.None, PointerButtons.None, KeyModifiers.None, screen.Now);
        screen.Window.SendPointer(in move);
        Screen.Pump();
    }
}
