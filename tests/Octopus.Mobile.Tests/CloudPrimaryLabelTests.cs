using System.Collections.ObjectModel;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>The running cloud card keeps the primary label inside its button across narrow widths and themes.</summary>
public sealed class CloudPrimaryLabelTests
{
    [Theory]
    [InlineData(320, MobileThemeMode.Light, "zh-CN")]
    [InlineData(360, MobileThemeMode.Light, "zh-CN")]
    [InlineData(390, MobileThemeMode.Light, "zh-CN")]
    [InlineData(320, MobileThemeMode.Dark, "zh-CN")]
    [InlineData(320, MobileThemeMode.Light, "en-US")]
    public void Running_cloud_primary_label_stays_inside_the_button(double width, MobileThemeMode theme, string language)
    {
        var previousTheme = MobilePreferences.Current.ThemeMode;
        var previousLanguage = MobileLangResources.CurrentLanguage;
        try
        {
            MobilePreferences.Current.ThemeMode = theme;
            MobileLangResources.SetLanguage(language);

            var shell = new MobileShell(new RunningCloudWorkspace(), new DemoAccount());
            using var screen = new Screen(shell, width, 844);
            Phone.Pump();
            shell.ShowDevices();
            Phone.Settle();

            var expectedLabel = MobileLangResources.Get(MobileLangResourceKind.DevicesAllProjects);
            Assert.NotNull(screen.FindText(expectedLabel));
            Assert.NotNull(screen.Find("CloudPortPreviewButton"));
            Assert.NotNull(screen.Find("CloudStopButton"));

            var button = screen.Get("CloudOpenWorkspaceButton");
            var preview = screen.Get("CloudPortPreviewButton");
            var stop = screen.Get("CloudStopButton");
            var box = button.GetBoundingClientRect();
            var previewBox = preview.GetBoundingClientRect();
            var stopBox = stop.GetBoundingClientRect();
            Assert.True(previewBox.Top >= box.Bottom - 1, "Port preview should sit on the row below the primary button.");
            Assert.True(stopBox.Left >= previewBox.Right - 1, "Hibernate button should sit beside port preview.");

            using var frame = screen.Host.CaptureSnapshot(1f)
                ?? throw new Xunit.Sdk.XunitException("The page drew no frame.");

            // Sample the interior fill near the left inset and detect foreground ink by contrast delta so both
            // light and dark themes work identically.
            var left = Math.Clamp((int)Math.Floor(box.Left), 0, frame.Width - 1);
            var right = Math.Clamp((int)Math.Ceiling(box.Right), left + 1, frame.Width);
            var top = Math.Clamp((int)Math.Floor(box.Top + (box.Height * 0.25)), 0, frame.Height - 1);
            var bottom = Math.Clamp((int)Math.Ceiling(box.Top + (box.Height * 0.75)), top + 1, frame.Height);
            var bgX = Math.Clamp(left + 6, left, right - 1);
            var bgY = Math.Clamp((top + bottom) / 2, top, bottom - 1);
            var bg = frame.GetPixel(bgX, bgY);

            var minX = right;
            var maxX = left;
            for (var y = top; y < bottom; y++)
            {
                for (var x = left + 4; x < right - 4; x++)
                {
                    var pixel = frame.GetPixel(x, y);
                    var delta = Math.Abs(pixel.R - bg.R) + Math.Abs(pixel.G - bg.G) + Math.Abs(pixel.B - bg.B);
                    if (delta > 0.35f)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                    }
                }
            }

            Assert.True(maxX > minX, "The primary label was not painted.");
            Assert.True(
                minX - box.Left >= 8,
                $"Primary label ink starts at {minX - box.Left:0.#}, expected room on the left.");
            Assert.True(
                box.Right - maxX >= 8,
                $"Primary label ink ends at {box.Right - maxX:0.#} from the right, expected the label to stay inside.");
        }
        finally
        {
            MobilePreferences.Current.ThemeMode = previousTheme;
            MobileLangResources.SetLanguage(previousLanguage);
        }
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

        public Task<AccessOutcome> AccessWithPasswordAsync(
            RemoteHost host, string password, CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessOutcome.Granted);

        public Task<RemoteSession> CreateSessionAsync(
            RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) =>
            throw new NotSupportedException();

        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => Task.CompletedTask;
    }
}
