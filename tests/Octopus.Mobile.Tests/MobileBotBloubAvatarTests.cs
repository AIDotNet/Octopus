using AwA.Bloub;
using AwAUI;
using AwAUI.Graphics;
using Octopus.Core.Bots;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileBotBloubAvatarTests
{
    [Fact]
    public void MobileBotHome_and_Detail_render_BloubBot_and_support_customization()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        var vm = homePage.Vm;
        Assert.True(Phone.Until(() => vm.HasActiveBot && vm.HasActiveSession));

        // 1. Header Octopus avatar renders BloubBot with visible painted pixels.
        var headerAvatar = phone.Screen.Find("HeaderOctopusLogo");
        Assert.NotNull(headerAvatar);
        Assert.NotEmpty(phone.Screen.Components<BloubBot>(headerAvatar!));
        Assert.True(headerAvatar!.BoundingRect is { Width: >= 40, Height: >= 40 });
        using (var headerBmp = headerAvatar.CaptureSnapshot(1))
        {
            Assert.NotNull(headerBmp);
            Assert.True(HasNonUniformPixels(headerBmp!), "Mobile BotHome header Bloub avatar must paint visible pixels.");
        }
        SaveShotIfRequested(phone.Screen.Root, "mobile-bot-home");

        // 2. Navigate to BotDetailPage and verify hero Bloub avatar renders cleanly.
        vm.OpenBotSettingsCommand.Execute(null);
        Phone.Settle();
        var detailPage = phone.Top<BotDetailPage>();
        var detailVm = Assert.IsType<BotDetailViewModel>(detailPage.Model());
        var settingsAvatar = phone.Screen.Find("SettingsOctopusLogo");
        Assert.NotNull(settingsAvatar);
        Assert.NotEmpty(phone.Screen.Components<BloubBot>(settingsAvatar!));
        using (var heroBmp = settingsAvatar!.CaptureSnapshot(1))
        {
            Assert.NotNull(heroBmp);
            Assert.True(HasNonUniformPixels(heroBmp!), "Mobile BotDetail hero Bloub avatar must paint visible pixels.");
        }
        SaveShotIfRequested(phone.Screen.Root, "mobile-bot-detail");

        // 3. Tap avatar to open BotAvatarSheet customizer, pick Ghost + Plush + Smile + custom hex, and Save.
        phone.Screen.Tap("CustomizeBotAvatarButton");
        Phone.Settle();
        Assert.True(detailVm.IsAvatarPickerOpen);
        var preview = phone.Screen.Find("MobileAvatarPickerPreview");
        Assert.NotNull(preview);
        Assert.NotEmpty(phone.Screen.Components<BloubBot>(preview!));

        detailVm.SelectAvatarShape("ghost");
        detailVm.SelectAvatarMaterial("plush");
        detailVm.SelectAvatarExpression("smile");
        detailVm.AvatarCustomHex = "#22cc88";
        Phone.Settle();

        Assert.Equal("bloub:ghost:plush:smile", detailVm.AvatarPreviewIcon);
        Assert.Equal("#22cc88", detailVm.AvatarDraftColor);
        SaveShotIfRequested(phone.Screen.Root, "mobile-bot-avatar-sheet");

        detailVm.ConfirmSaveAvatarCommand.Execute(null);
        Assert.True(Phone.Until(() => !detailVm.IsAvatarPickerOpen && detailVm.Bot.Icon == "bloub:ghost:plush:smile"));
        Assert.Equal("#22cc88", detailVm.Bot.Color);
        Phone.Settle();
        SaveShotIfRequested(phone.Screen.Root, "mobile-bot-detail-customized");

        // 4. Verify Ink color stays bright white on dark Share Card portrait even in Light Mode.
        detailVm.OpenAvatarPickerCommand.Execute(null);
        Phone.Pump();
        detailVm.SelectAvatarColor(BotAvatarSpec.FindSwatchByKey("ink")!);
        detailVm.SelectAvatarMaterial("flat");
        detailVm.ConfirmSaveAvatarCommand.Execute(null);
        Assert.True(Phone.Until(() => !detailVm.IsAvatarPickerOpen && detailVm.Bot.Icon == "bloub:ghost:flat:smile:ink"));
        Phone.Settle();

        detailVm.OpenShareCardCommand.Execute(null);
        Phone.Settle();
        var shareCard = phone.Screen.Find("SharePosterCard");
        Assert.NotNull(shareCard);
        var shareBloub = Assert.Single(phone.Screen.Components<BloubBot>(shareCard!));
        Assert.Equal(BloubTheme.Dark, shareBloub.Theme);
        SaveShotIfRequested(phone.Screen.Root, "mobile-bot-share-card-ink");

        // Switch back to plush custom green for drawer shot, then pop back and open Left Drawer.
        detailVm.IsShareCardOpen = false;
        Phone.Settle();
        detailVm.OpenAvatarPickerCommand.Execute(null);
        Phone.Pump();
        detailVm.SelectAvatarMaterial("plush");
        detailVm.AvatarCustomHex = "#22cc88";
        detailVm.ConfirmSaveAvatarCommand.Execute(null);
        Assert.True(Phone.Until(() => !detailVm.IsAvatarPickerOpen && detailVm.Bot.Icon == "bloub:ghost:plush:smile"));
        Phone.Settle();

        Assert.True(phone.Shell.HandleBackRequest());
        Phone.Settle();
        vm.ToggleLeftDrawerCommand.Execute(null);
        Phone.Settle();
        var drawerList = phone.Screen.Find("DrawerBotsList");
        Assert.NotNull(drawerList);
        Assert.NotEmpty(phone.Screen.Components<BloubBot>(drawerList!));
        SaveShotIfRequested(phone.Screen.Root, "mobile-bot-drawer");
    }

    private static void SaveShotIfRequested(AwAUI.UI.Element root, string name)
    {
        if (Environment.GetEnvironmentVariable("OCTOPUS_BLOUB_SHOT_DIR") is not { Length: > 0 } dir)
        {
            return;
        }

        Directory.CreateDirectory(dir);
        using var bmp = root.CaptureSnapshot(2);
        if (bmp is not null)
        {
            File.WriteAllBytes(Path.Combine(dir, $"{name}-{bmp.Width}x{bmp.Height}.rgba"), bmp.ToRgbaUnpremultiplied());
        }
    }

    [Fact]
    public void MobileBotAvatarView_switches_between_custom_image_and_BloubBot()
    {
        var host = new RemoteHost("host-1", "Mac Studio", HostLink.Lan, isPaired: true);
        var bot = new RemoteBot(host, "bot-img", "Design Bot", "/tmp/bot")
        {
            Color = "#1e86fc",
            Icon = "bloub:cloud:sticker:curious:blue",
        };
        var view = new BotAvatarView { Bot = bot, Size = 64f, CornerRadius = 16f };

        using var screen = new Screen(view, 120, 120);
        Phone.Pump();

        Assert.NotEmpty(screen.Components<BloubBot>());

        // Attach a custom uploaded bitmap -> switches to custom image slot.
        using var bmp = new Bitmap(new PixelSize(4, 4), PixelFormat.Rgba8888);
        bot.ImageKey = "bot-img-custom.png";
        bot.ImageBitmap = bmp;
        Phone.Pump();

        Assert.Empty(screen.Components<BloubBot>());
        Assert.Contains(screen.Elements(), e => e.GetAttribute("data-slot") == "mobile-bot-avatar-image");

        // Clearing custom image restores BloubBot immediately.
        bot.ImageKey = null;
        bot.ImageBitmap = null;
        Phone.Pump();

        Assert.NotEmpty(screen.Components<BloubBot>());
    }

    [Fact]
    public void MobileProjectBadge_and_ProjectHub_render_and_customize_Bloub_avatars()
    {
        // 1. ProjectBadgeView renders BloubBot for bloub:... icon and switches cleanly to custom ImageBitmap.
        var host = new RemoteHost("host-proj", "MacBook Pro", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "proj-bloub", "Octopus", "/tmp/octopus")
        {
            Color = "#905afa",
            Icon = "bloub:spark:sticker:smile:purple",
        };
        var badge = new ProjectBadgeView
        {
            Project = project,
            BadgeSize = 44f,
            BadgeCornerRadius = 11f,
            IconSize = 20f,
            PixelSize = 24f,
            InitialFontSize = 16f,
        };

        using (var screen = new Screen(badge, 80, 80))
        {
            Phone.Pump();
            Assert.NotEmpty(screen.Components<BloubBot>());
            using (var bmp = screen.Root.CaptureSnapshot(1))
            {
                Assert.NotNull(bmp);
                Assert.True(HasNonUniformPixels(bmp!), "ProjectBadgeView with Bloub icon must paint visible pixels.");
            }

            using var customBmp = new Bitmap(new PixelSize(4, 4), PixelFormat.Rgba8888);
            project.ImageKey = "proj-custom.png";
            project.ImageBitmap = customBmp;
            Phone.Pump();
            Assert.Empty(screen.Components<BloubBot>());

            project.ImageKey = null;
            project.ImageBitmap = null;
            Phone.Pump();
            Assert.NotEmpty(screen.Components<BloubBot>());
        }

        // 2. ProjectGroup2x2View renders mini BloubBot cells for member projects.
        var groupView = new ProjectGroup2x2View { Members = [project] };
        using (var groupScreen = new Screen(groupView, 80, 80))
        {
            Phone.Pump();
            Assert.NotEmpty(groupScreen.Components<BloubBot>());
        }

        // 3. ProjectHubPage: tap project badge to open ProjectAvatarSheet, customize, and Save.
        using var phone = new Phone();
        var demoProject = phone.Workspace.Hosts.First(h => h.Projects.Count > 0).Projects[0];
        phone.Shell.ShowProjectHub(demoProject, ProjectHubViewModel.TabSessions);
        Phone.Settle();

        var hubPage = phone.Top<ProjectHubPage>();
        var hubVm = Assert.IsType<ProjectHubViewModel>(hubPage.Model());
        Assert.False(hubVm.IsAvatarPickerOpen);

        phone.Screen.Tap("CustomizeProjectAvatarButton");
        Phone.Settle();
        Assert.True(hubVm.IsAvatarPickerOpen);

        var preview = phone.Screen.Find("MobileProjectAvatarPickerPreview");
        Assert.NotNull(preview);
        Assert.NotEmpty(phone.Screen.Components<BloubBot>(preview!));

        hubVm.SelectAvatarShape("spark");
        hubVm.SelectAvatarMaterial("plush");
        hubVm.SelectAvatarExpression("smile");
        hubVm.SelectAvatarColor(BotAvatarSpec.FindSwatchByKey("purple")!);
        Phone.Settle();

        Assert.Equal("bloub:spark:plush:smile:purple", hubVm.AvatarPreviewIcon);
        Assert.Equal("#905afa", hubVm.AvatarDraftColor);
        SaveShotIfRequested(phone.Screen.Root, "mobile-project-avatar-sheet");

        hubVm.ConfirmSaveAvatarCommand.Execute(null);
        Assert.True(Phone.Until(() => !hubVm.IsAvatarPickerOpen && demoProject.Icon == "bloub:spark:plush:smile:purple"));
        Assert.Equal("#905afa", demoProject.Color);
        Phone.Settle();

        var customizeBtn = phone.Screen.Find("CustomizeProjectAvatarButton");
        Assert.NotNull(customizeBtn);
        Assert.NotEmpty(phone.Screen.Components<BloubBot>(customizeBtn!));
        SaveShotIfRequested(phone.Screen.Root, "mobile-project-hub-customized");
    }

    private static bool HasNonUniformPixels(Bitmap bitmap)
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
