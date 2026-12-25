using Microsoft.Extensions.DependencyInjection;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public sealed class SystemNotificationTests
{
    [Fact]
    public void Platform_extensions_register_expected_system_notification_service()
    {
        using var mac = new ServiceCollection().AddMacOSPlatform().BuildServiceProvider();
        Assert.IsType<MacSystemNotificationService>(mac.GetRequiredService<ISystemNotificationService>());

        using var win = new ServiceCollection().AddWindowsPlatform().BuildServiceProvider();
        Assert.IsType<WindowsSystemNotificationService>(win.GetRequiredService<ISystemNotificationService>());

        using var linux = new ServiceCollection().AddLinuxPlatform().BuildServiceProvider();
        Assert.IsType<NoSystemNotificationService>(linux.GetRequiredService<ISystemNotificationService>());
    }

    [Fact]
    public void MacSystemNotificationService_builds_positional_osascript_arguments_without_injection()
    {
        var withSound = MacSystemNotificationService.BuildStartInfo("Project \"A\"", "Task 'done'\nnow", playSound: true);
        Assert.Equal("/usr/bin/osascript", withSound.FileName);
        Assert.False(withSound.UseShellExecute);
        Assert.Equal(5, withSound.ArgumentList.Count);
        Assert.Equal("-e", withSound.ArgumentList[0]);
        Assert.Contains("sound name \"default\"", withSound.ArgumentList[1], StringComparison.Ordinal);
        Assert.Equal("--", withSound.ArgumentList[2]);
        Assert.Equal("Project \"A\"", withSound.ArgumentList[3]);
        Assert.Equal("Task 'done'\nnow", withSound.ArgumentList[4]);

        var silent = MacSystemNotificationService.BuildStartInfo("Title", "Body", playSound: false);
        Assert.DoesNotContain("sound name", silent.ArgumentList[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("si.octoterm.octopus", "/Applications/Octopus.app", true)]
    [InlineData("si.octoterm.octopus", "/Applications/Octopus.app/", true)]
    [InlineData("si.octoterm.octopus", "/Users/dev/Build/Octopus.APP", true)]
    [InlineData(null, "/Applications/Octopus.app", false)]
    [InlineData("", "/Applications/Octopus.app", false)]
    [InlineData("si.octoterm.octopus", "/Users/dev/bin/Debug/net11.0", false)]
    [InlineData("si.octoterm.octopus", null, false)]
    public void MacSystemNotificationService_detects_app_bundle_for_native_notifications(string? bundleId, string? bundlePath, bool expected)
    {
        Assert.Equal(expected, MacSystemNotificationService.IsValidAppBundle(bundleId, bundlePath));
    }

    [Fact]
    public void MacSystemNotificationService_initialize_is_safe_outside_app_bundle()
    {
        var service = new MacSystemNotificationService();
        service.Initialize();
    }

    [Fact]
    public void MacSystemNotificationService_loads_native_user_notifications_primitives_on_macos()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        Assert.True(MacSystemNotificationService.AreUserNotificationsClassesLoaded());
        Assert.NotEqual(IntPtr.Zero, MacSystemNotificationService.EnsureDelegateClass());
        Assert.NotEqual(IntPtr.Zero, MacSystemNotificationService.EnsureAuthBlock());
    }

    [Fact]
    public void WindowsSystemNotificationService_builds_escaped_toast_xml_and_short_tags()
    {
        var xml = WindowsSystemNotificationService.BuildToastXml(
            "Proj <A> & \"B\"",
            "Done 'ok'\u0001\nline2",
            playSound: false,
            actionId: "item\np1\ni1");

        Assert.Contains("launch=\"item\np1\ni1\"", xml, StringComparison.Ordinal);
        Assert.Contains("<text>Proj &lt;A&gt; &amp; &quot;B&quot;</text>", xml, StringComparison.Ordinal);
        Assert.Contains("<text>Done &apos;ok&apos;\nline2</text>", xml, StringComparison.Ordinal);
        Assert.Contains("<audio silent=\"true\"/>", xml, StringComparison.Ordinal);

        var audible = WindowsSystemNotificationService.BuildToastXml("Title", "Body", playSound: true, actionId: null);
        Assert.DoesNotContain("launch=", audible, StringComparison.Ordinal);
        Assert.DoesNotContain("silent=\"true\"", audible, StringComparison.Ordinal);

        var tag = WindowsSystemNotificationService.BuildTag(42);
        Assert.Equal("octo-42", tag);
        Assert.True(tag.Length <= 16);
    }

    [Theory]
    [InlineData(@"C:\Users\alice\AppData\Local\Programs\Octopus\Octopus.exe", true)]
    [InlineData(@"C:\Program Files\Octopus\octopus.exe", true)]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", false)]
    [InlineData(@"C:\work\bin\Octopus.App.Tests.exe", false)]
    [InlineData(@"C:\work\testhost.exe", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void WindowsSystemNotificationService_limits_start_menu_shortcut_management_to_octopus_exe(string? path, bool expected)
    {
        Assert.Equal(expected, WindowsSystemNotificationService.ShouldEnsureStartMenuShortcut(path));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Octopus\Octopus.exe", "dev.octopus.desktop", @"c:/program files/octopus/octopus.exe", "dev.octopus.desktop", true)]
    [InlineData(@"C:\Program Files\Octopus\Octopus.exe", null, @"C:\Program Files\Octopus\Octopus.exe", "dev.octopus.desktop", false)]
    [InlineData(@"C:\Program Files\Octopus\Octopus.exe", "Octopus", @"C:\Program Files\Octopus\Octopus.exe", "dev.octopus.desktop", false)]
    [InlineData(@"C:\Old\Octopus.exe", "dev.octopus.desktop", @"C:\New\Octopus.exe", "dev.octopus.desktop", false)]
    public void WindowsSystemNotificationService_validates_existing_shortcut_target_and_aumid(
        string? existingTarget,
        string? existingAumid,
        string expectedTarget,
        string expectedAumid,
        bool expected)
    {
        Assert.Equal(
            expected,
            WindowsSystemNotificationService.ShortcutMatches(existingTarget, existingAumid, expectedTarget, expectedAumid));
    }

    [Fact]
    public void WindowsSystemNotificationService_resolves_icon_file_and_is_safe_on_non_windows()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-win-notif-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Null(WindowsSystemNotificationService.ResolveIconPath(tempDir));

            var pngPath = Path.Combine(tempDir, "octopus.png");
            File.WriteAllBytes(pngPath, [0x89, 0x50, 0x4E, 0x47]);
            Assert.Equal(pngPath, WindowsSystemNotificationService.ResolveIconPath(tempDir));

            var icoPath = Path.Combine(tempDir, "octopus.ico");
            File.WriteAllBytes(icoPath, [0x00, 0x00, 0x01, 0x00]);
            Assert.Equal(icoPath, WindowsSystemNotificationService.ResolveIconPath(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        if (!OperatingSystem.IsWindows())
        {
            using var service = new WindowsSystemNotificationService();
            service.Initialize();
            service.Send("Title", "Body", playSound: true, actionId: "item\np1\ni1");
        }
    }
}
