using System.Reflection;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Render;
using AwAUI.UI;
using AwAUI.WebView;
using Octopus.App.Common;
using Octopus.App.Shell;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class ArcPopupSurfaceTests
{
    [Fact]
    public void AwArcPopupSurface_RunsArcMenuInAndPresenceGateArcMenuOut_WithManualClock()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var host = new PopupHarness
        {
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
            Side = "top",
            Origin = "bottom right",
        };

        using var mounted = session.MountNode(host, new Size(400, 300));
        mounted.Root.Clock = clock;
        mounted.Root.RunFrame();

        Assert.Null(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));

        // Open -> mounts with Arc menu-in/menu-out classes and starts CSS arc-menu-in animation.
        host.SetOpen(true, "First payload");
        mounted.Root.RunFrame();

        var popup = FindBySlot(mounted.Root.RootElement, "test-arc-popup");
        Assert.NotNull(popup);
        Assert.Equal("open", popup!.GetAttribute("data-state"));
        Assert.Equal("top", popup.GetAttribute("data-side"));
        Assert.Contains("animate-arc-menu-in", popup.ClassName ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("animate-arc-menu-out", popup.ClassName ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("First payload", CollectText(popup), StringComparison.Ordinal);

        var pipeline = Assert.IsType<RenderPipeline>(mounted.Root.Pipeline);
        Assert.Contains("arc-menu-in", popup.ComputedStyle!.AnimationName, StringComparer.Ordinal);
        var openAnim = pipeline.GetAnimationState(popup);
        Assert.NotNull(openAnim);
        Assert.NotEmpty(openAnim!.PendingFiniteMotion);

        // Advance partway through arc-menu-in, then close -> switches to data-state=closed, starts arc-menu-out,
        // and keeps cached payload mounted while the 130ms exit plays.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        mounted.Root.RunFrame();

        host.SetOpen(false, null);
        mounted.Root.RunFrame();

        var closingPopup = FindBySlot(mounted.Root.RootElement, "test-arc-popup");
        Assert.NotNull(closingPopup);
        Assert.Equal("closed", closingPopup!.GetAttribute("data-state"));
        Assert.Equal("true", closingPopup.GetAttribute("aria-hidden"));
        Assert.Contains("First payload", CollectText(closingPopup), StringComparison.Ordinal);
        Assert.Contains("arc-menu-out", closingPopup.ComputedStyle!.AnimationName, StringComparer.Ordinal);

        var closeAnim = pipeline.GetAnimationState(closingPopup);
        Assert.NotNull(closeAnim);
        Assert.NotEmpty(closeAnim!.PendingFiniteMotion);

        // Mid-exit (60ms < 130ms): still mounted.
        clock.Advance(TimeSpan.FromMilliseconds(60));
        mounted.Root.RunFrame();
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));

        // Past 130ms exit duration: PresenceGate finishes unmount cleanly.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        mounted.Root.RunFrame();
        mounted.Root.RunFrame();
        Assert.Null(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));
    }

    [Fact]
    public void AwArcPopupSurface_ReopeningMidExit_StaysMountedInOpenState()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var host = new PopupHarness
        {
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        };

        using var mounted = session.MountNode(host, new Size(400, 300));
        mounted.Root.Clock = clock;
        mounted.Root.RunFrame();

        host.SetOpen(true, "Menu A");
        mounted.Root.RunFrame();

        host.SetOpen(false, null);
        mounted.Root.RunFrame();

        clock.Advance(TimeSpan.FromMilliseconds(50));
        mounted.Root.RunFrame();
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));

        host.SetOpen(true, "Menu B");
        mounted.Root.RunFrame();

        clock.Advance(TimeSpan.FromMilliseconds(200));
        mounted.Root.RunFrame();

        var reopened = FindBySlot(mounted.Root.RootElement, "test-arc-popup");
        Assert.NotNull(reopened);
        Assert.Equal("open", reopened!.GetAttribute("data-state"));
        Assert.Contains("Menu B", CollectText(reopened), StringComparison.Ordinal);
    }

    [Fact]
    public void AwArcPopupSurface_SnapsImmediately_WhenMotionIsOff()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var host = new PopupHarness
        {
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Off,
        };

        using var mounted = session.MountNode(host, new Size(400, 300));
        mounted.Root.Clock = clock;
        mounted.Root.RunFrame();

        host.SetOpen(true, "Instant");
        mounted.Root.RunFrame();
        var popup = FindBySlot(mounted.Root.RootElement, "test-arc-popup");
        Assert.NotNull(popup);
        Assert.DoesNotContain("animate-arc-menu-in", popup!.ClassName ?? string.Empty, StringComparison.Ordinal);

        host.SetOpen(false, null);
        mounted.Root.RunFrame();
        Assert.Null(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));
    }

    [Fact]
    public void AwArcPopupSurface_UsePortal_MountsInOverlayRoot_RunsExitAnimation_AndTriggersWebViewAutoFreeze()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var backend = new HeadlessWebViewBackend();
        using var controller = new WebViewController { AutoFreezeOnOverlay = true };
        var host = new PortaledPopupOverWebViewHarness
        {
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
            Backend = backend,
            Controller = controller,
        };

        using var mounted = session.MountNode(host, new Size(600, 420));
        mounted.Root.Clock = clock;
        mounted.Root.RunFrame();
        session.PumpFrames(2);

        Assert.Empty(mounted.Root.Overlay.Layers);
        Assert.False(controller.IsAutoFrozenByOverlay);

        // Open portaled popup intersecting the WebView -> mounts in OverlayRoot and triggers AutoFreezeOnOverlay.
        host.SetOpen(true, "Portaled menu");
        mounted.Root.RunFrame();
        // Advance past arc-menu-in t=0 (opacity: 0) so overlay intersection sees the visible popup surface.
        clock.Advance(TimeSpan.FromMilliseconds(40));
        mounted.Root.RunFrame();
        session.PumpFrames(2);

        var popup = FindBySlot(mounted.Root.RootElement, "test-portal-popup");
        Assert.NotNull(popup);
        Assert.NotNull(mounted.Root.Overlay.LayerOf(popup));
        Assert.NotEmpty(mounted.Root.Overlay.Layers);
        Assert.Equal("open", popup!.GetAttribute("data-state"));
        Assert.True(controller.IsAutoFrozenByOverlay);

        // Close -> stays mounted in OverlayRoot while 130ms arc-menu-out runs, then unmounts cleanly and unfreezes WebView.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        mounted.Root.RunFrame();

        host.SetOpen(false, null);
        mounted.Root.RunFrame();

        var closingPopup = FindBySlot(mounted.Root.RootElement, "test-portal-popup");
        Assert.NotNull(closingPopup);
        Assert.NotNull(mounted.Root.Overlay.LayerOf(closingPopup));
        Assert.Equal("closed", closingPopup!.GetAttribute("data-state"));

        clock.Advance(TimeSpan.FromMilliseconds(60));
        mounted.Root.RunFrame();
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "test-portal-popup"));

        clock.Advance(TimeSpan.FromMilliseconds(140));
        mounted.Root.RunFrame();
        mounted.Root.RunFrame();
        session.PumpFrames(2);

        Assert.Null(FindBySlot(mounted.Root.RootElement, "test-portal-popup"));
        Assert.Empty(mounted.Root.Overlay.Layers);
        Assert.False(controller.IsAutoFrozenByOverlay);
    }

    [Fact]
    public void AwArcPopupSurface_CheckedSwitchThumb_DoesNotJumpLeft_OnSiblingRepaintsAfterEntrance()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var host = new SwitchInPopupHarness
        {
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        };

        using var mounted = session.MountNode(host, new Size(400, 300));
        mounted.Root.Clock = clock;
        var pipeline = Assert.IsType<RenderPipeline>(mounted.Root.Pipeline);
        typeof(RenderPipeline)
            .GetProperty("ReuseRootDisplayListBuffer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(pipeline, true);
        pipeline.BuildLayerTree = false;

        AwShellStyles.EnsureRegistered();
        session.ThemeService.Attach(mounted.Root);
        session.ThemeService.SetTheme("dark");
        session.ThemeService.SetDensity("compact");
        mounted.Root.RunFrame();

        // Open popup with Switch already checked, then pump 60Hz frames past arc-menu-in (580ms)
        // while a sibling overlay invalidates every frame (mirroring AwThemeSnowOverlay).
        host.SetState(open: true, isChecked: true);
        clock.Advance(TimeSpan.FromMilliseconds(16));
        mounted.Root.RunFrame();

        for (var i = 0; i < 45; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(16));
            host.BumpSibling();
            mounted.Root.RunFrame();
        }

        AssertCheckedThumbPaintedOnRight(mounted.Root, pipeline, session.Renderer);

        // Toggle OFF -> settle -> toggle ON -> settle past the 554ms thumb transition + sibling repaints.
        host.SetState(open: true, isChecked: false);
        for (var i = 0; i < 40; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(16));
            host.BumpSibling();
            mounted.Root.RunFrame();
        }

        host.SetState(open: true, isChecked: true);
        for (var i = 0; i < 45; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(16));
            host.BumpSibling();
            mounted.Root.RunFrame();
        }

        AssertCheckedThumbPaintedOnRight(mounted.Root, pipeline, session.Renderer);
    }

    private static void AssertCheckedThumbPaintedOnRight(UIRoot root, RenderPipeline pipeline, SoftwareRenderBackend backend)
    {
        var sw = FindBySlot(root.RootElement, "arc-switch");
        Assert.NotNull(sw);
        Assert.Equal("checked", sw!.GetAttribute("data-state"));

        var swRect = sw.GetBoundingClientRect();
        using var target = backend.CreateOffscreenTarget(new PixelSize(400, 300), 1f);
        target.Render(pipeline.Frame, new RenderOptions(Color.FromRgba(31, 31, 31, 255), null, null, null, pipeline.VisualSlots));
        var rgba = new byte[400 * 300 * 4];
        target.ReadPixels(new PixelRect(0, 0, 400, 300), rgba, PixelFormat.Rgba8888);

        var midY = Math.Clamp((int)Math.Round(swRect.Y + swRect.Height / 2f), 0, 299);
        var leftTrackX = Math.Clamp((int)Math.Round(swRect.X + 8f), 0, 399);
        var rightThumbX = Math.Clamp((int)Math.Round(swRect.X + swRect.Width - 8f), 0, 399);

        var leftR = rgba[(midY * 400 + leftTrackX) * 4];
        var rightR = rgba[(midY * 400 + rightThumbX) * 4];

        // In dark mode a checked switch has a bright track (~232) on the left and dark thumb (~20) on the right.
        Assert.True(leftR > 180, $"Expected bright checked track on left (x={leftTrackX}), got R={leftR}.");
        Assert.True(rightR < 60, $"Expected dark checked thumb on right (x={rightThumbX}), got R={rightR}.");
    }

    private sealed partial class SwitchInPopupHarness : Component
    {
        private bool _open;
        private bool _checked = true;
        private readonly SiblingTickerStub _sibling = new();

        public UIClock? ClockOverride { get; set; }
        public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

        public void SetState(bool open, bool isChecked)
        {
            _open = open;
            _checked = isChecked;
            Invalidate();
        }

        public void BumpSibling() => _sibling.Bump();

        protected override Node Build() => new Div
        {
            Style = "position: relative; width: 400px; height: 300px;",
            Children =
            [
                _sibling,
                new AwArcPopupSurface
                {
                    Key = "workbench-plugin-popover",
                    Present = _open,
                    Class = "octopus-plugin-popover",
                    Side = "bottom",
                    Origin = "top right",
                    Slot = "test-switch-popup",
                    Style = "position: absolute; top: 40px; left: 20px; width: 320px;",
                    ClockOverride = ClockOverride,
                    MotionLevelOverride = MotionLevelOverride,
                    Children =
                    [
                        new Div
                        {
                            Class = "octopus-plugin-popover-body",
                            Children =
                            [
                                new Div
                                {
                                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between;",
                                    Children =
                                    [
                                        new Text("Composer Snow"),
                                        new Switch
                                        {
                                            Key = "cs:pop:enabled",
                                            Checked = _checked,
                                        },
                                    ],
                                },
                            ],
                        },
                    ],
                },
            ],
        };
    }

    private sealed partial class SiblingTickerStub : Component
    {
        private int _frame;

        public void Bump()
        {
            _frame++;
            Invalidate();
        }

        protected override Node Build() => new Div
        {
            Style = $"position: absolute; bottom: 0; left: {_frame % 200}px; width: 4px; height: 4px; background-color: #ffffff; pointer-events: none;",
        };
    }

    private sealed partial class PopupHarness : Component
    {
        private bool _open;
        private string? _payload;

        public UIClock? ClockOverride { get; set; }
        public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }
        public string Side { get; set; } = "bottom";
        public string? Origin { get; set; }

        public void SetOpen(bool open, string? payload)
        {
            _open = open;
            _payload = payload;
            Invalidate();
        }

        protected override Node Build()
        {
            var children = new NodeList();
            if (_open && _payload is not null)
            {
                children.Add(new Text(_payload));
            }

            return new Div
            {
                Style = "position: relative; width: 400px; height: 300px;",
                Children =
                [
                    new AwArcPopupSurface
                    {
                        Key = "harness-popup",
                        Present = _open,
                        Side = Side,
                        Origin = Origin,
                        Slot = "test-arc-popup",
                        Style = "position: absolute; top: 40px; left: 20px; width: 180px; height: 60px;",
                        ClockOverride = ClockOverride,
                        MotionLevelOverride = MotionLevelOverride,
                        Children = children,
                    },
                ],
            };
        }
    }

    private sealed partial class PortaledPopupOverWebViewHarness : Component
    {
        private bool _open;
        private string? _payload;

        public UIClock? ClockOverride { get; set; }
        public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }
        public WebViewBackend? Backend { get; set; }
        public WebViewController? Controller { get; set; }

        public void SetOpen(bool open, string? payload)
        {
            _open = open;
            _payload = payload;
            Invalidate();
        }

        protected override Node Build()
        {
            var children = new NodeList();
            if (_open && _payload is not null)
            {
                children.Add(new Text(_payload));
            }

            return new Div
            {
                Style = "position: relative; width: 600px; height: 420px;",
                Children =
                [
                    new WebView
                    {
                        AutoFreezeOnOverlay = true,
                        Controller = Controller,
                        Backend = Backend,
                        Source = new Uri("https://octoterm.si/"),
                        Style = "width: 600px; height: 420px;",
                    },
                    new AwArcPopupSurface
                    {
                        Key = "harness-portal-popup",
                        Present = _open,
                        UsePortal = true,
                        PortalZOrder = 48,
                        Side = "bottom",
                        Origin = "top left",
                        Slot = "test-portal-popup",
                        Style = "position: absolute; top: 40px; left: 20px; width: 220px; height: 120px; background-color: #222222;",
                        ClockOverride = ClockOverride,
                        MotionLevelOverride = MotionLevelOverride,
                        Children = children,
                    },
                ],
            };
        }
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        for (var i = 0; i < root.ElementChildren.Count; i++)
        {
            var found = FindBySlot(root.ElementChildren[i], slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string CollectText(Element element)
    {
        var sb = new System.Text.StringBuilder();
        AppendText(element, sb);
        return sb.ToString();
    }

    private static void AppendText(Element element, System.Text.StringBuilder sb)
    {
        if (!string.IsNullOrEmpty(element.TextContent))
        {
            sb.Append(element.TextContent);
        }

        for (var i = 0; i < element.Children.Count; i++)
        {
            AppendText(element.Children[i], sb);
        }
    }
}
