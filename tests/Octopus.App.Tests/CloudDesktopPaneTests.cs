using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Runtime;
using Octopus.App.Sidebar;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Plugins.Security;
using Octopus.Remote.Client;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.RemoteDesktop.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudDesktopPaneTests
{
    // Valid 4x4 red RGB(220, 40, 60) baseline JPEG (standard DHT/DQT tables) for verifying real AwAUI.Imaging.JpegCodec decoding.
    private static readonly byte[] FourByFourRedJpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAASABIAAD/4QBMRXhpZgAATU0AKgAAAAgAAYdpAAQAAAABAAAAGgAAAAAAA6ABAAMAAAABAAEAAKACAAQAAAABAAAABKADAAQAAAAB" +
        "AAAABAAAAAD/7QA4UGhvdG9zaG9wIDMuMAA4QklNBAQAAAAAAAA4QklNBCUAAAAAABDUHYzZjwCyBOmACZjs+EJ+/8AAEQgABAAEAwEiAAIRAQMRAf/EAB8A" +
        "AAEFAQEBAQEBAAAAAAAAAAABAgMEBQYHCAkKC//EALUQAAIBAwMCBAMFBQQEAAABfQECAwAEEQUSITFBBhNRYQcicRQygZGhCCNCscEVUtHwJDNicoIJChYX" +
        "GBkaJSYnKCkqNDU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6g4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfI" +
        "ycrS09TV1tfY2drh4uPk5ebn6Onq8fLz9PX29/j5+v/EAB8BAAMBAQEBAQEBAQEAAAAAAAABAgMEBQYHCAkKC//EALURAAIBAgQEAwQHBQQEAAECdwABAgMR" +
        "BAUhMQYSQVEHYXETIjKBCBRCkaGxwQkjM1LwFWJy0QoWJDThJfEXGBkaJicoKSo1Njc4OTpDREVGR0hJSlNUVVZXWFlaY2RlZmdoaWpzdHV2d3h5eoKDhIWG" +
        "h4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uLj5OXm5+jp6vLz9PX29/j5+v/bAEMAAgICAgICAwICAwQDAwMEBQQE" +
        "BAQFBwUFBQUFBwgHBwcHBwcICAgICAgICAoKCgoKCgsLCwsLDQ0NDQ0NDQ0NDf/bAEMBAgICAwMDBgMDBg0JBwkNDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0N" +
        "DQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDf/dAAQAAf/aAAwDAQACEQMRAD8A+f6KKK/Lz/WA/9k=");

    [Fact]
    public void RemoteDesktopSession_DecodeTightJpeg_DecodesRealJpegViaAwAuiImaging()
    {
        var rowsWritten = 0;
        byte r = 0, g = 0, b = 0, a = 0;
        var ok = RemoteDesktopSession.DecodeTightJpeg(FourByFourRedJpeg, expectedWidth: 4, expectedHeight: 4, (rowIdx, rgbaRow) =>
        {
            Assert.Equal(rowsWritten, rowIdx);
            Assert.Equal(16, rgbaRow.Length);
            if (rowIdx == 0)
            {
                r = rgbaRow[0];
                g = rgbaRow[1];
                b = rgbaRow[2];
                a = rgbaRow[3];
            }

            rowsWritten++;
        });

        Assert.True(ok);
        Assert.Equal(4, rowsWritten);
        // Verify exact RGBA8888 channel order (red pixel ~(220, 40, 60, 255), NOT swapped BGRA!)
        Assert.True(r > 200, $"Expected red > 200, got {r}");
        Assert.True(g < 65, $"Expected green < 65, got {g}");
        Assert.True(b < 85, $"Expected blue < 85, got {b}");
        Assert.Equal(255, a);
    }

    [Fact]
    public void SharedBotWorkspace_ShowsCloudDesktopRightPane_ForAllCloudBots_WithTrafficNotice()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using var session = AwTestApp.Fresh();

            var nonCloudBot = new BotDefinition
            {
                Id = "bot-mac",
                Name = "Mac Mini Bot",
                HostDeviceKey = "dev-mac-mini",
            };
            using (var nonCloudHandle = session.MountNode(
                new AwSharedBotWorkspaceView { Bot = nonCloudBot, CloudTargetOverride = CloudBotTarget.NotCloud },
                new Size(1200, 760)))
            {
                var root = FindBySlot(nonCloudHandle.Root.RootElement, "shared-bot-workspace");
                Assert.NotNull(root);
                Assert.Equal("false", root.GetAttribute("data-cloud"));
                Assert.Null(FindBySlot(nonCloudHandle.Root.RootElement, "cloud-desktop-pane"));
            }

            var cloudBot = new BotDefinition
            {
                Id = "bot-cloud",
                Name = "Cloud Assistant",
                HostDeviceKey = "cloud:cm_1234",
            };

            // Free tier cloud bot: no upgrade gate; renders connect view and traffic metering notice.
            var freeTarget = new CloudBotTarget(
                IsCloud: true,
                HostDeviceId: "dev-cloud-free",
                MachineId: "cm_free",
                TeamId: null,
                DesktopEnabled: false,
                IsHibernated: false,
                CloudState: "running");
            using (var freeHandle = session.MountNode(
                new AwSharedBotWorkspaceView { Bot = cloudBot, CloudTargetOverride = freeTarget },
                new Size(1280, 760)))
            {
                var pane = FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-pane");
                Assert.NotNull(pane);
                Assert.Equal("true", pane.GetAttribute("data-entitled"));
                Assert.Null(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-upgrade-gate"));
                Assert.NotNull(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-disconnected"));
                Assert.NotNull(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-traffic-notice"));
                Assert.NotNull(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-splitter"));
            }

            // Hibernated cloud bot: renders wake/connect card with toggle button and traffic notice.
            var paidTarget = new CloudBotTarget(
                IsCloud: true,
                HostDeviceId: "dev-cloud-pro",
                MachineId: "cm_pro",
                TeamId: null,
                DesktopEnabled: true,
                IsHibernated: true,
                CloudState: "hibernated");
            using (var paidHandle = session.MountNode(
                new AwSharedBotWorkspaceView { Bot = cloudBot, CloudTargetOverride = paidTarget },
                new Size(1280, 760)))
            {
                var pane = FindBySlot(paidHandle.Root.RootElement, "cloud-desktop-pane");
                Assert.NotNull(pane);
                Assert.Equal("true", pane.GetAttribute("data-entitled"));
                Assert.NotNull(FindBySlot(paidHandle.Root.RootElement, "cloud-desktop-disconnected"));
                Assert.NotNull(FindBySlot(paidHandle.Root.RootElement, "cloud-desktop-traffic-notice"));
                Assert.NotNull(FindBySlot(paidHandle.Root.RootElement, "remote-bot-cloud-desktop-toggle"));
            }
        }
        finally
        {
            AppLangResources.SetLanguage(previousLang);
        }
    }

    [Fact]
    public void BotRightPanel_ShowsFloatingDesktopTriggerInHome_WhenActiveDeviceIsOctopusCloud_AndHidesForLocal()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using var session = AwTestApp.Fresh();

            var bot = new BotDefinition
            {
                Id = "bot-1",
                Name = "Bot",
                HostDeviceKey = "local",
            };

            var localDevice = new AwDeviceEntry("local", "Mac mini", "本地", AwDeviceKind.Local, AwDeviceConnectionStatus.Online);
            using (var localHandle = session.MountNode(
                new AwBotRightPanelView { Bot = bot, ActiveDevice = localDevice },
                new Size(360, 760)))
            {
                var panel = FindBySlot(localHandle.Root.RootElement, "bot-right-panel");
                Assert.NotNull(panel);
                Assert.Equal("false", panel.GetAttribute("data-cloud"));
                Assert.Null(FindBySlot(localHandle.Root.RootElement, "bot-tab-desktop"));
                Assert.Null(FindBySlot(localHandle.Root.RootElement, "bot-cloud-desktop-trigger"));
            }

            CloudBotTarget? requestedTarget = null;
            var cloudDevice = new AwDeviceEntry("cloud:cm_pro", "Octopus Cloud", "运行中", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running");
            using (var cloudHandle = session.MountNode(
                new AwBotRightPanelView
                {
                    Bot = bot,
                    ActiveDevice = cloudDevice,
                    OnOpenCloudDesktopRequested = t => requestedTarget = t,
                },
                new Size(460, 760)))
            {
                var panel = FindBySlot(cloudHandle.Root.RootElement, "bot-right-panel");
                Assert.NotNull(panel);
                Assert.Equal("true", panel.GetAttribute("data-cloud"));
                Assert.Null(FindBySlot(cloudHandle.Root.RootElement, "bot-tab-desktop"));
                var trigger = FindBySlot(cloudHandle.Root.RootElement, "bot-cloud-desktop-trigger");
                Assert.NotNull(trigger);
                cloudHandle.Click(trigger);
                session.PumpFrames();
                Assert.NotNull(requestedTarget);
                Assert.True(requestedTarget!.IsCloud);
            }
        }
        finally
        {
            AppLangResources.SetLanguage(previousLang);
        }
    }

    [Theory]
    [InlineData("cloud-host-1", true)]
    [InlineData("cloud-host-2", false)]
    public void BotRightPanel_shows_the_desktop_trigger_only_for_the_cloud_device_the_bot_runs_on(string activeDeviceId, bool shown)
    {
        using var session = AwTestApp.Fresh();
        var bot = new BotDefinition { Id = "bot-1", Name = "Bot", HostDeviceKey = "remote:cloud-host-1" };
        var device = new AwDeviceEntry(activeDeviceId, "Octopus Cloud", "Running", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running");

        using var handle = session.MountNode(new AwBotRightPanelView { Bot = bot, ActiveDevice = device }, new Size(460, 760));

        Assert.Null(FindBySlot(handle.Root.RootElement, "bot-tab-desktop"));
        Assert.Equal(shown, FindBySlot(handle.Root.RootElement, "bot-cloud-desktop-trigger") is not null);
    }

    [Fact]
    public void FloatingCloudDesktopWindow_RendersAsInWindowPopup_AndSupportsMaximizeAndClose()
    {
        using var session = AwTestApp.Fresh();
        var closed = false;
        var target = new CloudBotTarget(
            IsCloud: true,
            HostDeviceId: "dev-cloud-float",
            MachineId: "cm_float",
            TeamId: null,
            DesktopEnabled: true,
            IsHibernated: false,
            CloudState: "running");

        using var handle = session.MountNode(
            new AwFloatingCloudDesktopWindow
            {
                Target = target,
                OnClose = () => closed = true,
            },
            new Size(1280, 800));

        var floating = FindBySlot(handle.Root.RootElement, "cloud-desktop-floating-window");
        Assert.NotNull(floating);
        Assert.Equal("false", floating.GetAttribute("data-maximized"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "cloud-desktop-pane"));

        // Arc buttons own their data-slot. Locate the actual controls by their localized titles.
        var maxBtn = handle.FindByAttribute("title", AppLangResources.Get(AppLangResourceKind.CloudDesktopMaximize));
        Assert.NotNull(maxBtn);
        handle.Click(maxBtn);
        session.PumpFrames();
        floating = FindBySlot(handle.Root.RootElement, "cloud-desktop-floating-window");
        Assert.Equal("true", floating?.GetAttribute("data-maximized"));

        var closeBtn = handle.FindByAttribute("title", AppLangResources.Get(AppLangResourceKind.CloudDesktopHide));
        Assert.NotNull(closeBtn);
        handle.Click(closeBtn);
        session.PumpFrames();
        Assert.True(closed);
    }

    [Fact]
    public void RemoteDesktopSurface_ReleaseSupersedesAQueuedDragMove()
    {
        using var session = AwTestApp.Fresh();
        var client = new FakeDesktopClient();
        client.Framebuffer.Resize(800, 600);
        using var handle = session.MountNode(new RemoteDesktopSurface { Client = client }, new Size(800, 600));
        Send(RawPointerEventType.Down, 20, PointerButtons.Left);
        Send(RawPointerEventType.Move, 100, PointerButtons.Left);
        Send(RawPointerEventType.Move, 200, PointerButtons.Left);
        Send(RawPointerEventType.Up, 300, PointerButtons.None);
        session.PumpFrames();
        var released = client.SnapshotEvents();
        Assert.Contains("pointer:20:1", released);
        Assert.Equal("pointer:300:0", released[^1]);

        // Give the trailing-edge timer time to fire. It must not warp the pointer back to the last drag event.
        Thread.Sleep(50);
        session.PumpFrames();
        Assert.Equal(released, client.SnapshotEvents());

        void Send(RawPointerEventType type, int x, PointerButtons buttons)
        {
            var changed = type == RawPointerEventType.Move ? PointerButtons.None : PointerButtons.Left;
            var raw = new RawPointerEvent(type, PointerType.Mouse, 1, new Point(x, 50), changed, buttons, KeyModifiers.None,
                TimeSpan.FromMilliseconds(x));
            handle.Window.SendPointer(in raw);
        }
    }

    [Fact]
    public void RemoteDesktopSurface_CmdPaste_SyncsLocalClipboardBeforeInjectingCtrlV_AndMapsCmdCopy()
    {
        using var session = AwTestApp.Fresh();
        var fakeClient = new FakeDesktopClient();
        var surface = new RemoteDesktopSurface
        {
            Client = fakeClient,
            MapMetaShortcutsToControl = true,
            ReadLocalClipboardTextAsync = () => Task.FromResult<string?>("hello from mac clipboard"),
        };

        using var handle = session.MountNode(surface, new Size(800, 600));
        var drawingElement = handle.Root.RootElement.Children[0];
        drawingElement.Focus();
        session.PumpFrames();

        // Dispatch Cmd+V: should push clipboard text first, then send ControlL + 'v' down/up.
        handle.Window.TypeKey(PhysicalKey.KeyV, KeyModifiers.Meta);

        WaitUntil(() => fakeClient.SnapshotEvents().Any(static e => e == "key:up:118"), TestContext.Current.CancellationToken);

        var pasteEvents = fakeClient.SnapshotEvents();
        var clipIdx = Array.FindIndex(pasteEvents, static e => e == "clip:hello from mac clipboard");
        var ctrlDownIdx = Array.FindIndex(pasteEvents, static e => e == $"key:down:{RfbKeySyms.ControlL}");
        var vDownIdx = Array.FindIndex(pasteEvents, static e => e == "key:down:118");
        Assert.True(clipIdx >= 0, "Expected local clipboard text to be synced to remote.");
        Assert.True(ctrlDownIdx > clipIdx, "Expected clipboard sync to complete before Ctrl+V is injected.");
        Assert.True(vDownIdx > ctrlDownIdx, "Expected 'v' key down after ControlL key down.");

        // Dispatch Cmd+C: should map to ControlL + 'c' on remote Linux desktop.
        fakeClient.ClearEvents();
        handle.Window.TypeKey(PhysicalKey.KeyC, KeyModifiers.Meta);

        WaitUntil(() => fakeClient.SnapshotEvents().Any(static e => e == "key:up:99"), TestContext.Current.CancellationToken);
        var copyEvents = fakeClient.SnapshotEvents();
        Assert.Contains($"key:down:{RfbKeySyms.ControlL}", copyEvents);
        Assert.Contains("key:down:99", copyEvents);
    }

    private static void WaitUntil(Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(10);
        }

        Assert.True(condition(), "Timed out waiting for desktop surface event.");
    }

    private sealed class FakeDesktopClient : IDesktopClient
    {
        private readonly List<string> _events = [];

        public string[] SnapshotEvents()
        {
            lock (_events) return [.. _events];
        }

        public void ClearEvents()
        {
            lock (_events) _events.Clear();
        }

        public RfbFramebuffer Framebuffer { get; } = new();
        public string DesktopName => "Fake";
        public string ProtocolName => "odp2";
        public bool SupportsRemoteResize => false;
        public bool SupportsRichClipboard => true;
        public bool IsDisconnected => false;
        public string? DisconnectReason => null;

        public event Action? FrameUpdated { add { } remove { } }
        public event Action<int, int>? DesktopResized { add { } remove { } }
        public event Action<string>? ServerClipboardReceived { add { } remove { } }
        public event Action<byte[]>? ServerClipboardImageReceived { add { } remove { } }
        public event Action<DesktopAudioPacket>? AudioPacketReceived { add { } remove { } }
        public event Action<string?>? Disconnected { add { } remove { } }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendPointerEventAsync(int x, int y, byte buttonMask, CancellationToken cancellationToken = default)
        {
            lock (_events) _events.Add($"pointer:{x}:{buttonMask}");
            return Task.CompletedTask;
        }

        public Task SendKeyEventAsync(uint keySym, bool down, CancellationToken cancellationToken = default)
        {
            lock (_events) _events.Add($"key:{(down ? "down" : "up")}:{keySym}");
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
        {
            lock (_events) _events.Add($"text:{text}");
            return Task.CompletedTask;
        }

        public Task SendClientCutTextAsync(string text, CancellationToken cancellationToken = default)
        {
            lock (_events) _events.Add($"clip:{text}");
            return Task.CompletedTask;
        }

        public Task SendClientClipboardImageAsync(byte[] pngBytes, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RequestDesktopSizeAsync(int width, int height, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void Cloud_services_owned_by_the_runtime_are_reachable_from_the_container()
    {
        using var session = AwTestApp.Fresh();
        AwAppHost.Reset();
        AwAppHost.PlatformBackend = null;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
        };
        try
        {
            _ = AwAppHost.Get<RelayAccess>();
            using var runtime = AwAppHost.Get<AwWorkbenchRuntime>();

            var services = AwAppHost.TryGetExisting<AwCloudServices>();

            Assert.NotNull(services);
            Assert.NotNull(services.AutoStart);
            Assert.Same(runtime.CloudAutoStartService, services.AutoStart);
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
        }
    }

    [Fact]
    public void CloudDesktopPane_FormatDisconnectError_LocalizesRawStreamCloseAndPreservesSpecificErrors()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.CloudDesktopConnectionLost),
                AwCloudDesktopPaneView.FormatDisconnectError("ODP stream closed by peer.", DesktopStreamCloseKind.ConnectionLost));
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.CloudDesktopStreamEnded),
                AwCloudDesktopPaneView.FormatDisconnectError("ODP stream closed by peer.", DesktopStreamCloseKind.RemoteStreamEnded));
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.CloudDesktopConnectionLost),
                AwCloudDesktopPaneView.FormatDisconnectError("RFB stream closed by peer.", DesktopStreamCloseKind.None));
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.CloudDesktopConnectionLost),
                AwCloudDesktopPaneView.FormatDisconnectError("The connection was closed.", DesktopStreamCloseKind.None));
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.CloudDesktopConnectionLost),
                AwCloudDesktopPaneView.FormatDisconnectError("The channel is closed.", DesktopStreamCloseKind.ConnectionLost));
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.CloudDesktopConnectionLost),
                AwCloudDesktopPaneView.FormatDisconnectError("Desktop relay closed.", DesktopStreamCloseKind.ConnectionLost));
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.CloudDesktopConnectionLost),
                AwCloudDesktopPaneView.FormatDisconnectError("The connection timed out while sending.", DesktopStreamCloseKind.ConnectionLost));
            Assert.Equal(
                "Xvnc failed to start on display :1.",
                AwCloudDesktopPaneView.FormatDisconnectError("Xvnc failed to start on display :1.", DesktopStreamCloseKind.None));
        }
        finally
        {
            AppLangResources.SetLanguage(previousLang);
        }
    }

    [Fact]
    public async Task CloudDesktopPane_AutoReconnects_WhenOdpStreamClosesUnexpectedly_WhileHostRemainsOnline()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fakeHost = new FakeOdpRemoteHost(closeFirstSessionAfterHello: true, failAllAttachesAfterFirst: false);
        await using var hostClient = await fakeHost.ConnectAsync(ct);

        using var testApp = AwTestApp.Fresh();
        var target = new CloudBotTarget(
            IsCloud: true,
            HostDeviceId: fakeHost.HostId,
            MachineId: "cm_reconnect",
            TeamId: null,
            DesktopEnabled: true,
            IsHibernated: false,
            CloudState: "running");

        using var handle = testApp.MountNode(
            new AwCloudDesktopPaneView
            {
                Target = target,
                Client = hostClient,
                AutoReconnectDelaysMs = [20, 20],
            },
            new Size(900, 600));

        WaitUntil(() =>
        {
            testApp.PumpFrames();
            var pane = FindBySlot(handle.Root.RootElement, "cloud-desktop-pane");
            return fakeHost.AttachCount >= 2 && pane?.GetAttribute("data-connected") == "true";
        }, ct);

        Assert.Equal(2, fakeHost.AttachCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "cloud-desktop-stage"));
    }

    [Fact]
    public async Task CloudDesktopPane_FallsBackToParentTunnel_WhenDedicatedLaneDrops()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fakeHost = new FakeOdpRemoteHost(
            closeFirstSessionAfterHello: false,
            failAllAttachesAfterFirst: false,
            enableDedicatedLane: true,
            dropDedicatedLaneAfterHello: true);
        await using var hostClient = await fakeHost.ConnectAsync(ct);

        using var testApp = AwTestApp.Fresh();
        var target = new CloudBotTarget(
            IsCloud: true,
            HostDeviceId: fakeHost.HostId,
            MachineId: "cm_fallback",
            TeamId: null,
            DesktopEnabled: true,
            IsHibernated: false,
            CloudState: "running");

        using var handle = testApp.MountNode(
            new AwCloudDesktopPaneView
            {
                Target = target,
                Client = hostClient,
                AutoReconnectDelaysMs = [10, 10],
            },
            new Size(900, 600));

        WaitUntil(() =>
        {
            testApp.PumpFrames();
            var pane = FindBySlot(handle.Root.RootElement, "cloud-desktop-pane");
            return fakeHost.ParentAttachCount >= 1 && pane?.GetAttribute("data-connected") == "true";
        }, ct);

        Assert.Equal(1, fakeHost.DedicatedLaneAttachCount);
        Assert.Equal(1, fakeHost.ParentAttachCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "cloud-desktop-stage"));
    }

    [Fact]
    public async Task CloudDesktopPane_ShowsLocalizedError_WhenAutoReconnectExhausts()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using var fakeHost = new FakeOdpRemoteHost(closeFirstSessionAfterHello: true, failAllAttachesAfterFirst: true);
            await using var hostClient = await fakeHost.ConnectAsync(ct);

            using var testApp = AwTestApp.Fresh();
            var target = new CloudBotTarget(
                IsCloud: true,
                HostDeviceId: fakeHost.HostId,
                MachineId: "cm_exhaust",
                TeamId: null,
                DesktopEnabled: true,
                IsHibernated: false,
                CloudState: "running");

            using var handle = testApp.MountNode(
                new AwCloudDesktopPaneView
                {
                    Target = target,
                    Client = hostClient,
                    AutoReconnectDelaysMs = [10, 10],
                },
                new Size(900, 600));

            WaitUntil(() =>
            {
                testApp.PumpFrames();
                return fakeHost.AttachCount >= 3
                    && FindBySlot(handle.Root.RootElement, "cloud-desktop-disconnected") is not null;
            }, ct);

            var disconnectedText = CollectText(FindBySlot(handle.Root.RootElement, "cloud-desktop-disconnected")!);
            Assert.DoesNotContain("ODP stream closed by peer.", disconnectedText, StringComparison.Ordinal);
            Assert.Contains(
                AppLangResources.Get(AppLangResourceKind.CloudDesktopStreamEnded),
                disconnectedText,
                StringComparison.Ordinal);
        }
        finally
        {
            AppLangResources.SetLanguage(previousLang);
        }
    }

    private sealed class FakeOdpRemoteHost : IDisposable
    {
        private readonly DeviceIdentity _host = DeviceIdentity.Create();
        private readonly DeviceIdentity _device = DeviceIdentity.Create();
        private readonly bool _closeFirstSessionAfterHello;
        private readonly bool _failAllAttachesAfterFirst;
        private readonly bool _enableDedicatedLane;
        private readonly bool _dropDedicatedLaneAfterHello;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _serverTasks = [];
        private int _attachCount;
        private int _parentAttachCount;
        private int _dedicatedLaneAttachCount;

        public FakeOdpRemoteHost(
            bool closeFirstSessionAfterHello,
            bool failAllAttachesAfterFirst,
            bool enableDedicatedLane = false,
            bool dropDedicatedLaneAfterHello = false)
        {
            _closeFirstSessionAfterHello = closeFirstSessionAfterHello;
            _failAllAttachesAfterFirst = failAllAttachesAfterFirst;
            _enableDedicatedLane = enableDedicatedLane;
            _dropDedicatedLaneAfterHello = dropDedicatedLaneAfterHello;
        }

        public string HostId => _host.Id;
        public int AttachCount => Volatile.Read(ref _attachCount);
        public int ParentAttachCount => Volatile.Read(ref _parentAttachCount);
        public int DedicatedLaneAttachCount => Volatile.Read(ref _dedicatedLaneAttachCount);

        public async Task<RemoteHostClient> ConnectAsync(CancellationToken ct)
        {
            var (deviceTransport, hostTransport) = InMemoryTransport.CreatePair();
            _serverTasks.Add(ServeAsync(hostTransport, isDedicatedLane: false, _stop.Token));
            var client = await RemoteHostClient.ConnectAsync(
                deviceTransport,
                _device,
                new DeviceDescription("Controller", DeviceKind.Desktop),
                PeerExpectation.Paired(_host.PublicKey),
                new HelloMessage(),
                cancellationToken: ct);
            if (_enableDedicatedLane)
            {
                client.DesktopDialer = async laneCt =>
                {
                    var (laneDevice, laneHost) = InMemoryTransport.CreatePair();
                    lock (_serverTasks) _serverTasks.Add(ServeAsync(laneHost, isDedicatedLane: true, _stop.Token));
                    var lane = await RemoteHostClient.ConnectAsync(
                        laneDevice,
                        _device,
                        new DeviceDescription("Controller", DeviceKind.Desktop),
                        PeerExpectation.Paired(_host.PublicKey),
                        new HelloMessage(),
                        cancellationToken: laneCt);
                    return (lane, lane);
                };
            }

            return client;
        }

        private async Task ServeAsync(IMessageTransport transport, bool isDedicatedLane, CancellationToken ct)
        {
            var channel = await SecureChannel.AcceptAsync(
                transport,
                _host,
                new DeviceDescription("Cloud", DeviceKind.Cloud),
                new AllowPairedDoor(_device.PublicKey),
                ct);
            await using var connection = new RemoteConnection(channel);
            RemoteHello.Answer(connection, new HelloMessage { HostInfo = new HostInfoMessage { Name = "Cloud" } });
            var json = RemoteJsonContext.Default;
            connection.Handle(RemoteMethods.DesktopAttach, json.DesktopAttachMessage, json.DesktopAttachResultMessage, (request, handlerCt) =>
            {
                _ = handlerCt;
                var n = Interlocked.Increment(ref _attachCount);
                if (isDedicatedLane) Interlocked.Increment(ref _dedicatedLaneAttachCount);
                else Interlocked.Increment(ref _parentAttachCount);
                _ = Task.Run(async () =>
                {
                    if (n > 1 && _failAllAttachesAfterFirst)
                    {
                        await Task.Delay(10, ct);
                        await connection.SendDataAsync(FrameType.StreamEnd, request.Channel, new byte[] { 0 }.AsMemory(), ct);
                        return;
                    }

                    using var encoder = new OdpEncoder(64);
                    using var hello = new MemoryStream();
                    await encoder.WriteServerHelloAsync(
                        hello,
                        640,
                        480,
                        "Cloud",
                        OdpCapabilities.TileCache | OdpCapabilities.ZlibTile | OdpCapabilities.FrameAck,
                        ct);
                    await connection.SendDataAsync(FrameType.StreamData, request.Channel, hello.ToArray().AsMemory(), ct);
                    if (isDedicatedLane && _dropDedicatedLaneAfterHello)
                    {
                        await Task.Delay(25, ct);
                        await connection.DisposeAsync();
                        return;
                    }

                    if (n == 1 && _closeFirstSessionAfterHello)
                    {
                        await Task.Delay(30, ct);
                        await connection.SendDataAsync(FrameType.StreamEnd, request.Channel, new byte[] { 0 }.AsMemory(), ct);
                    }
                }, CancellationToken.None);

                return Task.FromResult(new DesktopAttachResultMessage
                {
                    SessionId = $"desk-{n}",
                    Width = 640,
                    Height = 480,
                    ChromeRunning = true,
                    Protocol = "odp2",
                });
            });
            connection.Handle(RemoteMethods.DesktopDetach, json.DesktopDetachMessage, json.Nothing, (_, _) => Task.FromResult(new Nothing()));
            connection.Start();
            try { await connection.Completion.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        public void Dispose()
        {
            _stop.Cancel();
            Task[] tasks;
            lock (_serverTasks) tasks = [.. _serverTasks];
            try { Task.WhenAll(tasks).Wait(TimeSpan.FromSeconds(3)); } catch { }
            _stop.Dispose();
            _device.Dispose();
            _host.Dispose();
        }

        private sealed class AllowPairedDoor(DevicePublicKey allowed) : IAcceptPolicy
        {
            public AcceptDecision Decide(PeerOffer offer) =>
                offer.Key.Equals(allowed) ? AcceptDecision.Accept : AcceptDecision.Reject(HandshakeStatus.UnknownDevice);
        }
    }

    private static string CollectText(Element element)
    {
        var sb = new System.Text.StringBuilder();
        Append(element);
        return sb.ToString();

        void Append(Element node)
        {
            if (node is TextElement text && !string.IsNullOrEmpty(text.Content))
            {
                sb.Append(text.Content);
            }

            foreach (var child in node.Children)
            {
                Append(child);
            }
        }
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }
}
