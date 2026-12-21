using AwAUI;
using AwAUI.UI;
using Octopus.App.Bots.Remote;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudDesktopPaneTests
{
    [Fact]
    public void SharedBotWorkspace_ShowsCloudDesktopRightPane_OnlyForCloudBots_AndGatesFreeTier()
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

            // Free tier cloud bot: right pane renders upgrade gate, no live connect.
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
                Assert.Equal("false", pane.GetAttribute("data-entitled"));
                Assert.NotNull(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-upgrade-gate"));
                Assert.NotNull(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-splitter"));
            }

            // Paid tier cloud bot (offline/hibernated): renders wake/connect card with toggle button.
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
                Assert.NotNull(FindBySlot(paidHandle.Root.RootElement, "remote-bot-cloud-desktop-toggle"));
            }
        }
        finally
        {
            AppLangResources.SetLanguage(previousLang);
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
