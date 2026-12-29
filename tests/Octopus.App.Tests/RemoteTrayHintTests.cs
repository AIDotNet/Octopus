using AwAUI;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Settings.Remote;
using Octopus.Core.Settings;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteTrayHintTests
{
    [Theory]
    [InlineData(520, "en-US")]
    [InlineData(520, "zh-CN")]
    [InlineData(872, "zh-CN")]
    public void RemoteAccessPage_aligns_host_and_relay_fields(int width, string language)
    {
        using var session = AwTestApp.Fresh();
        var previousLanguage = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage(language);
            var page = new AwRemoteAccessPageView { Settings = session.Settings };
            using var handle = session.MountNode(page, new Size(width, 900));
            session.PumpFrames(3);

            var root = handle.Root.RootElement;
            var key = Assert.IsAssignableFrom<Element>(FindBySlot(root, "remote-access-key")).GetBoundingRect();
            Assert.True(key.Width > 0);
            Assert.InRange(key.X, 0f, width - key.Width);
            foreach (var slot in new[] { "remote-device-name", "remote-relay-url" })
            {
                var field = Assert.IsAssignableFrom<Element>(FindBySlot(root, slot)).GetBoundingRect();
                Assert.Equal(key.X, field.X, 1);
                Assert.Equal(key.Width, field.Width, 1);
            }
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLanguage);
        }
    }

    [Fact]
    public void RemoteAccessPage_shows_tray_hint_when_lan_or_relay_enabled_and_close_action_is_not_minimize_to_tray()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s =>
        {
            s.Remote.LanEnabled = false;
            s.Remote.RelayHostEnabled = false;
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Ask;
            s.Tray.CloseToTray = false;
        });

        var page = new AwRemoteAccessPageView
        {
            Settings = session.Settings,
        };

        using var handle = session.MountNode(page, new Size(920, 720));
        session.PumpFrames(2);

        // Neither LAN nor RelayHost enabled -> hint is hidden.
        Assert.False(page.ShowTrayHint);
        Assert.Null(FindBySlot(handle.Root.RootElement, "remote-tray-hint"));

        // Enable LAN with Tray.Enabled = true, CloseAction = Ask -> hint is rendered.
        session.Settings.Update(s =>
        {
            s.Remote.LanEnabled = true;
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Ask;
            s.Tray.CloseToTray = false;
        });
        session.PumpFrames(2);

        Assert.True(page.ShowTrayHint);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "remote-tray-hint"));

        // Update settings to CloseAction = MinimizeToTray -> hint disappears.
        session.Settings.Update(s =>
        {
            s.Tray.CloseAction = TrayCloseActions.MinimizeToTray;
            s.Tray.CloseToTray = true;
        });
        session.PumpFrames(2);

        Assert.False(page.ShowTrayHint);
        Assert.Null(FindBySlot(handle.Root.RootElement, "remote-tray-hint"));

        // Disable tray icon even while CloseAction == MinimizeToTray -> hint reappears.
        session.Settings.Update(s => s.Tray.Enabled = false);
        session.PumpFrames(2);

        Assert.True(page.ShowTrayHint);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "remote-tray-hint"));

        // Disable LAN, enable RelayHost with Tray.Enabled = true, CloseAction = Quit -> hint is rendered.
        session.Settings.Update(s =>
        {
            s.Remote.LanEnabled = false;
            s.Remote.RelayHostEnabled = true;
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Quit;
            s.Tray.CloseToTray = false;
        });
        session.PumpFrames(2);

        Assert.True(page.ShowTrayHint);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "remote-tray-hint"));
    }

    [Theory]
    [InlineData("en-US", "When closing the window", "Minimize to tray")]
    [InlineData("zh-CN", "关闭窗口时", "最小化到托盘")]
    public void RemoteTrayHint_localization_matches_close_action_setting(string language, string settingLabel, string minimizeLabel)
    {
        var previousLanguage = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage(language);
            var text = AppLangResources.Get(AppLangResourceKind.SettingsRemoteTrayHint);
            Assert.Contains(settingLabel, text, StringComparison.Ordinal);
            Assert.Contains(minimizeLabel, text, StringComparison.Ordinal);
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLanguage);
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
