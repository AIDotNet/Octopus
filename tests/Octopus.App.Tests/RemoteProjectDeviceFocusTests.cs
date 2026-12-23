using Octopus.App.Runtime;
using Octopus.App.Sidebar;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteProjectDeviceFocusTests
{
    private static readonly AwDeviceEntry Local = new("local", "This Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online);
    private static readonly AwDeviceEntry HostA = new("host-a", "Host A", "Remote", AwDeviceKind.Remote, AwDeviceConnectionStatus.Online);
    private static readonly AwDeviceEntry HostB = new("host-b", "Host B", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online);

    [Theory]
    [InlineData("local", "local")]
    [InlineData("remote:host-a", "host-a")]
    [InlineData("remote:host-b", "host-b")]
    public void ResolveActiveSidebarDeviceId_follows_the_project_service_device(string activeDeviceKey, string expected)
    {
        // Creating a project on host B moves the service's active device; the sidebar must follow instead of keeping host A (#477).
        var resolved = AwWorkbenchRuntime.ResolveActiveSidebarDeviceId([Local, HostA, HostB], activeDeviceKey, fallback: "host-a");

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void ResolveActiveSidebarDeviceId_keeps_the_sidebar_selection_when_the_device_is_not_listed()
    {
        var resolved = AwWorkbenchRuntime.ResolveActiveSidebarDeviceId([Local, HostA], "remote:unlisted", fallback: "host-a");

        Assert.Equal("host-a", resolved);
    }
}
