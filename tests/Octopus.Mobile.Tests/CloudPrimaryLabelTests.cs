using System.Collections.ObjectModel;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>The running cloud card keeps 「全部项目与会话」 inside the primary button.</summary>
public sealed class CloudPrimaryLabelTests
{
    [Theory]
    [InlineData(320)]
    [InlineData(360)]
    [InlineData(390)]
    public void Running_cloud_primary_label_stays_inside_the_button(double width)
    {
        var shell = new MobileShell(new RunningCloudWorkspace(), new DemoAccount());
        using var screen = new Screen(shell, width, 844);
        Phone.Pump();
        shell.ShowDevices();
        Phone.Settle();

        Assert.NotNull(screen.FindText("全部项目与会话"));
        Assert.NotNull(screen.Find("CloudPortPreviewButton"));
        Assert.NotNull(screen.Find("CloudStopButton"));

        var button = screen.Get("CloudOpenWorkspaceButton");
        var box = button.GetBoundingClientRect();
        using var frame = screen.Host.CaptureSnapshot(1f) ?? throw new Xunit.Sdk.XunitException("The page drew no frame.");

        // Rounded corners show the card behind the button, so the ink scan stays in the middle band.
        var left = (int)Math.Floor(box.Left);
        var right = (int)Math.Ceiling(box.Right);
        var top = (int)Math.Floor(box.Top + 8);
        var bottom = (int)Math.Ceiling(box.Bottom - 8);
        var minX = right;
        var maxX = left;
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                var pixel = frame.GetPixel(x, y);
                if (pixel.R > 0.7f && pixel.G > 0.7f && pixel.B > 0.7f)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                }
            }
        }

        Assert.True(maxX > minX, "The primary label was not painted.");
        Assert.True(minX - box.Left >= 10, $"Primary label ink starts at {minX - box.Left:0.#}, expected room on the left.");
        Assert.True(box.Right - maxX >= 10, $"Primary label ink ends at {box.Right - maxX:0.#} from the right, expected the last character to stay inside.");
    }

    private sealed class RunningCloudWorkspace : IRemoteWorkspace
    {
        public RunningCloudWorkspace()
        {
            var host = new RemoteHost("cloud-dev-1", "Octopus Cloud", HostLink.Relay, isPaired: true)
            {
                IsCloud = true,
                CloudMachineId = "cm-1",
                CloudState = "running",
                CloudStage = "ready",
            };
            host.Projects.Add(new RemoteProject(host, "p-ws", "workspace", "~/workspace"));
            Hosts.Add(host);
        }

        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => true;
        public bool IsCloudEnabled => true;
        public MobileCloudMachine? CloudMachine { get; } = new(
            "cm-1", "Octopus Cloud", "cloud-dev-1", "running", "ready",
            true, false, 2000, 4096, 20, 10,
            3_990_000_000, 10_000_000_000, 2_520_000_000, 20_000_000_000, null);

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) => Task.FromResult(AccessOutcome.Granted);
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => Task.CompletedTask;
    }
}
