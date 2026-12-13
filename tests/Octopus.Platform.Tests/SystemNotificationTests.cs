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
        Assert.IsType<NoSystemNotificationService>(win.GetRequiredService<ISystemNotificationService>());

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
}
