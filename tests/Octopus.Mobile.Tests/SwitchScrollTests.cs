using AwAUI;
using AwAUI.Platform;
using Octopus.Mobile.Hosts;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>The new-session switches keep their painted thumb still while the sheet scrolls.</summary>
public sealed class SwitchScrollTests
{
    [Fact]
    public void New_session_switch_thumb_stays_put_while_the_sheet_scrolls()
    {
        using var phone = new Phone();
        var mac = phone.Workspace.Hosts[0];
        phone.Shell.ShowHost(mac);
        Phone.Settle();
        var host = phone.Model<HostViewModel>();
        host.OpenNewSessionCommand.Execute(null);
        Phone.Settle(1200);

        AssertThumbStays(phone, expectRight: false, fingerDelta: -96);

        host.NewSession.LaunchAsGui = true;
        Phone.Settle(1200);
        Assert.True(phone.Screen.Get("LaunchAsGuiSwitch").HasClass("on"));
        // The first drag already reached the end of the sheet, so the on-state drag goes back.
        AssertThumbStays(phone, expectRight: true, fingerDelta: 96);
    }

    private static void AssertThumbStays(Phone phone, bool expectRight, double fingerDelta)
    {
        var samples = new List<double> { ThumbCenter(phone) };
        AssertSide(samples[0], expectRight);

        var body = phone.Screen.Elements().First(e => e.HasClass("m-sheet-body"));
        var center = body.Center();
        var startTop = phone.Screen.Get("LaunchAsGuiSwitch").GetBoundingClientRect().Top;
        phone.Screen.Touch(RawPointerEventType.Down, center);
        Screen.Pump();
        samples.Add(ThumbCenter(phone));
        for (var step = 1; step <= 6; step++)
        {
            phone.Screen.Touch(RawPointerEventType.Move, new Point(center.X, (float)(center.Y + (fingerDelta * step / 6))));
            Screen.Pump();
            samples.Add(ThumbCenter(phone));
        }

        phone.Screen.Touch(RawPointerEventType.Up, new Point(center.X, (float)(center.Y + fingerDelta)));
        Phone.Settle(500);
        samples.Add(ThumbCenter(phone));

        var endTop = phone.Screen.Get("LaunchAsGuiSwitch").GetBoundingClientRect().Top;
        Assert.True(Math.Abs(endTop - startTop) > 8, $"The sheet did not scroll (switch top {startTop:0.#} -> {endTop:0.#}).");
        Assert.All(samples, centerX => AssertSide(centerX, expectRight));
        Assert.True(samples.Max() - samples.Min() < 1.5, $"Thumb jumped {samples.Min():0.##}..{samples.Max():0.##}.");
    }

    private static void AssertSide(double centerX, bool expectRight)
    {
        if (expectRight) Assert.True(centerX > 28, $"On thumb painted at {centerX:0.##}, expected the right side.");
        else Assert.True(centerX < 23, $"Off thumb painted at {centerX:0.##}, expected the left side.");
    }

    /// <summary>Painted thumb center, relative to the switch. Geometry alone missed the jump: the thumb box stayed put while the pixels moved.</summary>
    private static double ThumbCenter(Phone phone)
    {
        var toggle = phone.Screen.Get("LaunchAsGuiSwitch");
        using var frame = phone.Screen.Host.CaptureSnapshot(1f) ?? throw new Xunit.Sdk.XunitException("The page drew no frame.");
        var box = toggle.GetBoundingClientRect();
        var y = (int)Math.Round(box.Top + (box.Height / 2));
        var left = (int)Math.Floor(box.Left);
        var right = (int)Math.Ceiling(box.Right);
        var bestStart = -1;
        var bestLength = 0;
        var runStart = -1;
        for (var x = left; x <= right; x++)
        {
            var bright = x < right && IsThumb(frame.GetPixel(x, y));
            if (bright)
            {
                if (runStart < 0) runStart = x;
            }
            else if (runStart >= 0)
            {
                var length = x - runStart;
                if (length > bestLength)
                {
                    bestLength = length;
                    bestStart = runStart;
                }

                runStart = -1;
            }
        }

        Assert.True(bestLength >= 16, "The switch thumb was not painted.");
        return bestStart + (bestLength / 2.0) - box.Left;
    }

    private static bool IsThumb(Color pixel) =>
        pixel.R > 0.9f && pixel.G > 0.9f && pixel.B > 0.9f && pixel.A > 0.8f;
}
