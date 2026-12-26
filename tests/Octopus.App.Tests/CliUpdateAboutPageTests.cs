using AwAUI;
using AwAUI.UI;
using Octopus.App.Settings.About;
using Octopus.Core.Updates;
using Octopus.Storage;
using Octopus.Updates;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Headless UI regression tests for Issue #491 CLI update controls in About/Updates settings.</summary>
public sealed class CliUpdateAboutPageTests
{
    private sealed class FakeCliUpdateService(CliUpdateSnapshot initial) : ICliUpdateService
    {
        private CliUpdateSnapshot _current = initial;

        public CliUpdateSnapshot Current => _current;

        public event EventHandler? Changed;

        public Task<CliUpdateSnapshot> CheckAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_current);

        public Task<CliUpdateSnapshot> UpgradeAsync(CancellationToken cancellationToken = default)
        {
            _current = _current with
            {
                Status = CliUpdateStatus.Updated,
                InstalledVersion = _current.TargetVersion,
            };
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(_current);
        }

        public Task<CliUpdateSnapshot?> TryFollowDesktopUpdateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CliUpdateSnapshot?>(_current);
    }

    [Fact]
    public void About_page_renders_cli_follow_switch_and_manual_upgrade_buttons()
    {
        using var session = AwTestApp.Fresh();
        var settings = new InMemorySettingsStore();
        var cliUpdater = new FakeCliUpdateService(new CliUpdateSnapshot
        {
            Status = CliUpdateStatus.Available,
            BinaryPath = "/usr/local/bin/octopus",
            InstalledVersion = new AppVersion(1, 0, 3063),
            TargetVersion = new AppVersion(2, 0, 2),
            DesktopVersion = new AppVersion(2, 0, 2),
            Channel = UpdateChannel.Stable,
        });

        var page = new AwAboutPageView
        {
            Settings = settings,
            CliUpdateService = cliUpdater,
            VersionText = "v2.0.2",
        };
        using var mounted = session.MountNode(page, new Size(860, 900));
        session.PumpFrames(3);

        var root = mounted.Root.RootElement;
        Assert.NotNull(FindByAttribute(root, "data-slot", "about-cli-auto-update-switch"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "about-cli-update-row"));
        Assert.NotNull(FindByAttribute(root, "data-action", "cli-check-update"));
        Assert.NotNull(FindByAttribute(root, "data-action", "cli-upgrade-now"));
    }

    private static Element? FindByAttribute(Element root, string name, string expected)
    {
        for (var i = 0; i < root.Attributes.Count; i++)
        {
            var kv = root.Attributes[i];
            if (string.Equals(kv.Key, name, StringComparison.Ordinal)
                && string.Equals(kv.Value, expected, StringComparison.Ordinal))
            {
                return root;
            }
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expected) is { } match)
            {
                return match;
            }
        }

        return null;
    }
}
