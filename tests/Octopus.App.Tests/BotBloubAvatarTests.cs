using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Dialogs;
using Octopus.App.Settings;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotBloubAvatarTests
{
    [Fact]
    public void AwBotAvatarView_renders_BloubBot_pixels_across_all_materials_and_states()
    {
        using var session = AwTestApp.Fresh();
        AwBotsStyles.EnsureRegistered();

        var materials = new[] { "flat", "plush", "sticker", "matrix" };
        foreach (var material in materials)
        {
            var spec = new BotAvatarSpec("octopus", material, "smile", "orange", "#fe6a10");
            var view = new AwBotAvatarView
            {
                BotId = "bot-" + material,
                Name = "Octopus",
                Color = spec.ColorHex,
                Icon = spec.FormatIcon(),
                Size = 64f,
                Status = material == "matrix" ? "paused" : "running",
                Animate = false,
            };

            using var handle = session.MountNode(view, new Size(96, 96));
            session.PumpFrames(2);

            var host = FindBySlot(handle.Root.RootElement, "bot-avatar-bloub");
            Assert.NotNull(host);
            var bloub = FindBySlot(host!, "bloub-bot");
            Assert.NotNull(bloub);
            Assert.Equal(material == "matrix" ? "sleep" : "work", bloub!.GetAttribute("data-state"));

            using var bitmap = handle.Root.RootElement.CaptureSnapshot(1);
            Assert.NotNull(bitmap);
            Assert.True(HasNonUniformPixels(bitmap!), $"Expected BloubBot ({material}) to paint visible avatar pixels.");
        }
    }

    [Fact]
    public void AwBotAvatarPickerView_allows_customizing_shape_material_expression_and_color()
    {
        using var session = AwTestApp.Fresh();
        AwBotsStyles.EnsureRegistered();
        AwSettingsStyles.EnsureRegistered();

        AwBotAvatarChoice? latest = null;
        var picker = new AwBotAvatarPickerView
        {
            BotId = "bot-custom",
            Initial = "O",
            InitialColor = "#fe6a10",
            InitialIcon = "bloub:octopus:flat:natural:orange",
            OnAvatarChanged = choice => latest = choice,
        };

        using var handle = session.MountNode(picker, new Size(460, 560));
        session.PumpFrames(2);

        var root = FindBySlot(handle.Root.RootElement, "bot-avatar-picker");
        Assert.NotNull(root);
        Assert.NotNull(FindBySlot(root!, "bot-avatar-preview"));
        Assert.NotNull(FindBySlot(root!, "bot-avatar-material-row"));
        Assert.NotNull(FindBySlot(root!, "bot-avatar-icon-grid"));
        Assert.NotNull(FindBySlot(root!, "bot-avatar-color-row"));
        Assert.NotNull(FindBySlot(root!, "bot-avatar-expression-row"));

        // Click Ghost shape tile.
        var ghostTile = FindByAttr(root!, "data-icon-key", "ghost");
        Assert.NotNull(ghostTile);
        ClickCenter(handle, ghostTile!);
        session.PumpFrames(2);
        Assert.NotNull(latest);
        Assert.Contains("bloub:ghost:", latest!.Icon);

        // Click Sticker material chip.
        var stickerChip = FindByAttr(root!, "data-material-key", "sticker");
        Assert.NotNull(stickerChip);
        ClickCenter(handle, stickerChip!);
        session.PumpFrames(2);
        Assert.Contains("bloub:ghost:sticker:", latest!.Icon);

        // Click Curious expression chip.
        var curiousChip = FindByAttr(root!, "data-expression-key", "curious");
        Assert.NotNull(curiousChip);
        ClickCenter(handle, curiousChip!);
        session.PumpFrames(2);
        Assert.Contains("bloub:ghost:sticker:curious", latest!.Icon);

        // Click Turquoise color swatch.
        var turquoiseSwatch = FindByAttr(root!, "data-color-key", "turquoise");
        Assert.NotNull(turquoiseSwatch);
        ClickCenter(handle, turquoiseSwatch!);
        session.PumpFrames(2);
        Assert.Equal("bloub:ghost:sticker:curious:turquoise", latest!.Icon);
        Assert.Equal("#15b8a3", latest.Color);

        // Toggle custom hex input open.
        var customColorBtn = FindByAttr(root!, "data-action", "avatar-custom-color");
        Assert.NotNull(customColorBtn);
        ClickCenter(handle, customColorBtn!);
        session.PumpFrames(16);
        Assert.NotNull(FindBySlot(root!, "bot-avatar-hex-input"));

        if (Environment.GetEnvironmentVariable("OCTOPUS_BLOUB_SHOT_DIR") is { Length: > 0 } shotDir)
        {
            Directory.CreateDirectory(shotDir);
            using var snap = handle.Root.RootElement.CaptureSnapshot(2);
            if (snap is not null)
            {
                File.WriteAllBytes(
                    Path.Combine(shotDir, $"desktop-picker-{snap.Width}x{snap.Height}.rgba"),
                    snap.ToRgbaUnpremultiplied());
            }
        }
    }

    [Fact]
    public void AwAppearanceDialogView_Bloub_tab_customizes_and_submits_project_avatar()
    {
        using var session = AwTestApp.Fresh();
        AwBotsStyles.EnsureRegistered();
        AwDialogStyles.EnsureRegistered();

        AwAppearanceDialogResult? submitted = null;
        var dialog = new AwAppearanceDialogView
        {
            Request = new AwAppearanceDialogRequest(
                EntityName: "Octopus",
                Subtitle: "~/code/Octopus",
                InitialColor: "#4F46E5",
                InitialIcon: null,
                InitialImagePath: null,
                IsDevice: false),
            OnSubmit = result => submitted = result,
        };

        using var handle = session.MountNode(dialog, new Size(520, 760));
        session.PumpFrames(2);

        var root = FindBySlot(handle.Root.RootElement, "appearance-dialog-body");
        Assert.NotNull(root);

        // Switch to the Bloub tab.
        var bloubTab = FindByAttr(root!, "data-category-key", "bloub");
        Assert.NotNull(bloubTab);
        ClickCenter(handle, bloubTab!);
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(root!, "appearance-bloub-panel"));
        Assert.NotNull(FindBySlot(root!, "bloub-bot"));

        // Pick Spark shape, Sticker material, Smile expression, and Purple swatch.
        var sparkTile = FindByAttr(root!, "data-bloub-shape", "spark");
        Assert.NotNull(sparkTile);
        ClickCenter(handle, sparkTile!);
        session.PumpFrames(2);

        var stickerPill = FindByAttr(root!, "data-material-key", "sticker");
        Assert.NotNull(stickerPill);
        ClickCenter(handle, stickerPill!);
        session.PumpFrames(2);

        var smileChip = FindByAttr(root!, "data-expression-key", "smile");
        Assert.NotNull(smileChip);
        ClickCenter(handle, smileChip!);
        session.PumpFrames(2);

        var purpleSwatch = FindByAttr(root!, "data-color-key", "purple");
        Assert.NotNull(purpleSwatch);
        ClickCenter(handle, purpleSwatch!);
        session.PumpFrames(2);

        if (Environment.GetEnvironmentVariable("OCTOPUS_BLOUB_SHOT_DIR") is { Length: > 0 } shotDir)
        {
            Directory.CreateDirectory(shotDir);
            using var snap = handle.Root.RootElement.CaptureSnapshot(2);
            if (snap is not null)
            {
                File.WriteAllBytes(
                    Path.Combine(shotDir, $"desktop-project-appearance-{snap.Width}x{snap.Height}.rgba"),
                    snap.ToRgbaUnpremultiplied());
            }
        }

        var confirmBtn = FindByAttr(root!, "data-dialog-action", "confirm");
        Assert.NotNull(confirmBtn);
        ClickCenter(handle, confirmBtn!);
        session.PumpFrames(2);

        Assert.NotNull(submitted);
        Assert.Equal("bloub:spark:sticker:smile:purple", submitted!.Icon);
        Assert.Equal("#905afa", submitted.Color);
        Assert.Null(submitted.ImagePath);
    }

    [Fact]
    public void AwProjectRail_ProjectGroup_and_DeviceSwitcher_render_Bloub_avatars()
    {
        using var session = AwTestApp.Fresh();
        AwBotsStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();

        var state = new AwSidebarState();
        state.SetDevices(
            [
                new AwDeviceEntry(
                    Id: "local",
                    Name: "Mac Studio",
                    Subtitle: "This computer",
                    Kind: AwDeviceKind.Local,
                    Status: AwDeviceConnectionStatus.Online,
                    BackgroundHex: "#1e86fc",
                    BloubIconSpec: "bloub:octopus:flat:natural:blue"),
            ],
            activeDeviceId: "local");
        state.SetProjects(
            [
                new AwProjectChipItem(
                    Id: "proj-1",
                    Name: "Octopus",
                    Path: "/tmp/octopus",
                    DeviceId: "local",
                    BackgroundHex: "#905afa",
                    BloubIconSpec: "bloub:spark:sticker:smile:purple"),
                new AwProjectChipItem(
                    Id: "proj-2",
                    Name: "Relay",
                    Path: "/tmp/relay",
                    DeviceId: "local",
                    BackgroundHex: "#15b8a3",
                    GroupId: "grp-1",
                    BloubIconSpec: "bloub:ghost:plush:curious:turquoise"),
                new AwProjectChipItem(
                    Id: "proj-3",
                    Name: "Cloud",
                    Path: "/tmp/cloud",
                    DeviceId: "local",
                    BackgroundHex: "#fe6a10",
                    GroupId: "grp-1",
                    BloubIconSpec: "bloub:cloud:flat:natural:orange"),
            ],
            [
                new AwProjectGroupItem("grp-1", "Services", "#6366F1", IsExpanded: false),
            ]);

        // 1. Project rail renders BloubBot inside both the ungrouped project chip and the collapsed 2x2 group folder.
        using (var railHandle = session.MountNode(new AwProjectRailView { State = state }, new Size(64, 420)))
        {
            session.PumpFrames(2);
            var bloubs = FindAllBySlot(railHandle.Root.RootElement, "bloub-bot");
            Assert.True(bloubs.Count >= 3, $"Expected at least 3 BloubBot avatars in rail (ungrouped + 2 group cells), found {bloubs.Count}.");
            using var railBmp = railHandle.Root.RootElement.CaptureSnapshot(1);
            Assert.NotNull(railBmp);
            Assert.True(HasNonUniformPixels(railBmp!), "Expected project rail with Bloub avatars to paint visible pixels.");
        }

        // 2. Device switcher renders BloubBot for the customized local device.
        using (var devHandle = session.MountNode(new AwDeviceSwitcherView { State = state }, new Size(280, 320)))
        {
            session.PumpFrames(2);
            var devBloub = FindBySlot(devHandle.Root.RootElement, "bloub-bot");
            Assert.NotNull(devBloub);
            using var devBmp = devHandle.Root.RootElement.CaptureSnapshot(1);
            Assert.NotNull(devBmp);
            Assert.True(HasNonUniformPixels(devBmp!), "Expected device switcher with Bloub avatar to paint visible pixels.");
        }
    }

    [Fact]
    public void AwEmptyProjectView_renders_plush_Octopus_Bloub_and_cycles_expressions_automatically()
    {
        using var session = AwTestApp.Fresh();
        ArcThemeManager.Apply(ArcThemeState.Default with { MotionLevel = ArcMotionLevel.Full });
        try
        {
            var clock = new ManualUIClock();
            var view = new AwEmptyProjectView
            {
                ClockOverride = clock,
                OnNewTerminal = static () => { },
                OnNewAgent = static () => { },
                OnOpenFile = static () => { },
            };

            using var handle = session.MountNode(view, new Size(800, 600));
            session.PumpFrames(2);

            var mascot = FindBySlot(handle.Root.RootElement, "empty-project-mascot");
            Assert.NotNull(mascot);
            Assert.Equal("octopus", mascot!.GetAttribute("data-shape"));
            Assert.Equal("plush", mascot.GetAttribute("data-material"));
            Assert.Equal("natural", mascot.GetAttribute("data-expression"));

            var bloub = FindBySlot(mascot, "bloub-bot");
            Assert.NotNull(bloub);
            Assert.Equal("idle", bloub!.GetAttribute("data-state"));
            Assert.Equal("false", bloub.GetAttribute("data-paused"));

            using (var bmp = handle.Root.RootElement.CaptureSnapshot(1))
            {
                Assert.NotNull(bmp);
                Assert.True(HasNonUniformPixels(bmp!), "Expected empty project plush Octopus BloubBot to paint visible pixels.");
            }

            void SaveShot(string tag)
            {
                if (Environment.GetEnvironmentVariable("OCTOPUS_BLOUB_SHOT_DIR") is not { Length: > 0 } shotDir)
                {
                    return;
                }

                // Let BloubScheduler's 60fps loop advance past the 0.3s expression morph duration.
                for (var step = 0; step < 24; step++)
                {
                    Thread.Sleep(18);
                    session.PumpFrames(1);
                }

                Directory.CreateDirectory(shotDir);
                using var snap = handle.Root.RootElement.CaptureSnapshot(2);
                if (snap is not null)
                {
                    File.WriteAllBytes(
                        Path.Combine(shotDir, $"empty-project-{tag}-{snap.Width}x{snap.Height}.rgba"),
                        snap.ToRgbaUnpremultiplied());
                }
            }

            SaveShot("natural");

            clock.Advance(AwEmptyProjectMascot.AutoExpressionInterval);
            session.PumpFrames(2);
            Assert.Equal("smile", FindBySlot(handle.Root.RootElement, "empty-project-mascot")?.GetAttribute("data-expression"));
            SaveShot("smile");

            clock.Advance(AwEmptyProjectMascot.AutoExpressionInterval);
            session.PumpFrames(2);
            Assert.Equal("curious", FindBySlot(handle.Root.RootElement, "empty-project-mascot")?.GetAttribute("data-expression"));
            SaveShot("curious");
        }
        finally
        {
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    [Fact]
    public void AwEmptyProjectView_pauses_mascot_and_stops_auto_expression_when_motion_off()
    {
        using var session = AwTestApp.Fresh();
        try
        {
            var clock = new ManualUIClock();
            var view = new AwEmptyProjectView
            {
                ClockOverride = clock,
                OnNewTerminal = static () => { },
                OnNewAgent = static () => { },
            };

            using var handle = session.MountNode(
                view,
                new Size(800, 600),
                beforeMount: _ => ArcThemeManager.Apply(ArcThemeState.Default with { MotionLevel = ArcMotionLevel.Off }));
            session.PumpFrames(2);

            var mascot = FindBySlot(handle.Root.RootElement, "empty-project-mascot");
            Assert.NotNull(mascot);
            Assert.Equal("natural", mascot!.GetAttribute("data-expression"));
            var bloub = FindBySlot(mascot, "bloub-bot");
            Assert.NotNull(bloub);
            Assert.Equal("true", bloub!.GetAttribute("data-paused"));

            clock.Advance(AwEmptyProjectMascot.AutoExpressionInterval * 3);
            session.PumpFrames(2);
            Assert.Equal("natural", FindBySlot(handle.Root.RootElement, "empty-project-mascot")?.GetAttribute("data-expression"));
        }
        finally
        {
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    private static void ClickCenter(AwMountedNodeHandle handle, Element el)
    {
        var rect = el.GetBoundingRect();
        var pt = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        handle.Window.SendPointer(new AwAUI.Platform.RawPointerEvent(
            AwAUI.Platform.RawPointerEventType.Down,
            AwAUI.Platform.PointerType.Mouse,
            1,
            pt,
            AwAUI.Platform.PointerButtons.Left,
            AwAUI.Platform.PointerButtons.Left,
            AwAUI.Platform.KeyModifiers.None,
            TimeSpan.Zero));
        handle.Window.SendPointer(new AwAUI.Platform.RawPointerEvent(
            AwAUI.Platform.RawPointerEventType.Up,
            AwAUI.Platform.PointerType.Mouse,
            1,
            pt,
            AwAUI.Platform.PointerButtons.Left,
            AwAUI.Platform.PointerButtons.None,
            AwAUI.Platform.KeyModifiers.None,
            TimeSpan.FromMilliseconds(20)));
    }

    private static Element? FindBySlot(Element root, string slot) =>
        FindByAttr(root, "data-slot", slot);

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        CollectByAttr(root, "data-slot", slot, results);
        return results;
    }

    private static void CollectByAttr(Element root, string attr, string value, List<Element> results)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            results.Add(root);
        }

        foreach (var child in root.Children)
        {
            CollectByAttr(child, attr, value, results);
        }
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindByAttr(child, attr, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static bool HasNonUniformPixels(AwAUI.Graphics.Bitmap bitmap)
    {
        var span = bitmap.ToRgbaUnpremultiplied();
        if (span.Length < 8)
        {
            return false;
        }

        var r0 = span[0];
        var g0 = span[1];
        var b0 = span[2];
        var a0 = span[3];
        for (var i = 4; i + 3 < span.Length; i += 4)
        {
            if (span[i] != r0 || span[i + 1] != g0 || span[i + 2] != b0 || span[i + 3] != a0)
            {
                return true;
            }
        }

        return false;
    }
}
